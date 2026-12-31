using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Coop.Net;
using Steamworks;

namespace Coop.Steam
{
    /// <summary>
    /// v1.4.0: Steam P2P guest transport (SteamNetworkingSockets ConnectP2P).
    ///
    /// Same frame bytes as NetGuest's TCP stream: one NetIo frame per reliable
    /// message on the P2P connection. Main-thread pumped
    /// (CoopPlugin.Update -> Pump), so there is no blocking receive thread.
    ///
    /// Connect(): ConnectP2P(hostSteamID) -> connection state Connected ->
    /// HELLO (retried every second) -> WELCOME -> Connected. After that the
    /// host's state/session/command stream is handled exactly like NetGuest.
    /// </summary>
    internal sealed class SteamGuest
    {
        private const int SendFlags = Constants.k_nSteamNetworkingSend_Reliable | Constants.k_nSteamNetworkingSend_NoNagle;
        private const int HelloRetryMs = 1000;
        private const int ConnectTimeoutMs = 10000;
        private const int HostSilenceTimeoutMs = 12000;

        public volatile bool Connecting;
        public volatile bool Connected;
        public string HostIp = "";
        public string LastError = "";
        public int StatesReceived;
        public byte ClientId;
        public string HostName = "";

        private ulong _hostSteamId;
        private HSteamNetConnection _conn;
        private Callback<SteamNetConnectionStatusChangedCallback_t> _cb;
        private bool _connUp;
        private int _connectStartedTick;
        private int _lastHelloTick;
        private int _lastRecvTick;
        private byte[] _pendingState;
        private byte[] _pendingSession;
        private readonly LockedQueue<NetGuest.InMsg> _inbox = new LockedQueue<NetGuest.InMsg>();
        private readonly IntPtr[] _ptrs = new IntPtr[64];

        public void Connect(ulong hostSteamId)
        {
            if (hostSteamId == 0) { LastError = Loc.T("Steam 邀请信息无效"); return; }
            if (_conn.m_HSteamNetConnection != 0)
            {
                try { SteamNetworkingSockets.CloseConnection(_conn, 0, "reconnect", false); } catch { }
                _conn = default(HSteamNetConnection);
            }
            _hostSteamId = hostSteamId;
            HostIp = "Steam P2P";
            Connecting = true;
            Connected = false;
            LastError = "";
            ClientId = 0;
            HostName = "";
            Interlocked.Exchange(ref _pendingState, null);
            Interlocked.Exchange(ref _pendingSession, null);
            _inbox.Clear();
            _connUp = false;
            _connectStartedTick = Environment.TickCount;
            _lastHelloTick = 0;
            _lastRecvTick = Environment.TickCount;
            try
            {
                if (_cb == null)
                    _cb = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(OnStatusChanged);
                var id = new SteamNetworkingIdentity();
                id.SetSteamID64(hostSteamId);
                _conn = SteamNetworkingSockets.ConnectP2P(ref id, 0, 0, null);
                CoopPlugin.Log.LogInfo("Steam connect: ConnectP2P to SteamID " + hostSteamId
                    + " (conn " + _conn.m_HSteamNetConnection + ")");
            }
            catch (Exception e)
            {
                Connecting = false;
                LastError = Loc.F("Steam 连接失败: {0}", e.Message);
                CoopPlugin.Log.LogWarning("Steam ConnectP2P failed: " + e.Message);
            }
        }

        public void Disconnect()
        {
            try { if (Connected) SendRaw(NetIo.Build(NetIo.MSG_BYE, null)); } catch { }
            Connecting = false;
            Connected = false;
            _connUp = false;
            if (_conn.m_HSteamNetConnection != 0)
            {
                try { SteamNetworkingSockets.CloseConnection(_conn, 0, "bye", false); } catch { }
            }
            _conn = default(HSteamNetConnection);
            Interlocked.Exchange(ref _pendingState, null);
            Interlocked.Exchange(ref _pendingSession, null);
            _inbox.Clear();
        }

        private void OnStatusChanged(SteamNetConnectionStatusChangedCallback_t r)
        {
            try
            {
                if (_conn.m_HSteamNetConnection == 0) return;
                if (r.m_hConn.m_HSteamNetConnection != _conn.m_HSteamNetConnection) return;
                var st = r.m_info.m_eState;
                if (st == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected)
                {
                    if (!_connUp)
                    {
                        _connUp = true;
                        CoopPlugin.Log.LogInfo("Steam P2P connection established (conn "
                            + _conn.m_HSteamNetConnection + "), sending HELLO");
                        SendHello();
                    }
                }
                else if (st == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer
                    || st == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally
                    || st == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Dead)
                {
                    _connUp = false;
                    if (Connected || Connecting)
                    {
                        Connected = false;
                        Connecting = false;
                    if (string.IsNullOrEmpty(LastError)) LastError = Loc.T("Steam 连接已断开");
                        CoopPlugin.Log.LogWarning("Steam P2P connection closed: " + st
                            + " (conn " + _conn.m_HSteamNetConnection + ")");
                    }
                }
            }
            catch { }
        }

        private void SendHello()
        {
            var w = new PayloadWriter();
            w.Byte(NetIo.PROTOCOL_VERSION);
            w.Str(Environment.UserName ?? "guest");
            SendRaw(NetIo.Build(NetIo.MSG_HELLO, w.ToArray()));
            _lastHelloTick = Environment.TickCount;
        }

