using DiscordRPC.Helper;
using DiscordRPC.Message;
using DiscordRPC.IO;
using DiscordRPC.RPC.Commands;
using DiscordRPC.RPC.Payload;
using System;
using System.Text.Json;
using System.Collections.Generic;
using System.Threading;
using System.Text.Json.Serialization;
using DiscordRPC.Logging;
using DiscordRPC.Events;

namespace DiscordRPC.RPC
{
    /// <summary>
    /// Communicates between the client and discord through RPC
    /// </summary>
    internal class RpcConnection : IDisposable
    {
        /// <summary>
        /// Version of the RPC Protocol
        /// </summary>
        public static readonly int VERSION = 1;

        /// <summary>
        /// The rate of poll to the discord pipe.
        /// </summary>
        public static readonly int POLL_RATE = 1000;
        private const int HandshakeTimeout = 5000;
        private const int WorkerShutdownTimeout = 16000;
        private const int ForcedShutdownWait = 1000;

        /// <summary>
        /// Should we send a null presence on the fairwells?
        /// </summary>
        private static readonly bool CLEAR_ON_SHUTDOWN = true;

        /// <summary>
        /// The logger used by the RPC connection
        /// </summary>
        public ILogger Logger
        {
            get { return _logger; }
            set
            {
                _logger = value;
                if (namedPipe != null)
                    namedPipe.Logger = value;
            }
        }
        private ILogger _logger;

        /// <summary>
        /// Called when a message is received from the RPC and is about to be enqueued. This is cross-thread and will execute on the RPC thread.
        /// </summary>
        public event OnRpcMessageEvent OnRpcMessage;

        #region States

        /// <summary>
        /// The current state of the RPC connection
        /// </summary>
        public RpcState State
        {
            get
            {
                lock (l_states)
                    return _state;
            }
        }
        private RpcState _state;
        private readonly object l_states = new object();

        /// <summary>
        /// The configuration received by the Ready
        /// </summary>
        public Configuration Configuration { get { Configuration tmp = null; lock (l_config) tmp = _configuration; return tmp; } }
        private Configuration _configuration = null;
        private readonly object l_config = new object();

        private volatile bool aborting = false;
        private volatile bool shutdown = false;

        /// <summary>
        /// Indicates if the RPC connection is still running in the background
        /// </summary>
        public bool IsRunning { get { return thread != null; } }

        /// <summary>
        /// Forces the <see cref="Close"/> to call <see cref="Shutdown"/> instead, safely saying goodbye to Discord. 
        /// <para>This option helps prevents ghosting in applications where the Process ID is a host and the game is executed within the host (ie: the Unity3D editor). This will tell Discord that we have no presence and we are closing the connection manually, instead of waiting for the process to terminate.</para>
        /// </summary>
        public bool ShutdownOnly { get; set; }

        #endregion

        #region Privates

        private string applicationID;                   //ID of the Discord APP
        private int processID;                          //ID of the process to track

        private long nonce;                             //Current command index

        private Thread thread;                          //The current thread
        private INamedPipeClient namedPipe;
        private bool _disposed;
        private bool _resourcesDisposed;

        private int targetPipe;                             //The pipe to target. Leave as -1 for any available pipe.

        private readonly object l_rtqueue = new object();   //Lock for the send queue
        private readonly uint _maxRtQueueSize;
        private Queue<ICommand> _rtqueue;                   //The send queue

        private readonly object l_rxqueue = new object();   //Lock for the receive queue
        private readonly uint _maxRxQueueSize;              //The max size of the RX queue
        private Queue<IMessage> _rxqueue;                   //The receive queue

        private AutoResetEvent queueUpdatedEvent = new AutoResetEvent(false);
        private BackoffDelay delay;                     //The backoff delay before reconnecting.
        #endregion

