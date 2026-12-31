using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Coop.Net
{
    /// <summary>
    /// Host side (v1.0 / 4 players): listens for up to 3 guests, keeps one receive
    /// thread per guest, broadcasts world snapshots / session state / commands to
    /// all of them, and relays a guest's command to the *other* guests.
    ///
    /// The host itself is always an authority, even with zero guests connected
    /// (Listening == true). All game logic still runs exactly once on the host;
    /// every guest receives the same stream.
    /// </summary>
    internal class NetHost
    {
        public const int DefaultPort = 27015;
        /// <summary>Maximum guests. Host + 3 guests = 4 players.</summary>
        public const int MaxClients = 3;

        private const int PingIntervalMs = 2000;
        private const int TimeoutMs = 8000;
        /// <summary>Outbound write granularity (see SendTo). Large frames are sliced
        /// so a single write never trips the socket send-timeout on a slow tunnel.</summary>
        private const int SendChunkSize = 16 * 1024;

        private sealed class Client
        {
            public int Id;
            public TcpClient Tcp;
            public NetworkStream Stream;
            public Thread RecvThread;
            public string Name = "";
            public string EndPoint = "";
            public volatile int LastRecvTick;
            public volatile int LastPingTick;
            public volatile bool Alive = true;
            public readonly object SendLock = new object();
        }

        /// <summary>One outbound frame. Either broadcast, or targeted/excluded.</summary>
        private sealed class OutMsg
        {
            public byte[] Data;
            public int ExcludeId = -1;
            public int OnlyId = -1;
        }

        public class InMsg
        {
            public byte Type;
            public byte[] Payload;
            /// <summary>Id of the guest that sent this (0 = host-local).</summary>
            public int SenderId;
        }

        public struct ClientInfo
        {
            public int Id;
            public string Name;
            public string EndPoint;
        }

        private TcpListener _listener;
        private Thread _acceptThread, _sendThread;
        private volatile bool _running;

        private readonly object _clientsLock = new object();
        private readonly List<Client> _clients = new List<Client>();
        private readonly LockedQueue<OutMsg> _outbox = new LockedQueue<OutMsg>();
        private readonly LockedQueue<InMsg> _inbox = new LockedQueue<InMsg>();
        /// <summary>Ids of freshly accepted guests, consumed by the host's main thread.</summary>
        private readonly LockedQueue<int> _joins = new LockedQueue<int>();

        private byte[] _pendingState;
        private byte[] _pendingSession;
        private byte[] _lastSession;      // newest session snapshot, replayed to newcomers
        private int _nextId = 1;
        private volatile int _clientCount;

        public volatile bool Listening;
        public volatile bool Connected;   // at least one guest is online
        public volatile int Port;
        public int StatesSent;
        public int StatesDropped;

        public int ClientCount { get { return _clientCount; } }
        public int MaxGuests { get { return MaxClients; } }

        // ------------------------------------------------------------------
        // lifecycle
        // ------------------------------------------------------------------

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

            CoopPlugin.Log.LogInfo("Hosting on 0.0.0.0:" + port + " (max " + (MaxClients + 1) + " players)");
        }

        public void Stop()
        {
            _running = false;
            Listening = false;
            Connected = false;
            try { if (_listener != null) _listener.Stop(); } catch { }

            Client[] snapshot = Snapshot();
            for (int i = 0; i < snapshot.Length; i++)
            {
                snapshot[i].Alive = false;
                try { snapshot[i].Tcp.Close(); } catch { }
            }
            lock (_clientsLock)
            {
                _clients.Clear();
                _clientCount = 0;
            }
            _outbox.Clear();
            _inbox.Clear();
            _joins.Clear();
            Interlocked.Exchange(ref _pendingState, null);
            Interlocked.Exchange(ref _pendingSession, null);
            _lastSession = null;
        }

        // ------------------------------------------------------------------
        // accept
        // ------------------------------------------------------------------

        private static int Now() { return Environment.TickCount; }

        /// <summary>TickCount-safe elapsed milliseconds (handles int wraparound).</summary>
        private static uint Elapsed(int now, int then)
        {
            return unchecked((uint)(now - then));
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient tcp = null;
                try
                {
                    tcp = _listener.AcceptTcpClient();
                }
                catch
                {
                    if (!_running) return;
                    Thread.Sleep(200);
                    continue;
                }

                Client client = null;
                bool full = false;
                lock (_clientsLock)
                {
                    if (_clients.Count >= MaxClients)
                    {
                        full = true;
                    }
                    else
                    {
                        int now = Now();
                        client = new Client
                        {
                            Id = _nextId++,
                            Tcp = tcp,
                            EndPoint = tcp.Client.RemoteEndPoint != null
                                ? tcp.Client.RemoteEndPoint.ToString() : "?",
                            LastRecvTick = now,
                            LastPingTick = now,
                        };
                    }
                }

                if (full)
                {
                    // v1.1.8: tell the rejected guest WHY. Closing the socket right
                    // after writing BYE turned the close into an RST (the guest sends
                    // HELLO immediately and nobody had read it yet), so the BYE frame
                    // was discarded and the guest only saw a generic disconnect.
                    // Write BYE, half-close, briefly drain whatever the guest sent,
                    // then close cleanly.
                    try
                    {
                        var s = tcp.GetStream();
                        byte[] bye = NetIo.Build(NetIo.MSG_BYE,
                            Encoding.UTF8.GetBytes(Loc.F("房间已满（最多 {0} 人）", MaxClients + 1)));
                        s.Write(bye, 0, bye.Length);
                        s.Flush();
                    }
                    catch { }
                    try { tcp.Client.Shutdown(SocketShutdown.Send); } catch { }
                    // Drain any bytes the guest already sent (its HELLO) on a detached
                    // thread, then close — this keeps the accept loop responsive and
                    // avoids turning the close into an RST that would discard BYE.
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            tcp.ReceiveTimeout = 1500;
                            var s = tcp.GetStream();
                            var buf = new byte[256];
                            while (s.Read(buf, 0, buf.Length) > 0) { }
                        }
                        catch { }
                        try { tcp.Close(); } catch { }
                    });
                    CoopPlugin.Log.LogWarning("Rejected guest: room full (" + MaxClients + " guests)");
                    continue;
                }

                try
                {
                    tcp.NoDelay = true;
                    // v1.3.21: a session snapshot can carry ~135 KB of save JSON.
                    // A single Stream.Write of that whole frame could exceed the
                    // send-timeout on a slow tunnel (Radmin/VPN relay) and get the
                    // guest dropped right after "sent session". SendTo() now writes
                    // large frames in bounded chunks, so each write stays well under
                    // this timeout; 5 s is still enough of a cap that one stalled
                    // guest cannot block the send loop forever.
                    tcp.SendTimeout = 5000;
                    client.Stream = tcp.GetStream();

                    lock (_clientsLock)
                    {
                        _clients.Add(client);
                        _clientCount = _clients.Count;
                        Connected = true;
                    }

                    // Handshake carries the protocol version and the assigned id.
                    // v1.3.23: WELCOME and the cached session are queued to the send
                    // thread instead of written from the accept thread. Writing the
                    // (up to ~135 KB) cached session inline here could block the
                    // accept loop for several seconds on a slow link (5 s send
                    // timeout per 16 KB chunk), delaying every other guest's join.
                    var w = new PayloadWriter();
                    w.Byte(NetIo.PROTOCOL_VERSION);
                    w.Byte((byte)client.Id);
                    w.Str(Environment.UserName ?? "host");
                    _outbox.Enqueue(new OutMsg
                    { Data = NetIo.Build(NetIo.MSG_WELCOME, w.ToArray()), OnlyId = client.Id });

                    // A guest joining mid-game needs the current lobby/mission state
                    // immediately; the periodic 0.5 s poll would be too slow.
                    byte[] session = _lastSession;
                    if (session != null)
                        _outbox.Enqueue(new OutMsg
                        { Data = NetIo.Build(NetIo.MSG_SESSION, session), OnlyId = client.Id });

                    client.RecvThread = new Thread(RecvLoop)
                    { IsBackground = true, Name = "CoopRecv" + client.Id };
                    client.RecvThread.Start(client);

                    // Tell the host's main thread to send THIS guest a session
                    // snapshot. Broadcasting it would drag guests already in
                    // flight back to the airbase (SessionSync.Apply -> LoadGame).
                    _joins.Enqueue(client.Id);

                    CoopPlugin.Log.LogInfo("Guest #" + client.Id + " connected from "
                        + client.EndPoint + " (" + _clientCount + "/" + MaxClients + ")");
                }
                catch (Exception e)
                {
                    CoopPlugin.Log.LogWarning("Accept setup failed: " + e.Message);
                    RemoveClient(client);
                }
            }
        }

        private void RecvLoop(object state)
        {
            Client client = (Client)state;
            NetworkStream s = client.Stream;
            while (_running && client.Alive)
            {
                byte type;
                byte[] payload;
                if (s == null || !NetIo.ReadMessage(s, out type, out payload))
                    break;

                client.LastRecvTick = Now();

                if (type == NetIo.MSG_HELLO)
                {
                    if (payload == null || payload.Length < 1 || payload[0] != NetIo.PROTOCOL_VERSION)
                    {
                        try
                        {
                            byte[] bye = NetIo.Build(NetIo.MSG_BYE,
                                Encoding.UTF8.GetBytes(Loc.T("协议版本不一致，请双方更新到同一版本")));
                            lock (client.SendLock) { s.Write(bye, 0, bye.Length); s.Flush(); }
                        }
                        catch { }
                        CoopPlugin.Log.LogWarning("Guest #" + client.Id + " rejected: protocol mismatch");
                        break;
                    }
                    try { client.Name = Encoding.UTF8.GetString(payload, 1, payload.Length - 1); }
                    catch { }
                    CoopPlugin.Log.LogInfo("Guest #" + client.Id + " name: " + client.Name);
                }
                else if (type == NetIo.MSG_PONG)
                {
                    // keepalive reply; LastRecvTick already refreshed
                }
                else
                {
                    _inbox.Enqueue(new InMsg { Type = type, Payload = payload, SenderId = client.Id });
                }
            }

            RemoveClient(client);
        }

        private void RemoveClient(Client client)
        {
            if (client == null) return;
            client.Alive = false;
            bool removed = false;
            lock (_clientsLock)
            {
                removed = _clients.Remove(client);
                _clientCount = _clients.Count;
                Connected = _clientCount > 0;
            }
            try { client.Tcp.Close(); } catch { }
            if (removed && _running)
                CoopPlugin.Log.LogInfo("Guest #" + client.Id + " disconnected (" + _clientCount + "/" + MaxClients + ")");
        }

        private Client[] Snapshot()
        {
            lock (_clientsLock) return _clients.ToArray();
        }

        public ClientInfo[] GetClients()
        {
            Client[] snapshot = Snapshot();
            var result = new ClientInfo[snapshot.Length];
            for (int i = 0; i < snapshot.Length; i++)
            {
                result[i].Id = snapshot[i].Id;
                result[i].Name = string.IsNullOrEmpty(snapshot[i].Name)
                    ? Loc.F("玩家{0}", snapshot[i].Id) : snapshot[i].Name;
                result[i].EndPoint = snapshot[i].EndPoint;
            }
            return result;
        }

        // ------------------------------------------------------------------
        // send
        // ------------------------------------------------------------------

        private void SendLoop()
        {
            while (_running)
            {
                try
                {
                    OutMsg outMsg;
                    while (_outbox.TryDequeue(out outMsg))
                        Dispatch(outMsg);

                    byte[] session = Interlocked.Exchange(ref _pendingSession, null);
                    if (session != null) Dispatch(new OutMsg { Data = session });

                    byte[] state = Interlocked.Exchange(ref _pendingState, null);
                    if (state != null)
                    {
                        Dispatch(new OutMsg { Data = state });
                        StatesSent++;
                    }

                    // Per-client keepalive. A dead socket is dropped without
                    // affecting the other guests.
                    int now = Now();
                    Client[] snapshot = Snapshot();
                    for (int i = 0; i < snapshot.Length; i++)
                    {
                        Client c = snapshot[i];
                        if (!c.Alive) continue;
                        if (Elapsed(now, c.LastPingTick) >= PingIntervalMs)
                        {
                            c.LastPingTick = now;
                            if (Elapsed(now, c.LastRecvTick) > TimeoutMs)
                            {
                                CoopPlugin.Log.LogWarning("Guest #" + c.Id + " timed out (no keepalive reply)");
                                RemoveClient(c);
                            }
                            else
                            {
                                SendTo(c, NetIo.Build(NetIo.MSG_PING, null));
                            }
                        }
                    }

                    Thread.Sleep(10);
                }
                catch (Exception)
                {
                    Thread.Sleep(100);
                }
            }
        }

        private void Dispatch(OutMsg msg)
        {
            if (msg == null || msg.Data == null) return;
            Client[] snapshot = Snapshot();
            for (int i = 0; i < snapshot.Length; i++)
            {
                Client c = snapshot[i];
                if (!c.Alive) continue;
                if (msg.OnlyId >= 0 && c.Id != msg.OnlyId) continue;
                if (msg.ExcludeId >= 0 && c.Id == msg.ExcludeId) continue;
                SendTo(c, msg.Data);
            }
        }

        private void SendTo(Client c, byte[] msg)
        {
            if (c == null || !c.Alive || c.Stream == null) return;
            try
            {
                lock (c.SendLock)
                {
                    // v1.3.21: write in bounded slices. A ~135 KB session frame over
                    // a slow tunnel would otherwise be one giant blocking write that
                    // trips the socket send-timeout; 16 KB chunks each complete well
                    // inside it and let a slow-but-alive guest finish the transfer.
                    int off = 0;
                    while (off < msg.Length)
                    {
                        int n = Math.Min(SendChunkSize, msg.Length - off);
                        c.Stream.Write(msg, off, n);
                        off += n;
                    }
                    c.Stream.Flush();
                }
            }
            catch
            {
                RemoveClient(c);
            }
        }

        /// <summary>Queue a world snapshot; replaces any unsent snapshot (latest wins). Broadcast.</summary>
        public void SendState(byte[] snapshot)
        {
            if (!Connected) return;
            byte[] old = Interlocked.Exchange(ref _pendingState, NetIo.Build(NetIo.MSG_STATE, snapshot));
            if (old != null) StatesDropped++;
        }

        /// <summary>Publish a session snapshot. Cached even with no guests so a
        /// late joiner immediately receives the current lobby/mission state.</summary>
        public void SendSession(byte[] payload)
        {
            byte[] msg = NetIo.Build(NetIo.MSG_SESSION, payload);
            _lastSession = payload;
            if (!Connected) return;
            Interlocked.Exchange(ref _pendingSession, msg);
        }

        /// <summary>Send a session snapshot to exactly one guest (late join).
        /// Also refreshes the cache so any further joiner gets the same state.</summary>
        public void SendSessionTo(int clientId, byte[] payload)
        {
            _lastSession = payload;
            _outbox.Enqueue(new OutMsg
            { Data = NetIo.Build(NetIo.MSG_SESSION, payload), OnlyId = clientId });
        }

        /// <summary>Consume one freshly-joined guest id (0 = none).</summary>
        public bool TryTakeJoin(out int clientId)
        {
            return _joins.TryDequeue(out clientId);
        }

        /// <summary>Host-local command: broadcast to every guest.</summary>
        public void SendCommand(byte[] payload)
        {
            if (!Connected) return;
            _outbox.Enqueue(new OutMsg { Data = NetIo.Build(NetIo.MSG_CMD, payload) });
        }

        /// <summary>A guest command already replayed on the host: forward to the
        /// other guests, excluding the originator (which already executed it).</summary>
        public void RelayCommand(byte[] payload, int senderId)
        {
            if (!Connected) return;
            _outbox.Enqueue(new OutMsg
            { Data = NetIo.Build(NetIo.MSG_CMD, payload), ExcludeId = senderId });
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
