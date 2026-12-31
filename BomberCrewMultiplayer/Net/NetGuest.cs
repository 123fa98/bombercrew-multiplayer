using System;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Coop.Net
{
    /// <summary>Guest side: connects to host, sends commands, receives world snapshots.</summary>
    internal class NetGuest
    {
        private TcpClient _client;
        private NetworkStream _stream;
        private Thread _connectThread, _recvThread;
        private volatile bool _running;

        private readonly object _sendLock = new object();
        private readonly LockedQueue<InMsg> _inbox = new LockedQueue<InMsg>();
        private byte[] _pendingState;
        private byte[] _pendingSession;

        public volatile bool Connecting;
        public volatile bool Connected;
        public string HostIp = "";
        public int Port;
        public string HostName = "";
        public string LastError = "";
        public int StatesReceived;
        /// <summary>Id assigned by the host in MSG_WELCOME (0 before handshake).</summary>
        public byte ClientId;

        public class InMsg
        {
            public byte Type;
            public byte[] Payload;
        }

        /// <summary>Latest received snapshot; consumed by the main thread.</summary>
        public byte[] TakeLatestState()
        {
            return Interlocked.Exchange(ref _pendingState, null);
        }

        /// <summary>Latest received session message; consumed by the main thread.</summary>
        public byte[] TakeLatestSession()
        {
            return Interlocked.Exchange(ref _pendingSession, null);
        }

        public void Connect(string ip, int port)
        {
            if (_running) return;
            _running = true;
            HostIp = ip;
            Port = port;
            Connecting = true;
            LastError = "";
            // v1.1.9: clear the handshake results of the previous connection so a
            // reconnect never looks "already handshaken" (stale ClientId/HostName).
            ClientId = 0;
            HostName = "";

            _connectThread = new Thread(ConnectThread) { IsBackground = true, Name = "CoopConnect" };
            _connectThread.Start();
        }

        private void ConnectThread()
        {
            try
            {
                var c = new TcpClient();
                c.NoDelay = true;
                var ar = c.BeginConnect(HostIp, Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(5000))
                {
                LastError = Loc.T("连接超时");
                    try { c.Close(); } catch { }
                    Connecting = false;
                    _running = false;
                    return;
                }
                c.EndConnect(ar);
                _client = c;
                _stream = c.GetStream();
                Connected = true;
                Connecting = false;
                CoopPlugin.Log.LogInfo("Connected to host " + HostIp + ":" + Port);

                var hello = new PayloadWriter();
                hello.Byte(NetIo.PROTOCOL_VERSION);
                hello.Str(Environment.UserName ?? "guest");
                SendRaw(NetIo.Build(NetIo.MSG_HELLO, hello.ToArray()));

                _recvThread = new Thread(RecvLoop) { IsBackground = true, Name = "CoopGuestRecv" };
                _recvThread.Start();
            }
            catch (Exception e)
            {
                LastError = e.Message;
                Connecting = false;
                Connected = false;
                _running = false;
                CoopPlugin.Log.LogWarning("Connect failed: " + e.Message);
            }
        }

        private void RecvLoop()
        {
            var s = _stream;
            var myClient = _client;
            while (_running && s != null)
            {
                byte type;
                byte[] payload;
                if (!NetIo.ReadMessage(s, out type, out payload))
                    break;

                if (type == NetIo.MSG_STATE)
                {
                    Interlocked.Exchange(ref _pendingState, payload);
                    StatesReceived++;
                }
                else if (type == NetIo.MSG_SESSION)
                {
                    Interlocked.Exchange(ref _pendingSession, payload);
                }
                else if (type == NetIo.MSG_WELCOME)
                {
                    if (payload == null || payload.Length < 2 || payload[0] != NetIo.PROTOCOL_VERSION)
                    {
                    LastError = Loc.T("协议版本不一致，请双方更新到同一版本");
                        CoopPlugin.Log.LogWarning("Host rejected this client: protocol mismatch");
                        break;
                    }
                    ClientId = payload[1];
                    try { HostName = Encoding.UTF8.GetString(payload, 2, payload.Length - 2); } catch { }
                }
                else if (type == NetIo.MSG_BYE)
                {
                try { LastError = Encoding.UTF8.GetString(payload); } catch { LastError = Loc.T("主机拒绝了连接"); }
                    CoopPlugin.Log.LogWarning("Host said bye: " + LastError);
                    break;
                }
                else if (type == NetIo.MSG_PING)
                {
                    // Reply immediately to keepalive.
                    SendRaw(NetIo.Build(NetIo.MSG_PONG, null));
                }
                else
                {
                    _inbox.Enqueue(new InMsg { Type = type, Payload = payload });
                }
            }

            // v1.1.9: only touch shared state if this loop still owns the current
            // connection. A reconnect (Connect after Disconnect) can already have
            // installed a NEW client while this old loop is still unwinding — the
            // old loop must not reset the new connection's Connected/_running flags.
            if (ReferenceEquals(_client, myClient))
            {
                if (_running)
                {
                    CoopPlugin.Log.LogWarning("Disconnected from host");
                    _running = false;   // allow a clean reconnect via Connect()
                }
                Connected = false;
                Connecting = false;
                _client = null;
                _stream = null;
            }

            // release this connection's socket (v1.1.8)
            try { if (myClient != null) myClient.Close(); } catch { }
        }

        public void Disconnect()
        {
            _running = false;
            Connected = false;
            Connecting = false;
            try { if (_client != null) _client.Close(); } catch { }
            _client = null;
            _stream = null;
            _pendingState = null;
            _pendingSession = null;
        }

        private void SendRaw(byte[] msg)
        {
            var s = _stream;
            if (s == null || !Connected) return;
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

        public void SendCommand(byte[] payload)
        {
            if (!Connected) return;
            SendRaw(NetIo.Build(NetIo.MSG_CMD, payload));
        }

        public bool TryDequeueInbox(out InMsg msg)
        {
            return _inbox.TryDequeue(out msg);
        }
    }
}