        /// <summary>
        /// Creates a new instance of the RPC.
        /// </summary>
        /// <param name="applicationID">The ID of the Discord App</param>
        /// <param name="processID">The ID of the currently running process</param>
        /// <param name="targetPipe">The target pipe to connect too</param>
        /// <param name="client">The pipe client we shall use.</param>
        /// <param name="maxRxQueueSize">The maximum size of the out queue</param>
        /// <param name="maxRtQueueSize">The maximum size of the in queue</param>
        public RpcConnection(string applicationID, int processID, int targetPipe, INamedPipeClient client, uint maxRxQueueSize = 128, uint maxRtQueueSize = 512)
        {
            this.applicationID = applicationID;
            this.processID = processID;
            this.targetPipe = targetPipe;
            this.namedPipe = client;
            if (client is ManagedNamedPipeClient managed)
                managed.Updated = SignalQueue;
            this.ShutdownOnly = true;

            //Assign a default logger
            Logger = new ConsoleLogger();

            delay = new BackoffDelay(500, 60 * 1000);
            _maxRtQueueSize = maxRtQueueSize;
            _rtqueue = new Queue<ICommand>((int)_maxRtQueueSize + 1);

            _maxRxQueueSize = maxRxQueueSize;
            _rxqueue = new Queue<IMessage>((int)_maxRxQueueSize + 1);

            nonce = 0;
        }


        private long GetNextNonce()
        {
            nonce += 1;
            return nonce;
        }

        #region Queues
        /// <summary>
        /// Enqueues a command
        /// </summary>
        /// <param name="command">The command to enqueue</param>
        internal void EnqueueCommand(ICommand command)
        {
            Logger.Trace("Enqueue Command: {0}", command.GetType().FullName);

            //Enqueue the set presence argument
            lock (l_rtqueue)
            {
                //We cannot add anything else if we are aborting or shutting down.
                if (aborting || shutdown) return;

                //If we are too big drop the last element
                if (_rtqueue.Count == _maxRtQueueSize)
                {
                    Logger.Error("Too many enqueued commands, dropping oldest one. Maybe you are pushing new presences to fast?");
                    _rtqueue.Dequeue();
                }

                //Enqueue the message
                _rtqueue.Enqueue(command);
            }

            //Wake the connection up so the command is sent now, rather than at the next poll
            SignalQueue();
        }

        /// <summary>
        /// Removes the unsent presence and subscription commands. Used when the whole state is about to be sent again.
        /// </summary>
        internal void DiscardStateCommands()
        {
            lock (l_rtqueue)
            {
                if (aborting || shutdown) return;

                int count = _rtqueue.Count;

                for (int i = 0; i < count; i++)
                {
                    ICommand command = _rtqueue.Dequeue();

                    if (command is not PresenceCommand && command is not SubscribeCommand)
                        _rtqueue.Enqueue(command);
                }
            }
        }

        /// <summary>
        /// Removes a command that has been dealt with, unless the queue was changed since it was peeked.
        /// </summary>
        private void DequeueCommand(ICommand command)
        {
            lock (l_rtqueue)
            {
                if (_rtqueue.Count > 0 && ReferenceEquals(_rtqueue.Peek(), command))
                    _rtqueue.Dequeue();
            }
        }

        /// <summary>
        /// Adds a message to the message queue. Does not copy the message, so besure to copy it yourself or dereference it.
        /// </summary>
        /// <param name="message">The message to add</param>
        private void EnqueueMessage(IMessage message)
        {
            //Invoke the message
            try
            {
                if (OnRpcMessage != null)
                    OnRpcMessage.Invoke(this, message);
            }
            catch (Exception e)
            {
                Logger.Error("Unhandled Exception while processing event: {0}", e.GetType().FullName);
                Logger.Error(e.Message);
                Logger.Error(e.StackTrace);
            }

            //Small queue sizes should just ignore messages
            if (_maxRxQueueSize <= 0)
            {
                Logger.Trace("Enqueued Message, but queue size is 0.");
                return;
            }

            //Large queue sizes should keep the queue in check
            Logger.Trace("Enqueue Message: {0}", message.Type);
            lock (l_rxqueue)
            {
                //If we are too big drop the last element
                if (_rxqueue.Count == _maxRxQueueSize)
                {
                    Logger.Warning("Too many enqueued messages, dropping oldest one.");
                    _rxqueue.Dequeue();
                }

                //Enqueue the message
                _rxqueue.Enqueue(message);
            }
        }