        private void SendRaw(byte[] msg)
        {
            if (_conn.m_HSteamNetConnection == 0) return;
            IntPtr p = Marshal.AllocHGlobal(msg.Length);
            try
            {
                Marshal.Copy(msg, 0, p, msg.Length);
                long num;
                SteamNetworkingSockets.SendMessageToConnection(_conn, p, (uint)msg.Length, SendFlags, out num);
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        /// <summary>Main-thread pump: receive frames, retry HELLO, detect silence.</summary>
        public void Pump()
        {
            if (!Connecting && !Connected) return;
            try
            {
                if (_connUp)
                {
                    int n = SteamNetworkingSockets.ReceiveMessagesOnConnection(_conn, _ptrs, _ptrs.Length);
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr p = _ptrs[i];
                        try
                        {
                            var m = SteamNetworkingMessage_t.FromIntPtr(p);
                            if (m.m_cbSize >= 5)
                            {
                                byte[] buf = new byte[m.m_cbSize];
                                Marshal.Copy(m.m_pData, buf, 0, m.m_cbSize);
                                OnFrame(buf);
                            }
                        }
                        catch (Exception e)
                        {
                            CoopPlugin.Log.LogWarning("Steam guest: bad message: " + e.Message);
                        }
                        finally
                        {
                            try { SteamNetworkingMessage_t.Release(p); } catch { }
                        }
                    }
                }
                else if (Connecting && _conn.m_HSteamNetConnection != 0)
                {
                    // State poll as a backup in case the status callback is missed.
                    try
                    {
                        SteamNetConnectionInfo_t info;
                        if (SteamNetworkingSockets.GetConnectionInfo(_conn, out info)
                            && info.m_eState == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected
                            && !_connUp)
                        {
                            _connUp = true;
                            CoopPlugin.Log.LogInfo("Steam P2P connection established (poll, conn "
                                + _conn.m_HSteamNetConnection + "), sending HELLO");
                            SendHello();
                        }
                    }
                    catch { }
                }

                int now = Environment.TickCount;
                if (Connecting && !Connected)
                {
                    if (_connUp && unchecked(now - _lastHelloTick) >= HelloRetryMs) SendHello();
                    if (unchecked(now - _connectStartedTick) > ConnectTimeoutMs)
                    {
                        Connecting = false;
                        LastError = Loc.T("Steam 连接超时（房主未响应）");
                        CoopPlugin.Log.LogWarning("Steam connect timed out (no WELCOME from " + _hostSteamId + ")");
                        try { if (_conn.m_HSteamNetConnection != 0) SteamNetworkingSockets.CloseConnection(_conn, 0, "timeout", false); } catch { }
                    }
                }
                else if (Connected)
                {
                    if (unchecked(now - _lastRecvTick) > HostSilenceTimeoutMs)
                    {
                        Connected = false;
                        LastError = Loc.T("与房主的 Steam 连接已断开");
                        CoopPlugin.Log.LogWarning("Steam host silent for " + HostSilenceTimeoutMs + "ms - disconnected");
                        try { SteamNetworkingSockets.CloseConnection(_conn, 0, "silent", false); } catch { }
                    }
                }
            }
            catch (Exception e)
            {
                if (Connecting || Connected) CoopPlugin.Log.LogWarning("Steam guest Pump failed: " + e.Message);
            }
        }

        private void OnFrame(byte[] frame)
        {
            byte type = frame[0];
            int len = frame[1] | (frame[2] << 8) | (frame[3] << 16) | (frame[4] << 24);
            if (len < 0 || len != frame.Length - 5) return;
            byte[] payload = new byte[len];
            if (len > 0) Buffer.BlockCopy(frame, 5, payload, 0, len);
            _lastRecvTick = Environment.TickCount;

            if (type == NetIo.MSG_WELCOME)
            {
                if (payload.Length < 2 || payload[0] != NetIo.PROTOCOL_VERSION)
                {
                    LastError = Loc.T("协议版本不一致，请双方更新到同一版本");
                    Connecting = false;
                    Connected = false;
                    CoopPlugin.Log.LogWarning("Steam host rejected this client: protocol mismatch");
                    return;
                }
                ClientId = payload[1];
                try { HostName = Encoding.UTF8.GetString(payload, 2, payload.Length - 2); } catch { }
                bool was = Connected;
                Connected = true;
                Connecting = false;
                if (!was)
                    CoopPlugin.Log.LogInfo("Connected to host via Steam P2P (SteamID " + _hostSteamId
                        + ", slot #" + ClientId + ", host " + HostName + ")");
            }
            else if (type == NetIo.MSG_STATE)
            {
                Interlocked.Exchange(ref _pendingState, payload);
                StatesReceived++;
            }
            else if (type == NetIo.MSG_SESSION)
            {
                Interlocked.Exchange(ref _pendingSession, payload);
            }
            else if (type == NetIo.MSG_PING)
            {
                try { SendRaw(NetIo.Build(NetIo.MSG_PONG, null)); } catch { }
            }
            else if (type == NetIo.MSG_BYE)
            {
                try { LastError = payload.Length > 0 ? Encoding.UTF8.GetString(payload) : Loc.T("主机拒绝了连接"); }
                catch { LastError = Loc.T("主机拒绝了连接"); }
                CoopPlugin.Log.LogWarning("Steam host said bye: " + LastError);
                Connected = false;
                Connecting = false;
            }
            else if (type == NetIo.MSG_CMD)
            {
                _inbox.Enqueue(new NetGuest.InMsg { Type = type, Payload = payload });
            }
        }

        public void SendCommand(byte[] payload)
        {
            if (!Connected) return;
            SendRaw(NetIo.Build(NetIo.MSG_CMD, payload));
        }

        public bool TryDequeueInbox(out NetGuest.InMsg msg) { return _inbox.TryDequeue(out msg); }
        public byte[] TakeLatestState() { return Interlocked.Exchange(ref _pendingState, null); }
        public byte[] TakeLatestSession() { return Interlocked.Exchange(ref _pendingSession, null); }
    }
}
