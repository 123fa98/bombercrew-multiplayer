using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Coop.Net
{
    /// <summary>Host side: listens for one guest, pushes world snapshots, receives guest commands.</summary>
    internal class NetHost
    {
        public const int DefaultPort = 27015;

        private TcpListener _listener;
        private TcpClient _client;
        private NetworkStream _stream;
        private Thread _acceptThread, _sendThread, _recvThread;
        private volatile bool _running;

        private readonly object _sendLock = new object();
        private readonly LockedQueue<byte[]> _cmdQueue = new LockedQueue<byte[]>();
        private byte[] _pendingState;
        private byte[] _pendingSession;

        private readonly LockedQueue<InMsg> _inbox = new LockedQueue<InMsg>();

        public volatile bool Listening;
        public volatile bool Connected;
        public volatile int Port;
        public string GuestName = "";
        public string RemoteEndPoint = "";
        public int StatesSent;
        public int StatesDropped;

        // keepalive
        private volatile int _lastRecvTick;
        private volatile int _lastPingTick;
        private const int PingIntervalMs = 2000;
        private const int TimeoutMs = 8000;

        public class InMsg
        {
            public byte Type;
            public byte[] Payload;
        }

        public void Start(int port)
        {
            if (_running) return;
            Port = port;
            try
            {
                _listener = new TcpListener(IPAddress.Any, port);
                _listener.Start();
            }
            catch (Exception e)
            {
                CoopPlugin.Log.LogWarning("Host start failed: " + e.Message);
                Listening = false;
                return;
            }

            _running = true;
            Listening = true;

            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "CoopAccept" };
            _acceptThread.Start();

            _sendThread = new Thread(SendLoop) { IsBackground = true, Name = "CoopSend" };
            _sendThread.Start();

            CoopPlugin.Log.LogInfo("Hosting on 0.0.0.0:" + port);
        }

        public void Stop()
        {
            _running = false;
            Listening = false;
            Connected = false;
            try { if (_client != null) _client.Close(); } catch { }
            try { if (_listener != null) _listener.Stop(); } catch { }
            _client = null;
            _stream = null;
            _cmdQueue.Clear();
            Interlocked.Exchange(ref _pendingState, null);
            Interlocked.Exchange(ref _pendingSession, null);
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient c = null;
                try
                {
                    c = _listener.AcceptTcpClient();
                }
                catch
                {
                    if (!_running) return;
                    Thread.Sleep(200);
                    continue;
                }

                // A previous guest may still be half-open; close it so the new guest
                // cleanly takes over (reconnect support).
                TcpClient prev = _client;
                if (prev != null && prev != c)
                {
                    try { prev.Close(); } catch { }
                }

                try
                {
                    c.NoDelay = true;
                    _client = c;
                    _stream = c.GetStream();
                    RemoteEndPoint = c.Client.RemoteEndPoint != null ? c.Client.RemoteEndPoint.ToString() : "?";
                    Connected = true;
                    GuestName = "";
                    _lastRecvTick = Environment.TickCount;
                    _lastPingTick = Environment.TickCount;
                    CoopPlugin.Log.LogInfo("Guest connected from " + RemoteEndPoint);

                    byte[] name = System.Text.Encoding.UTF8.GetBytes("主机");
                    SendRaw(NetIo.Build(NetIo.MSG_WELCOME, name));

                    _recvThread = new Thread(RecvLoop) { IsBackground = true, Name = "CoopRecv" };
                    _recvThread.Start(c);
                }
                catch (Exception e)
                {
                    CoopPlugin.Log.LogWarning("Accept setup failed: " + e.Message);
                }
            }
        }

        private void RecvLoop(object state)
        {
            TcpClient c = (TcpClient)state;
            var s = c.GetStream();
            while (_running)
            {
                byte type;
                byte[] payload;
                if (!NetIo.ReadMessage(s, out type, out payload))
                    break;

                _lastRecvTick = Environment.TickCount;

                if (type == NetIo.MSG_HELLO)
                {
                    try { GuestName = System.Text.Encoding.UTF8.GetString(payload); } catch { }
                    CoopPlugin.Log.LogInfo("Guest name: " + GuestName);
                }
                else if (type == NetIo.MSG_PONG)
                {
                    // keepalive reply; nothing else to do
                }
                else
                {
                    _inbox.Enqueue(new InMsg { Type = type, Payload = payload });
                }
            }

            if (_running)
            {
                CoopPlugin.Log.LogInfo("Guest disconnected");
                Connected = false;
                GuestName = "";
            }
            try { c.Close(); } catch { }
            _client = null;
            _stream = null;
        }

        private void SendLoop()
        {
            while (_running)
            {
                var s = _stream;
                if (s == null || !Connected)
                {
                    _cmdQueue.Clear();
                    Interlocked.Exchange(ref _pendingState, null);
                    Interlocked.Exchange(ref _pendingSession, null);
                    Thread.Sleep(30);
                    continue;
                }

                try
                {
                    byte[] cmd;
                    while (_cmdQueue.TryDequeue(out cmd))
                        SendRaw(cmd);

                    byte[] session = Interlocked.Exchange(ref _pendingSession, null);
                    if (session != null)
                        SendRaw(session);

                    byte[] state = Interlocked.Exchange(ref _pendingState, null);
                    if (state != null)
                    {
                        lock (_sendLock)
                        {
                            s.Write(state, 0, state.Length);
                            s.Flush();
                        }
                        StatesSent++;
                    }

                    // Keepalive: ping periodically, drop the guest if it stops replying.
                    int now = Environment.TickCount;
                    if (now - _lastPingTick >= PingIntervalMs)
                    {
                        _lastPingTick = now;
                        if (now - _lastRecvTick > TimeoutMs)
                        {
                            CoopPlugin.Log.LogWarning("Guest timed out (no reply to keepalive)");
                            Connected = false;
                            try { s.Close(); } catch { }
                            continue;
                        }
                        SendRaw(NetIo.Build(NetIo.MSG_PING, null));
                    }

                    Thread.Sleep(10);
                }
                catch (Exception)
                {
                    Thread.Sleep(100);
                }
            }
        }

        private void SendRaw(byte[] msg)
        {
            var s = _stream;
            if (s == null) return;
            try
            {
                lock (_sendLock)
                {
                    s.Write(msg, 0, msg.Length);
                    s.Flush();
                }
            }
            catch { }
        }

        /// <summary>Queue a world snapshot; replaces any unsent snapshot (latest wins).</summary>
        public void SendState(byte[] snapshot)
        {
            if (!Connected) return;
            byte[] old = Interlocked.Exchange(ref _pendingState, NetIo.Build(NetIo.MSG_STATE, snapshot));
            if (old != null) StatesDropped++;
        }

        /// <summary>Queue a session message; replaces any unsent session (latest wins).</summary>
        public void SendSession(byte[] payload)
        {
            if (!Connected) return;
            Interlocked.Exchange(ref _pendingSession, NetIo.Build(NetIo.MSG_SESSION, payload));
        }

        public void SendCommand(byte[] payload)
        {
            if (!Connected) return;
            _cmdQueue.Enqueue(NetIo.Build(NetIo.MSG_CMD, payload));
        }

        public bool TryDequeueInbox(out InMsg msg)
        {
            return _inbox.TryDequeue(out msg);
        }

        public static List<string> GetLocalIPv4()
        {
            var result = new List<string>();
            try
            {
                foreach (var ip in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                        result.Add(ip.ToString());
                }
            }
            catch { }
            return result;
        }
    }
}