        /// <summary>
        /// Dequeues a single message from the event stack. Returns null if none are available.
        /// </summary>
        /// <returns></returns>
        internal IMessage DequeueMessage()
        {
            //Logger.Trace("Deque Message");
            lock (l_rxqueue)
            {
                //We have nothing, so just return null.
                if (_rxqueue.Count == 0) return null;

                //Get the value and remove it from the list at the same time
                return _rxqueue.Dequeue();
            }
        }

        /// <summary>
        /// Dequeues all messages from the event stack. 
        /// </summary>
        /// <returns></returns>
        internal IMessage[] DequeueMessages()
        {
            //Logger.Trace("Deque Multiple Messages");
            lock (l_rxqueue)
            {
                //Copy the messages into an array
                IMessage[] messages = _rxqueue.ToArray();

                //Clear the entire queue
                _rxqueue.Clear();

                //return the array
                return messages;
            }
        }
        #endregion

        /// <summary>
        /// Main thread loop
        /// </summary>
        private void MainLoop()
        {
            //initialize the pipe
            Logger.Info("RPC Connection Started");
            if (Logger.Level <= LogLevel.Trace)
            {
                Logger.Trace("============================");
                Logger.Trace("Assembly:             " + System.Reflection.Assembly.GetAssembly(typeof(RichPresence)).FullName);
                Logger.Trace("Pipe:                 " + namedPipe.GetType().FullName);
                Logger.Trace("Platform:             " + Environment.OSVersion.ToString());
                Logger.Trace("DotNet:               " + Environment.Version.ToString());
                Logger.Trace("applicationID:        " + applicationID);
                Logger.Trace("targetPipe:           " + targetPipe);
                Logger.Trace("POLL_RATE:            " + POLL_RATE);
                Logger.Trace("_maxRtQueueSize:      " + _maxRtQueueSize);
                Logger.Trace("_maxRxQueueSize:      " + _maxRxQueueSize);
                Logger.Trace("============================");
            }

            //Forever trying to connect unless the abort signal is sent
            //Keep Alive Loop
            while (!aborting && !shutdown)
            {
                bool closeReceived = false;

                try
                {
                    //Wrap everything up in a try get
                    //Dispose of the pipe if we have any (could be broken)
                    if (namedPipe == null)
                    {
                        Logger.Error("Something bad has happened with our pipe client!");
                        aborting = true;
                        return;
                    }

                    //Connect to a new pipe
                    Logger.Trace("Connecting to the pipe through the {0}", namedPipe.GetType().FullName);
                    if (namedPipe.Connect(targetPipe))
                    {
                        #region Connected
                        //We connected to a pipe! Reset the delay
                        Logger.Trace("Connected to the pipe. Attempting to establish handshake...");

#pragma warning disable CS0618 // We know ConnectedPipe is obsolete, but we still need to use it for the ConnectionEstablishedMessage
                        EnqueueMessage(new ConnectionEstablishedMessage() { ConnectedPipe = namedPipe.ConnectedPipe });
#pragma warning restore CS0618

                        //Attempt to establish a handshake
                        EstablishHandshake();
                        if (State != RpcState.Connecting)
                            throw new InvalidOperationException("Handshake failed.");

                        long handshakeDeadline =
                            Environment.TickCount64 + HandshakeTimeout;
                        Logger.Trace("Connection Established. Starting reading loop...");

                        //Continuously iterate, waiting for the frame
                        //We want to only stop reading if the inside tells us (mainloop), if we are aborting (abort) or the pipe disconnects
                        PipeFrame frame;
                        bool mainloop = true;
                        while (mainloop && !aborting && !shutdown)
                        {
                            #region Read Loop

                            if (State == RpcState.Connecting &&
                                Environment.TickCount64 >= handshakeDeadline)
                            {
                                Logger.Warning("Discord handshake timed out.");
                                break;
                            }

                            //Checked before reading, so the frames received just before a disconnect (such as the close reason) still get processed
                            bool connected = namedPipe.IsConnected;
                            bool hasFrame = namedPipe.ReadFrame(out frame);

                            if (!connected && !hasFrame)
                                break;

                            //Iterate over every frame we have queued up, processing its contents
                            if (hasFrame)
                            {
                                #region Read Payload
                                Logger.Trace("Read Payload: {0}", frame.Opcode);

                                //Do some basic processing on the frame
                                switch (frame.Opcode)
                                {
                                    //We have been told by discord to close, so we will consider it an abort
                                    case Opcode.Close:

                                        ClosePayload close = frame.GetObject<ClosePayload>();
                                        Logger.Warning("We have been told to terminate by discord: ({0}) {1}", close.Code, close.Reason);
                                        closeReceived = true;
                                        EnqueueMessage(new CloseMessage() { Code = close.Code, Reason = close.Reason });
                                        mainloop = false;
                                        break;

                                    //We have pinged, so we will flip it and respond back with pong
                                    case Opcode.Ping:
                                        Logger.Trace("PING");
                                        frame.Opcode = Opcode.Pong;
                                        namedPipe.WriteFrame(frame);
                                        break;

                                    //We have ponged? I have no idea if Discord actually sends ping/pongs.
                                    case Opcode.Pong:
                                        Logger.Trace("PONG");
                                        break;

                                    //A frame has been sent, we should deal with that
                                    case Opcode.Frame:
                                        if (shutdown)
                                        {
                                            //We are shutting down, so skip it
                                            Logger.Warning("Skipping frame because we are shutting down.");
                                            break;
                                        }

                                        if (frame.Data == null)
                                        {
                                            //We have invalid data, thats not good.
                                            Logger.Error("We received no data from the frame so we cannot get the event payload!");
                                            break;
                                        }

                                        //We have a frame, so we are going to process the payload and add it to the stack
                                        EventPayload response = null;
                                        try { response = frame.GetObject<EventPayload>(); }
                                        catch (Exception e)
                                        {
                                            Logger.Error("Failed to parse event! {0}", e.Message);
                                            Logger.Error("Data: {0}", frame.Message);
                                        }


                                        try { if (response != null) ProcessFrame(response); }
                                        catch (Exception e)
                                        {
                                            Logger.Error("Failed to process event! {0}", e.Message);
                                            Logger.Error("Data: {0}", frame.Message);
                                        }

                                        break;


                                    default:
                                    case Opcode.Handshake:
                                        //We have a invalid opcode, better terminate to be safe
                                        Logger.Error("Invalid opcode: {0}", frame.Opcode);
                                        mainloop = false;
                                        break;
                                }

                                #endregion
                            }

                            if (mainloop && !aborting && namedPipe.IsConnected)
                            {
                                //Process the entire command queue we have left
                                ProcessCommandQueue();

                                //Wait for some time, or until a command has been queued up. There may be more frames to read if we just had one.
                                if (!hasFrame)
                                    queueUpdatedEvent.WaitOne(POLL_RATE);
                            }

                            #endregion
                        }

                        //We were told to shutdown, so send the goodbyes that it queued
                        if (mainloop && shutdown && !aborting)
                            ProcessCommandQueue();
                        #endregion

                        Logger.Trace("Left main read loop for some reason. Aborting: {0}, Shutting Down: {1}", aborting, shutdown);
                    }
                    else
                    {
                        Logger.Error("Failed to connect for some reason.");
                        EnqueueMessage(new ConnectionFailedMessage() { FailedPipe = targetPipe });
                    }
                }
                //catch(InvalidPipeException e)
                //{
                //	Logger.Error("Invalid Pipe Exception: {0}", e.Message);
                //}
                catch (Exception e)
                {
                    Logger.Error("Unhandled Exception: {0}", e.GetType().FullName);
                    Logger.Error(e.Message);
                    Logger.Error(e.StackTrace);
                }
                finally
                {
                    //Disconnect from the pipe because something bad has happened. An exception has been thrown or the main read loop has terminated.
                    
                    namedPipe?.Close();

                    //Update our state
                    bool wasConnected = State == RpcState.Connected;
                    SetConnectionState(RpcState.Disconnected);

                    if (wasConnected && !closeReceived && !aborting && !shutdown)
                        EnqueueMessage(new CloseMessage("Pipe disconnected."));
                }

                //If we are not aborting, we have to wait a bit before trying to connect again
                if (!aborting && !shutdown)
                {
                    //We have disconnected for some reason, either a failed pipe or a bad reading,
                    // so we are going to wait a bit before doing it again
                    int sleep = delay.NextDelay();

                    Logger.Trace("Waiting {0}ms before attempting to connect again", sleep);
                    long deadline = Environment.TickCount64 + sleep;

                    while (!aborting && !shutdown)
                    {
                        long remaining = deadline - Environment.TickCount64;

                        if (remaining <= 0)
                            break;

                        queueUpdatedEvent.WaitOne((int)remaining);
                    }
                }
            }

            //We have disconnected, so dispose of the thread.
            Logger.Trace("Left Main Loop");
            Logger.Info("Thread Terminated, no longer performing RPC connection.");
        }

