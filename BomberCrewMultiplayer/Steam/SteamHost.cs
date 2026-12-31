using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Coop.Net;
using Steamworks;

namespace Coop.Steam
{
    /// <summary>
    /// v1.4.0: Steam P2P host transport (SteamNetworkingSockets, P2P listen socket).
    ///
    /// Mirrors the small NetHost surface used by CoopPlugin so both can be driven
    /// through CoopHost (TCP LAN guests and Steam-invited guests in the same room).
    ///
    /// Wire: one NetIo frame ([type][len][payload]) per reliable message, sent on
    /// the peer's connection. Handshake / keepalive / session / state / command
    /// frames are exactly the same bytes as the TCP transport.
    ///
    /// Steam client ids start at IdBase (1000) so they never collide with
    /// NetHost's TCP ids (1..N).
    /// </summary>
    internal sealed class SteamHost
    {
        public const int IdBase = 1000;
        private const int MaxPeers = 3;
        private const int PingIntervalMs = 2000;
        private const int TimeoutMs = 8000;
        private const int SendFlags = Constants.k_nSteamNetworkingSend_Reliable | Constants.k_nSteamNetworkingSend_NoNagle;

        private sealed class Peer
        {
            public int Id;
            public ulong SteamId;
            public string Name = "";
            public string EndPoint = "";
            public HSteamNetConnection Conn;
            public int LastRecvTick;
            public int LastPingTick;
            public bool Alive = true;
            public bool Joined;
        }

        private sealed class RejectEntry
        {
            public HSteamNetConnection Conn;
            public int CloseAt;
        }

        private readonly List<Peer> _peers = new List<Peer>();
        private readonly List<HSteamNetConnection> _conns = new List<HSteamNetConnection>();
        private readonly List<RejectEntry> _reject = new List<RejectEntry>();
        private readonly LockedQueue<NetHost.InMsg> _inbox = new LockedQueue<NetHost.InMsg>();
        private readonly LockedQueue<int> _joins = new LockedQueue<int>();
        private readonly IntPtr[] _ptrs = new IntPtr[64];
        private HSteamListenSocket _listen;
        private Callback<SteamNetConnectionStatusChangedCallback_t> _cb;
        private int _nextId = IdBase;
        private int _clientCount;
        private bool _running;
        private int _badFrames;
        private int _sendFailures;

        public bool Running { get { return _running; } }
        public bool Listening { get { return _running; } }
        public bool Connected { get { return _clientCount > 0; } }
        public int ClientCount { get { return _clientCount; } }
        public int StatesSent;
        public int StatesDropped { get { return 0; } }

        public void Start()
        {
            if (_running) return;
            _running = true;
            _nextId = IdBase;
            _peers.Clear();
            _conns.Clear();
            _reject.Clear();
            _inbox.Clear();
            _joins.Clear();
            _clientCount = 0;
            _badFrames = 0;
            _sendFailures = 0;
            try { SteamNetworkingUtils.InitRelayNetworkAccess(); } catch { }
            try
            {
                if (_cb == null)
                    _cb = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(OnStatusChanged);
                _listen = SteamNetworkingSockets.CreateListenSocketP2P(0, 0, null);
                if (_listen.m_HSteamListenSocket == 0)
                {
                    _running = false;
                    CoopPlugin.Log.LogWarning("Steam host: CreateListenSocketP2P failed");
                    return;
                }
                CoopPlugin.Log.LogInfo("Steam host started (SteamNetworkingSockets P2P, listen socket "
                    + _listen.m_HSteamListenSocket + ", max " + (MaxPeers + 1) + " players).");
            }
            catch (Exception e)
            {
                _running = false;
                CoopPlugin.Log.LogWarning("Steam host start failed: " + e.Message);
            }
        }

