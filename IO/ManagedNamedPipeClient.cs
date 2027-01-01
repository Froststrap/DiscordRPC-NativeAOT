using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Threading;
using DiscordRPC.Logging;

namespace DiscordRPC.IO
{
    /// <summary>
    /// The default pipe client: a named pipe on Windows, and Discord's Unix domain socket everywhere else.
    /// </summary>
    public sealed class ManagedNamedPipeClient : INamedPipeClient
    {
        private const int MaxFrameSize = 1024 * 1024;
        private const int WindowsConnectTimeout = 100;

        private readonly ConcurrentQueue<PipeFrame> _frames = new ConcurrentQueue<PipeFrame>();
        private readonly object _writeLock = new object();
        private readonly object _streamLock = new();

        private Stream _stream;
        private volatile bool _disposed;

        /// <inheritdoc/>
        public ILogger Logger { get; set; } = new NullLogger();

        /// <summary>
        /// Called from the read thread when a frame has been queued or the pipe has closed, so the connection doesn't have to wait for its next poll.
        /// </summary>
        internal Action Updated { get; set; }

        /// <inheritdoc/>
        public bool IsConnected
        {
            get
            {
                if (_disposed)
                    return false;

                Stream stream = Volatile.Read(ref _stream);

                if (stream == null)
                    return false;

                try
                {
                    return stream is not NamedPipeClientStream pipe || pipe.IsConnected;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <inheritdoc/>
        public int ConnectedPipe { get; private set; } = -1;

        /// <inheritdoc/>
        public bool Connect(int pipe)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (pipe >= PipeLocation.MaximumPipeVariations)
                throw new ArgumentOutOfRangeException(nameof(pipe), "Argument cannot be greater than 9");

            Close();

            int start = pipe < 0 ? 0 : pipe;
            int end = pipe < 0 ? PipeLocation.MaximumPipeVariations : pipe + 1;

            foreach (string location in PipeLocation.GetPipes(start, end))
            {
                Stream stream = OperatingSystem.IsWindows() ? ConnectWindows(location) : ConnectUnix(location);

                if (stream == null)
                    continue;

                Logger.Info("Connected to '{0}'", location);
                Start(stream, PipeLocation.GetIndex(location));
                return true;
            }

            return false;
        }

        /// <inheritdoc/>
        public bool ReadFrame(out PipeFrame frame) => _frames.TryDequeue(out frame);

        /// <inheritdoc/>
        public bool WriteFrame(PipeFrame frame)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            Stream stream = Volatile.Read(ref _stream);

            if (stream == null)
            {
                Logger.Error("Failed to write frame because the stream is closed");
                return false;
            }

            if (frame.Data == null)
                frame.Data = Array.Empty<byte>();

            try
            {
                lock (_writeLock)
                {
                    frame.WriteStream(stream);
                    stream.Flush();
                }

                return true;
            }
            catch (Exception ex)
            {
                Logger.Error("Failed to write frame: {0}", ex.Message);
                return false;
            }
        }

        /// <inheritdoc/>
        public void Close()
        {
            Stream stream = Interlocked.Exchange(ref _stream, null);

            if (stream == null)
                return;

            try { stream.Dispose(); }
            catch (Exception) { }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            Close();
        }

        private void Start(Stream stream, int pipe)
        {
            lock (_streamLock)
            {
                _frames.Clear();
                ConnectedPipe = pipe;
                Volatile.Write(ref _stream, stream);
            }

            Thread reader = new Thread(() => ReadLoop(stream))
            {
                IsBackground = true,
                Name = "Discord IPC Read"
            };

            reader.Start();
        }

        private void ReadLoop(Stream stream)
        {
            byte[] header = new byte[8];

            try
            {
                while (!_disposed &&
                       ReferenceEquals(Volatile.Read(ref _stream), stream))
                {
                    stream.ReadExactly(header);

                    uint opcode = BitConverter.ToUInt32(header, 0);
                    uint length = BitConverter.ToUInt32(header, 4);

                    if (length > MaxFrameSize)
                    {
                        Logger.Error("Closing the pipe: received a frame of {0} bytes, which is over the limit of {1}", length, MaxFrameSize);
                        break;
                    }

                    byte[] data = new byte[length];
                    stream.ReadExactly(data);

                    lock (_streamLock)
                    {
                        if (!ReferenceEquals(
                            Volatile.Read(ref _stream), stream))
                            break;

                        _frames.Enqueue(new PipeFrame
                        {
                            Opcode = (Opcode)opcode,
                            Data = data
                        });
                    }

                    Updated?.Invoke();
                }
            }
            catch (Exception ex)
            {
                Logger.Trace("Discord IPC read loop ended: {0}", ex.Message);
            }
            finally
            {
                if (ReferenceEquals(
                    Interlocked.CompareExchange(ref _stream, null, stream),
                    stream))
                {
                    try { stream.Dispose(); }
                    catch (Exception) { }

                    Updated?.Invoke();
                }
            }
        }

        private NamedPipeClientStream ConnectWindows(string name)
        {
            NamedPipeClientStream stream = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);

            try
            {
                stream.Connect(WindowsConnectTimeout);
                return stream;
            }
            catch (Exception ex)
            {
                Logger.Trace("Could not connect to '{0}': {1}", name, ex.Message);
                stream.Dispose();
                return null;
            }
        }

        private NetworkStream ConnectUnix(string path)
        {
            if (!File.Exists(path))
                return null;

            Socket socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

            try
            {
                socket.Connect(new UnixDomainSocketEndPoint(path));
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                Logger.Trace("Could not connect to '{0}': {1}", path, ex.Message);
                socket.Dispose();
                return null;
            }
        }
    }
}