        #region Reading

        /// <summary>Handles the response from the pipe and calls appropriate events and changes states.</summary>
        /// <param name="response">The response received by the server.</param>
        private void ProcessFrame(EventPayload response)
        {
            Logger.Info("Handling Response. Cmd: {0}, Event: {1}", response.Command, response.Event);

            //Check if it is an error
            if (response.Event.HasValue && response.Event.Value == ServerEvent.Error)
            {
                //We have an error
                Logger.Error("Error received from the RPC");

                //Create the event object and push it to the queue
                ErrorMessage err = response.GetObject<ErrorMessage>();
                Logger.Error("Server responded with an error message: ({0}) {1}", err.Code.ToString(), err.Message);

                //Enqueue the message and then end
                EnqueueMessage(err);
                return;
            }

            //Check if its a handshake
            if (State == RpcState.Connecting)
            {
                if (response.Command == Command.Dispatch && response.Event.HasValue && response.Event.Value == ServerEvent.Ready)
                {
                    Logger.Info("Connection established with the RPC");

                    //Prepare the object
                    ReadyMessage ready = response.GetObject<ReadyMessage>();
                    lock (l_config)
                    {
                        _configuration = ready.Configuration;
                        ready.User.SetConfiguration(_configuration);
                    }

                    //Enqueue the message
                    SetConnectionState(RpcState.Connected);
                    delay.Reset();
                    EnqueueMessage(ready);
                    return;
                }
            }

            if (State == RpcState.Connected)
            {
                switch (response.Command)
                {
                    //We were sent a dispatch, better process it
                    case Command.Dispatch:
                        ProcessDispatch(response);
                        break;

                    //We were sent a Activity Update, better enqueue it
                    case Command.SetActivity:
                        if (!response.HasData)
                        {
                            EnqueueMessage(new PresenceMessage());
                        }
                        else
                        {
                            RichPresenceResponse rp = response.GetObject<RichPresenceResponse>();
                            EnqueueMessage(new PresenceMessage(rp));
                        }
                        break;

                    case Command.Unsubscribe:
                    case Command.Subscribe:

                        //Go through the data, looking for the evt property, casting it to a server event
                        var evt = response.GetObject<EventPayload>().Event.Value;

                        //Enqueue the appropriate message.
                        if (response.Command == Command.Subscribe)
                            EnqueueMessage(new SubscribeMessage(evt));
                        else
                            EnqueueMessage(new UnsubscribeMessage(evt));

                        break;


                    case Command.SendActivityJoinInvite:
                        Logger.Trace("Got invite response ack.");
                        break;

                    case Command.CloseActivityJoinRequest:
                        Logger.Trace("Got invite response reject ack.");
                        break;

                    //we have no idea what we were sent
                    default:
                        Logger.Error("Unknown frame was received! {0}", response.Command);
                        return;
                }
                return;
            }

            Logger.Trace("Received a frame while we are disconnected. Ignoring. Cmd: {0}, Event: {1}", response.Command, response.Event);
        }