        public void Stop()
        {
            if (!_running && _peers.Count == 0 && _conns.Count == 0) return;
            _running = false;
            for (int i = 0; i < _peers.Count; i++)
            {
                try { SteamNetworkingSockets.CloseConnection(_peers[i].Conn, 0, "host stopped", false); } catch { }
            }
            for (int i = 0; i < _conns.Count; i++)
            {
                try { SteamNetworkingSockets.CloseConnection(_conns[i], 0, "host stopped", false); } catch { }
            }
            for (int i = 0; i < _reject.Count; i++)
            {
                try { SteamNetworkingSockets.CloseConnection(_reject[i].Conn, 0, "host stopped", false); } catch { }
            }
            try
            {
                if (_listen.m_HSteamListenSocket != 0)
                    SteamNetworkingSockets.CloseListenSocket(_listen);
            }
            catch { }
            _listen = default(HSteamListenSocket);
            _peers.Clear();
            _conns.Clear();
            _reject.Clear();
            _clientCount = 0;
            _inbox.Clear();
            _joins.Clear();
        }

        /// <summary>SteamNetworkingSockets connection state changes for our listen socket.</summary>
        private void OnStatusChanged(SteamNetConnectionStatusChangedCallback_t r)
        {
            try
            {
                if (!_running) return;
                // Only connections accepted by OUR listen socket (outgoing/loopback
                // connections report listen socket 0 and must be ignored here).
                if (r.m_info.m_hListenSocket.m_HSteamListenSocket != _listen.m_HSteamListenSocket) return;

                var st = r.m_info.m_eState;
                if (st == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting)
                {
                    EResult acc = SteamNetworkingSockets.AcceptConnection(r.m_hConn);
                    if (acc != EResult.k_EResultOK)
                    {
                        CoopPlugin.Log.LogWarning("Steam host: AcceptConnection returned " + acc);
                        return;
                    }
                    if (_conns.Count >= MaxPeers)
                    {
                        // Room full: accept, say BYE, then close after a short grace
                        // period so the message is actually delivered.
                        CoopPlugin.Log.LogWarning("Steam guest rejected: room full (" + MaxPeers + " guests)");
                        SendFrameByConn(r.m_hConn, NetIo.Build(NetIo.MSG_BYE,
                            Encoding.UTF8.GetBytes(Loc.F("房间已满（最多 {0} 人）", MaxPeers + 1))));
                        _reject.Add(new RejectEntry { Conn = r.m_hConn, CloseAt = Environment.TickCount + 1500 });
                        return;
                    }
                    _conns.Add(r.m_hConn);
                }
                else if (st == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected)
                {
                    CoopPlugin.Log.LogInfo("Steam peer connection established: conn=" + r.m_hConn.m_HSteamNetConnection
                        + " steamid=" + r.m_info.m_identityRemote.GetSteamID64());
                }
                else if (st == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer
                    || st == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally
                    || st == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Dead)
                {
                    RemoveConn(r.m_hConn);
                }
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("Steam status callback failed: " + e.Message); }
        }

        /// <summary>Main-thread pump: receive messages, handle keepalive/timeouts.</summary>
        public void Pump()
        {
            if (!_running) return;
            try
            {
                for (int c = _conns.Count - 1; c >= 0; c--)
                {
                    HSteamNetConnection conn = _conns[c];
                    int n = SteamNetworkingSockets.ReceiveMessagesOnConnection(conn, _ptrs, _ptrs.Length);
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr p = _ptrs[i];
                        try
                        {
                            var m = SteamNetworkingMessage_t.FromIntPtr(p);
                            int size = m.m_cbSize;
                            if (size >= 5 && size <= 600 * 1024)
                            {
                                byte[] buf = new byte[size];
                                Marshal.Copy(m.m_pData, buf, 0, size);
                                OnFrame(conn, buf);
                            }
                            else _badFrames++;
                        }
                        catch (Exception e)
                        {
                            _badFrames++;
                            if (_badFrames <= 3) CoopPlugin.Log.LogWarning("Steam host: bad message: " + e.Message);
                        }
                        finally
                        {
                            try { SteamNetworkingMessage_t.Release(p); } catch { }
                        }
                    }
                }

                int now = Environment.TickCount;
                for (int i = _reject.Count - 1; i >= 0; i--)
                {
                    if (unchecked(now - _reject[i].CloseAt) >= 0)
                    {
                        try { SteamNetworkingSockets.CloseConnection(_reject[i].Conn, 0, "room full", false); } catch { }
                        _reject.RemoveAt(i);
                    }
                }

                KeepAlive();
            }
            catch (Exception e)
            {
                if (_badFrames++ < 3) CoopPlugin.Log.LogWarning("Steam host Pump failed: " + e.Message);
            }
        }

