using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Azom.Sdk
{
    /// <summary>
    /// A UDP server on 127.0.0.1 with its own receive thread: bind, the receive loop,
    /// and an idempotent start and stop that never throw (a bad port must not stop
    /// plugin startup; errors land in <see cref="Status"/> and the log). Subclasses
    /// handle each datagram.
    /// </summary>
    public abstract class LoopbackUdpServer : IDisposable
    {
        private readonly int _port;
        private readonly string _tag;
        private readonly string _label;
        private readonly string _threadName;
        private readonly object _stateGate = new object();
        private UdpClient? _udp;
        private Thread? _thread;
        private volatile bool _stopRequested;
        private volatile bool _running;
        private string _status = "Disabled";
        private int _boundPort;

        /// <param name="tag">Log prefix, e.g. "[Sdk]".</param>
        /// <param name="label">What the log calls the server, e.g. "CoAP server".</param>
        private protected LoopbackUdpServer(int port, string tag, string label, string threadName)
        {
            _port = port;
            _tag = tag;
            _label = label;
            _threadName = threadName;
        }

        /// <summary>Human-readable status string surfaced to the UI tab.</summary>
        public string Status
        {
            get { lock (_stateGate) return _status; }
        }

        /// <summary>Appended to the "listening" log line.</summary>
        private protected virtual string ListeningDetail => "";

        /// <summary>Bind the socket and start the receive thread. Idempotent; never throws.</summary>
        public void Start()
        {
            lock (_stateGate)
            {
                if (_running)
                {
                    MozaLog.Warn($"{_tag} {_label} already running; Start() ignored.");
                    return;
                }

                try
                {
                    var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, _port));
                    LoopbackUdpSocket.DisableConnectionReset(udp, _tag);

                    // No ReceiveTimeout: the receive loop waits with Socket.Poll. A
                    // ReceiveTimeout throws SocketException(TimedOut) every wake-up, and
                    // SimHub's AppDomain.FirstChanceException listener logs every throw
                    // regardless of catch — thousands of stack traces in SimHub.txt.

                    _udp = udp;
                    _boundPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
                    _stopRequested = false;
                    _thread = new Thread(ReceiveLoop) { IsBackground = true, Name = _threadName };
                    _running = true;
                    _status = $"Listening on 127.0.0.1:{_boundPort}";
                    _thread.Start();

                    MozaLog.Info($"{_tag} {_label} listening on 127.0.0.1:{_boundPort}{ListeningDetail}");
                }
                catch (SocketException sx)
                {
                    _status = sx.SocketErrorCode == SocketError.AddressAlreadyInUse
                        ? $"Port {_port} in use by another process"
                        : $"Error: {sx.SocketErrorCode} ({sx.Message})";
                    MozaLog.Error($"{_tag} {_label} bind failed on port {_port}: {sx.SocketErrorCode}: {sx.Message}");
                    CleanupSocketLocked();
                }
                catch (Exception ex)
                {
                    _status = $"Error: {ex.Message}";
                    MozaLog.Error($"{_tag} {_label} start failed: {ex}");
                    CleanupSocketLocked();
                }
            }
        }

        /// <summary>
        /// Stop the receive thread and close the socket. Idempotent. Waits at most 1 s
        /// for the thread; one that doesn't exit is left as a background daemon.
        /// </summary>
        public void Stop()
        {
            Thread? t;
            lock (_stateGate)
            {
                if (!_running && _udp == null)
                {
                    _status = "Disabled";
                    return;
                }
                _stopRequested = true;
                t = _thread;
                // Closed inside the lock so the loop's next Poll/Receive sees an
                // ObjectDisposedException; the Poll budget re-checks the stop flag
                // where Close doesn't interrupt a blocked Receive.
                try { _udp?.Close(); } catch { }
            }

            if (t != null)
            {
                try
                {
                    if (!t.Join(1000))
                        MozaLog.Warn($"{_tag} {_label} receive thread did not exit within 1s; leaving as background daemon.");
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"{_tag} {_label} thread join: {ex.Message}");
                }
            }

            lock (_stateGate)
            {
                CleanupSocketLocked();
                _running = false;
                _thread = null;
                _status = "Disabled";
                _boundPort = 0;
            }

            try { OnStopped(); } catch { }
            MozaLog.Info($"{_tag} {_label} stopped");
        }

        public void Dispose() => Stop();

        /// <summary>After the socket is closed and the thread gone.</summary>
        private protected virtual void OnStopped() { }

        /// <summary>One datagram, on the receive thread.</summary>
        private protected abstract void HandleDatagram(UdpClient udp, IPEndPoint remote, byte[] datagram);

        /// <summary><see cref="HandleDatagram"/> threw (already logged). Default: no reply.</summary>
        private protected virtual void OnHandlerFailed(UdpClient udp, IPEndPoint remote, byte[] datagram) { }

        private void ReceiveLoop()
        {
            UdpClient? udp;
            lock (_stateGate) udp = _udp;

            while (!_stopRequested && udp != null)
            {
                // Up to 200 ms for data or the stop check. Poll returns false on a
                // timeout (no exception); Receive runs only once it says data is ready.
                bool ready;
                try
                {
                    ready = udp.Client.Poll(200_000, SelectMode.SelectRead);
                }
                catch (SocketException sx)
                {
                    if (sx.SocketErrorCode == SocketError.Interrupted) break;
                    if (sx.SocketErrorCode == SocketError.OperationAborted) break;
                    if (_stopRequested) break;
                    MozaLog.Debug($"{_tag} {_label} poll socket error: {sx.SocketErrorCode}: {sx.Message}");
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                if (!ready) continue;

                IPEndPoint remote;
                byte[] datagram;
                try
                {
                    var any = new IPEndPoint(IPAddress.Any, 0);
                    datagram = udp.Receive(ref any);
                    remote = any;
                }
                catch (SocketException sx)
                {
                    if (sx.SocketErrorCode == SocketError.Interrupted) break;
                    if (sx.SocketErrorCode == SocketError.OperationAborted) break;
                    if (_stopRequested) break;
                    MozaLog.Debug($"{_tag} {_label} receive socket error: {sx.SocketErrorCode}: {sx.Message}");
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (_stopRequested) break;
                    MozaLog.Warn($"{_tag} {_label} receive failed: {ex.GetType().Name}: {ex.Message}");
                    continue;
                }

                if (remote == null || datagram == null || datagram.Length == 0) continue;

                try
                {
                    HandleDatagram(udp, remote, datagram);
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"{_tag} {_label} handler threw: {ex.GetType().Name}: {ex.Message}");
                    try { OnHandlerFailed(udp, remote, datagram); } catch { }
                }
            }
        }

        // must hold _stateGate
        private void CleanupSocketLocked()
        {
            if (_udp == null) return;
            try { _udp.Close(); } catch { }
            try { ((IDisposable)_udp).Dispose(); } catch { }
            _udp = null;
        }
    }
}