        private void ProcessDispatch(EventPayload response)
        {
            if (response.Command != Command.Dispatch) return;
            if (!response.Event.HasValue) return;

            switch (response.Event.Value)
            {
                //We are to join the server
                case ServerEvent.ActivitySpectate:
                    var spectate = response.GetObject<SpectateMessage>();
                    EnqueueMessage(spectate);
                    break;

                case ServerEvent.ActivityJoin:
                    var join = response.GetObject<JoinMessage>();
                    EnqueueMessage(join);
                    break;

                case ServerEvent.ActivityJoinRequest:
                    var request = response.GetObject<JoinRequestMessage>();
                    EnqueueMessage(request);
                    break;

                //Unknown dispatch event received. We should just ignore it.
                default:
                    Logger.Warning("Ignoring {0}", response.Event.Value);
                    break;
            }
        }

        #endregion

        #region Writing

        private void ProcessCommandQueue()
        {
            //Logger.Info("Checking command queue");

            //We are not ready yet, dont even try
            if (State != RpcState.Connected)
                return;

            //We are aborting, so we will just log a warning so we know this is probably only going to send the CLOSE
            if (aborting)
                Logger.Warning("We have been told to write a queue but we have also been aborted.");

            //Prepare some variables we will clone into with locks
            bool needsWriting = true;
            ICommand item = null;

            //Continue looping until we dont need anymore messages
            while (needsWriting && namedPipe.IsConnected)
            {
                lock (l_rtqueue)
                {
                    //Pull the value and update our writing needs
                    // If we have nothing to write, exit the loop
                    needsWriting = _rtqueue.Count > 0;
                    if (!needsWriting) break;

                    //Peek at the item
                    item = _rtqueue.Peek();
                }

                //Prepare the payload
                IPayload payload;

                try
                {
                    payload = item.PreparePayload(GetNextNonce());
                }
                catch (Exception e) when (e is InvalidOperationException
                    or NotSupportedException or JsonException)
                {
                    Logger.Error("Dropping a {0} command that could not be prepared: {1}",
                        item.GetType().Name, e.Message);

                    DequeueCommand(item);
                    continue;
                }

                Logger.Trace("Attempting to send payload: {0}", payload.Command);

                //Prepare the frame
                PipeFrame frame = new PipeFrame();
                if (item is CloseCommand)
                {
                    //We have been sent a close frame. We better just send a handwave
                    //Send it off to the server
                    SendHandwave();

                    //Queue the item
                    Logger.Trace("Handwave sent, ending queue processing.");
                    DequeueCommand(item);

                    //Stop sending any more messages
                    return;
                }
                else
                {
                    if (aborting)
                    {
                        //We are aborting, so just dequeue the message and dont bother sending it
                        Logger.Warning("- skipping frame because of abort.");
                        DequeueCommand(item);
                    }
                    else
                    {
                        //Prepare the frame. A payload that can't be serialized will never succeed, so drop it rather than
                        // letting the exception drop the connection: the command would stay at the head of the queue and
                        // every reconnect would fail on it again, blocking everything queued behind it forever.
                        try
                        {
                            frame.SetObject(Opcode.Frame, payload);
                        }
                        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or JsonException)
                        {
                            Logger.Error("Dropping a {0} command that could not be serialized: {1}", payload.Command, e.Message);
                            DequeueCommand(item);
                            continue;
                        }

                        //Write it and if it wrote perfectly fine, we will dequeue it
                        Logger.Trace("Sending payload: {0}", payload.Command);
#if DEBUG
                        Logger.Trace("\t- Frame: {0}", frame.Message);
#endif
                        if (namedPipe.WriteFrame(frame))
                        {
                            //We sent it, so now dequeue it
                            Logger.Trace("Sent Successfully.");
                            DequeueCommand(item);
                        }
                        else
                        {
                            //Something went wrong, so just giveup and wait for the next time around.
                            Logger.Warning("Something went wrong during writing!");
                            return;
                        }
                    }
                }
            }
        }