        private void OnFrame(HSteamNetConnection conn, byte[] frame)
        {
            byte type = frame[0];
            int len = frame[1] | (frame[2] << 8) | (frame[3] << 16) | (frame[4] << 24);
            if (len < 0 || len != frame.Length - 5) { _badFrames++; return; }
            byte[] payload = new byte[len];
            if (len > 0) Buffer.BlockCopy(frame, 5, payload, 0, len);

            Peer peer = FindPeerByConn(conn);
            if (peer == null)
            {
                if (type != NetIo.MSG_HELLO) return;      // ignore strangers until HELLO
                ulong sid = 0;
                try
                {
                    SteamNetConnectionInfo_t info;
                    if (SteamNetworkingSockets.GetConnectionInfo(conn, out info))
                        sid = info.m_identityRemote.GetSteamID64();
                }
                catch { }
                int now = Environment.TickCount;
                peer = new Peer
                {
                    Id = _nextId++,
                    SteamId = sid,
                    Conn = conn,
                    EndPoint = "steam:" + sid,
                    LastRecvTick = now,
                    LastPingTick = now
                };
                _peers.Add(peer);
                _clientCount = _peers.Count;
                CoopPlugin.Log.LogInfo("Steam guest #" + peer.Id + " connected from SteamID " + sid
                    + " (" + _clientCount + "/" + MaxPeers + ")");
            }
            peer.LastRecvTick = Environment.TickCount;

            if (type == NetIo.MSG_HELLO)
            {
                if (payload.Length >= 1 && payload[0] != NetIo.PROTOCOL_VERSION)
                {
                    SendFrame(peer, NetIo.Build(NetIo.MSG_BYE,
                            Encoding.UTF8.GetBytes(Loc.T("协议版本不一致，请双方更新到同一版本"))));
                    RemovePeer(peer);
                    return;
                }
                try { peer.Name = payload.Length > 1 ? Encoding.UTF8.GetString(payload, 1, payload.Length - 1) : ""; } catch { }
                // WELCOME is re-sent on every HELLO so a retried handshake heals.
                var w = new PayloadWriter();
                w.Byte(NetIo.PROTOCOL_VERSION);
                w.Byte((byte)(peer.Id - IdBase + 1));
                w.Str(Environment.UserName ?? "host");
                SendFrame(peer, NetIo.Build(NetIo.MSG_WELCOME, w.ToArray()));
                if (!peer.Joined)
                {
                    peer.Joined = true;
                    _joins.Enqueue(peer.Id);
                }
                return;
            }
            if (type == NetIo.MSG_PONG) return;
            if (type == NetIo.MSG_BYE) { RemovePeer(peer); return; }
            _inbox.Enqueue(new NetHost.InMsg { Type = type, Payload = payload, SenderId = peer.Id });
        }

        private void KeepAlive()
        {
            int now = Environment.TickCount;
            for (int i = _peers.Count - 1; i >= 0; i--)
            {
                Peer p = _peers[i];
                if (!p.Alive) { _peers.RemoveAt(i); continue; }
                if (unchecked(now - p.LastRecvTick) > TimeoutMs)
                {
                    CoopPlugin.Log.LogWarning("Steam guest #" + p.Id + " timed out (no reply)");
                    RemovePeer(p);
                    continue;
                }
                if (unchecked(now - p.LastPingTick) >= PingIntervalMs)
                {
                    p.LastPingTick = now;
                    SendFrame(p, NetIo.Build(NetIo.MSG_PING, null));
                }
            }
            _clientCount = _peers.Count;
        }

        private Peer FindPeerByConn(HSteamNetConnection conn)
        {
            for (int i = 0; i < _peers.Count; i++)
                if (_peers[i].Conn.m_HSteamNetConnection == conn.m_HSteamNetConnection) return _peers[i];
            return null;
        }

        private void RemovePeer(Peer p)
        {
            if (p == null || !p.Alive) return;
            p.Alive = false;
            bool removed = _peers.Remove(p);
            _conns.RemoveAll(delegate(HSteamNetConnection c)
            { return c.m_HSteamNetConnection == p.Conn.m_HSteamNetConnection; });
            _clientCount = _peers.Count;
            if (removed && _running)
                CoopPlugin.Log.LogInfo("Steam guest #" + p.Id + " disconnected (" + _clientCount + "/" + MaxPeers + ")");
            try { SteamNetworkingSockets.CloseConnection(p.Conn, 0, "bye", false); } catch { }
        }

