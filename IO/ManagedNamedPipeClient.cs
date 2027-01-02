using System;
using System.Collections.Generic;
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
        private const int MaxQueuedFrames = 128;
        private const int WindowsConnectTimeout = 100;
        private const int UnixConnectTimeout = 1000;
        private const int WriteTimeout = 5000;

        private readonly Queue<PipeFrame> _frames = new Queue<PipeFrame>();
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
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
            return Connect(pipe, null);
        }

        internal bool Connect(int pipe, Func<bool> shouldStop)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (pipe >= PipeLocation.MaximumPipeVariations)
                throw new ArgumentOutOfRangeException(nameof(pipe),
                    "Argument cannot be greater than 9");

            Close();

            int start = pipe < 0 ? 0 : pipe;
            int end = pipe < 0 ? PipeLocation.MaximumPipeVariations : pipe + 1;

            foreach (string location in PipeLocation.GetPipes(start, end))
            {
                if (_disposed || shouldStop?.Invoke() == true)
                    return false;

                Stream stream = OperatingSystem.IsWindows() ? ConnectWindows(location) : ConnectUnix(location);

                if (stream == null)
                    continue;

                if (_disposed || shouldStop?.Invoke() == true)
                {
                    DisposeStream(stream);
                    return false;
                }

                Logger.Info("Connected to '{0}'", location);
                Start(stream, PipeLocation.GetIndex(location));
                return true;
            }

            return false;
        }

        /// <inheritdoc/>
        public bool ReadFrame(out PipeFrame frame)
        {
            lock (_streamLock)
            {
                if (_frames.Count == 0)
                {
                    frame = default;
                    return false;
                }

                frame = _frames.Dequeue();
                return true;
            }
        }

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

            using CancellationTokenSource timeout = new CancellationTokenSource(WriteTimeout);
            bool writeLockTaken = false;

            try
            {
                _writeLock.Wait(timeout.Token);
                writeLockTaken = true;

                byte[] buffer = new byte[8 + frame.Data.Length];
                BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), (uint)frame.Opcode);
                BitConverter.TryWriteBytes(buffer.AsSpan(4, 4), frame.Length);
                frame.Data.CopyTo(buffer, 8);

                stream.WriteAsync(buffer.AsMemory(), timeout.Token).AsTask().GetAwaiter().GetResult();
                stream.FlushAsync(timeout.Token).GetAwaiter().GetResult();

                return true;
            }
            catch (OperationCanceledException)
            {
                CloseStream(stream);
                Logger.Error("Timed out writing frame; closing the pipe");
                return false;
            }
            catch (Exception ex)
            {
                CloseStream(stream);
                Logger.Error("Failed to write frame: {0}", ex.Message);
                return false;
            }
            finally
            {
                if (writeLockTaken)
                    _writeLock.Release();
            }
        }

        /// <inheritdoc/>
        public void Close()
        {
            Stream stream = Interlocked.Exchange(ref _stream, null);

            if (stream == null)
                return;

            DisposeStream(stream);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            Close();

            lock (_streamLock)
                _frames.Clear();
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

        private void CloseStream(Stream stream)
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _stream, null, stream), stream))
                DisposeStream(stream);
        }

        private static void DisposeStream(Stream stream)
        {
            try { stream.Dispose(); }
            catch (Exception) { }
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

                        if (_frames.Count >= MaxQueuedFrames)
                        {
                            Logger.Warning("Too many queued IPC frames, closing the pipe.");
                            break;
                        }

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
                    DisposeStream(stream);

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
                using var timeout = new CancellationTokenSource(UnixConnectTimeout);
                socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token)
                    .AsTask().GetAwaiter().GetResult();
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