        #endregion

        #region Connection

        /// <summary>
        /// Establishes the handshake with the server. 
        /// </summary>
        /// <returns></returns>
        private void EstablishHandshake()
        {
            Logger.Trace("Attempting to establish a handshake...");

            //We are establishing a lock and not releasing it until we sent the handshake message.
            // We need to set the key, and it would not be nice if someone did things between us setting the key.

            //Check its state
            if (State != RpcState.Disconnected)
            {
                Logger.Error("State must be disconnected in order to start a handshake!");
                return;
            }

            //Send it off to the server
            Logger.Trace("Sending Handshake...");
            if (!namedPipe.WriteFrame(new PipeFrame(Opcode.Handshake, new Handshake() { Version = VERSION, ClientID = applicationID })))
            {
                Logger.Error("Failed to write a handshake.");
                return;
            }

            //This has to be done outside the lock
            SetConnectionState(RpcState.Connecting);
        }

        /// <summary>
        /// Establishes a fairwell with the server by sending a handwave.
        /// </summary>
        private void SendHandwave()
        {
            Logger.Info("Attempting to wave goodbye...");

            //Check its state
            if (State == RpcState.Disconnected)
            {
                Logger.Error("State must NOT be disconnected in order to send a handwave!");
                return;
            }

            //Send the handwave
            if (!namedPipe.WriteFrame(new PipeFrame(Opcode.Close, new Handshake() { Version = VERSION, ClientID = applicationID })))
            {
                Logger.Error("failed to write a handwave.");
                return;
            }
        }