        private void RemoveConn(HSteamNetConnection conn)
        {
            for (int i = 0; i < _peers.Count; i++)
            {
                if (_peers[i].Conn.m_HSteamNetConnection == conn.m_HSteamNetConnection)
                {
                    Peer p = _peers[i];
                    p.Alive = false;
                    _peers.RemoveAt(i);
                    _clientCount = _peers.Count;
                    if (_running)
                        CoopPlugin.Log.LogInfo("Steam guest #" + p.Id + " disconnected (" + _clientCount + "/" + MaxPeers + ")");
                    break;
                }
            }
            for (int i = _conns.Count - 1; i >= 0; i--)
                if (_conns[i].m_HSteamNetConnection == conn.m_HSteamNetConnection) _conns.RemoveAt(i);
        }

        private void SendFrame(Peer peer, byte[] msg)
        {
            if (peer == null || !peer.Alive) return;
            SendFrameByConn(peer.Conn, msg);
        }

        private void SendFrameByConn(HSteamNetConnection conn, byte[] msg)
        {
            IntPtr p = Marshal.AllocHGlobal(msg.Length);
            try
            {
                Marshal.Copy(msg, 0, p, msg.Length);
                long num;
                EResult r = SteamNetworkingSockets.SendMessageToConnection(conn, p, (uint)msg.Length, SendFlags, out num);
                if (r != EResult.k_EResultOK)
                {
                    _sendFailures++;
                    if (_sendFailures <= 5) CoopPlugin.Log.LogWarning("Steam send returned " + r);
                }
            }
            catch (Exception e)
            {
                _sendFailures++;
                if (_sendFailures <= 3) CoopPlugin.Log.LogWarning("Steam host send failed: " + e.Message);
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        public NetHost.ClientInfo[] GetClients()
        {
            var result = new NetHost.ClientInfo[_peers.Count];
            for (int i = 0; i < _peers.Count; i++)
            {
                result[i].Id = _peers[i].Id;
                result[i].Name = string.IsNullOrEmpty(_peers[i].Name)
                    ? Loc.F("Steam玩家{0}", _peers[i].Id - IdBase + 1) : _peers[i].Name;
                result[i].EndPoint = _peers[i].EndPoint;
            }
            return result;
        }

        public bool TryDequeueInbox(out NetHost.InMsg msg) { return _inbox.TryDequeue(out msg); }
        public bool TryTakeJoin(out int clientId) { return _joins.TryDequeue(out clientId); }

        public void SendState(byte[] snapshot)
        {
            if (!_running || _peers.Count == 0) return;
            byte[] msg = NetIo.Build(NetIo.MSG_STATE, snapshot);
            for (int i = 0; i < _peers.Count; i++) SendFrame(_peers[i], msg);
            StatesSent++;
        }

        public void SendSession(byte[] payload)
        {
            if (!_running || _peers.Count == 0) return;
            byte[] msg = NetIo.Build(NetIo.MSG_SESSION, payload);
            for (int i = 0; i < _peers.Count; i++) SendFrame(_peers[i], msg);
        }

        public void SendSessionTo(int clientId, byte[] payload)
        {
            Peer p = null;
            for (int i = 0; i < _peers.Count; i++)
                if (_peers[i].Id == clientId) { p = _peers[i]; break; }
            if (p != null) SendFrame(p, NetIo.Build(NetIo.MSG_SESSION, payload));
        }

        public void SendCommand(byte[] payload)
        {
            if (!_running || _peers.Count == 0) return;
            byte[] msg = NetIo.Build(NetIo.MSG_CMD, payload);
            for (int i = 0; i < _peers.Count; i++) SendFrame(_peers[i], msg);
        }

        public void RelayCommand(byte[] payload, int senderId)
        {
            if (!_running || _peers.Count == 0) return;
            byte[] msg = NetIo.Build(NetIo.MSG_CMD, payload);
            for (int i = 0; i < _peers.Count; i++)
                if (_peers[i].Id != senderId) SendFrame(_peers[i], msg);
        }
    }
}