        /// <summary>
        /// Attempts to connect to the pipe. Returns true on success
        /// </summary>
        /// <returns></returns>
        public bool AttemptConnection()
        {
            Thread previous;

            lock (l_states)
            {
                if (_disposed)
                    return false;

                previous = thread;

                if (previous != null && !shutdown && !aborting)
                    return false;
            }

            if (previous != null)
            {
                if (previous == Thread.CurrentThread ||
                    !previous.Join(2000))
                    return false;
            }

            lock (l_states)
            {
                if (_disposed || thread != null ||
                    _state != RpcState.Disconnected)
                    return false;

                if (aborting || shutdown)
                {
                    lock (l_rtqueue)
                        _rtqueue.Clear();

                    lock (l_rxqueue)
                        _rxqueue.Clear();
                }

                aborting = false;
                shutdown = false;
                delay.Reset();

                thread = new Thread(RunConnection)
                {
                    Name = "Discord IPC Thread",
                    IsBackground = true
                };

                thread.Start();
                return true;
            }
        }

        private void RunConnection()
        {
            try
            {
                MainLoop();
            }
            finally
            {
                bool disposeResources;
                lock (l_states)
                {
                    thread = null;
                    disposeResources = _disposed;
                }

                if (disposeResources)
                    DisposeResources();
            }
        }

        /// <summary>
        /// Sets the current state of the pipe, locking the l_states object for thread safety.
        /// </summary>
        /// <param name="state">The state to set it too.</param>
        private void SetConnectionState(RpcState state)
        {
            Logger.Trace("Setting the connection state to {0}", state.ToString().ToSnakeCase().ToUpperInvariant());
            lock (l_states)
            {
                _state = state;
            }
        }

        /// <summary>
        /// Closes the connection and disposes of resources. This will not force termination, but instead allow Discord disconnect us after we say goodbye. 
        /// <para>This option helps prevents ghosting in applications where the Process ID is a host and the game is executed within the host (ie: the Unity3D editor). This will tell Discord that we have no presence and we are closing the connection manually, instead of waiting for the process to terminate.</para>
        /// </summary>
        public void Shutdown()
        {
            Logger.Trace("Initiated shutdown procedure");

            //Clear the commands and enqueue the close before notifying the connection thread
            lock (l_rtqueue)
            {
                if (aborting || shutdown) return;

                _rtqueue.Clear();
                if (CLEAR_ON_SHUTDOWN) _rtqueue.Enqueue(new PresenceCommand() { PID = processID, Presence = null });
                _rtqueue.Enqueue(new CloseCommand());
                shutdown = true;
            }

            //Trigger the event
            SignalQueue();
        }

        /// <summary>
        /// Closes the connection and disposes of resources.
        /// </summary>
        public void Close()
        {
            if (thread == null)
            {
                Logger.Error("Cannot close as it is not available!");
                return;
            }

            if (aborting)
            {
                Logger.Error("Cannot abort as it has already been aborted");
                return;
            }

            //Set the abort state
            if (ShutdownOnly)
            {
                Shutdown();
                return;
            }

            //Terminate
            Logger.Trace("Updating Abort State...");
            aborting = true;
            SignalQueue();
        }


        /// <summary>
        /// Closes the connection and disposes resources. Identical to <see cref="Close"/> but ignores the "ShutdownOnly" value.
        /// </summary>
        public void Dispose()
        {
            Thread worker;
            INamedPipeClient pipe;
            bool disposeResources;

            lock (l_states)
            {
                if (_disposed)
                    return;

                _disposed = true;
                worker = thread;
                pipe = namedPipe;
                disposeResources = worker == null;

                if (!disposeResources)
                    Close();
            }

            if (disposeResources)
            {
                DisposeResources();
                return;
            }

            if (worker == Thread.CurrentThread || worker.Join(WorkerShutdownTimeout))
                return;

            Logger.Warning("RPC worker did not stop in time; closing the IPC pipe.");
            try
            {
                pipe?.Close();
            }
            catch (Exception ex)
            {
                Logger.Error("Failed to force-close the IPC pipe: {0}", ex.Message);
            }

            worker.Join(ForcedShutdownWait);
        }

        private void SignalQueue()
        {
            lock (l_states)
            {
                queueUpdatedEvent?.Set();
            }
        }

        private void DisposeResources()
        {
            INamedPipeClient pipe;
            AutoResetEvent updatedEvent;

            lock (l_states)
            {
                if (_resourcesDisposed)
                    return;

                _resourcesDisposed = true;
                pipe = namedPipe;
                namedPipe = null;
                updatedEvent = queueUpdatedEvent;
                queueUpdatedEvent = null;
            }

            if (pipe is ManagedNamedPipeClient managed)
                managed.Updated = null;

            try
            {
                pipe?.Dispose();
            }
            finally
            {
                updatedEvent?.Dispose();
            }
        }
        #endregion

    }

    /// <summary>
    /// State of the RPC connection
    /// </summary>
    internal enum RpcState
    {
        /// <summary>
        /// Disconnected from the discord client
        /// </summary>
        Disconnected,

        /// <summary>
        /// Connecting to the discord client. The handshake has been sent and we are awaiting the ready event
        /// </summary>
        Connecting,

        /// <summary>
        /// We are connect to the client and can send and receive messages.
        /// </summary>
        Connected
    }
}
