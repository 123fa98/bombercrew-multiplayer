using System;
using System.Collections.Generic;
using System.Text;
using Steamworks;

namespace Coop.Steam
{
    /// <summary>
    /// v1.4.0: Steam lobby + invite layer (coexists with the TCP/IP join flow).
    ///
    /// Host:   CreateLobby(FriendsOnly, 4) -> lobby data (version / host steamid /
    ///         local IPv4 list / port) -> SteamFriends.ActivateGameOverlayInviteDialog.
    ///         The invited friend accepts in the Steam overlay; Steam then either
    ///         fires GameLobbyJoinRequested (game already running) or launches the
    ///         game with "+connect_lobby &lt;id&gt;".
    /// Guest:  GameLobbyJoinRequested / "+connect_lobby" -> JoinLobby -> LobbyEnter
    ///         -> read lobby data -> CoopPlugin starts the Steam P2P transport
    ///         (SteamGuest), falling back to TCP on the advertised IPs if the
    ///         Steam P2P handshake does not come up.
    ///
    /// All Steam calls are wrapped: Steamworks.NET throws InvalidOperationException
    /// when the Steam API is not initialized (game launched outside Steam), so the
    /// whole layer simply stays disabled in that case.
    /// </summary>
    internal static class SteamLobby
    {
        public const string KeyVer = "coop_ver";
        public const string KeyHost = "coop_host";
        public const string KeyIps = "coop_ips";
        public const string KeyPort = "coop_port";

        public static bool SteamReady;
        public static ulong MySteamId;
        public static string MyName = "";

        // Host side
        public static ulong HostLobbyId;
        public static bool Creating;
        public static int HostLobbyMembers;

        // Guest side
        public static ulong JoinedLobbyId;
        public static bool Joining;
        public static string LastError = "";
        public static int JoinedLobbyMembers;

        // Guest: set by OnLobbyEnter; consumed by CoopPlugin.Update
        public static bool LobbyEntered;
        public static ulong EnteredLobbyId;
        public static string EnteredVersion = "";
        public static string EnteredHostSteamId = "";
        public static string EnteredIps = "";
        public static int EnteredPort;

        // Guest: set by GameLobbyJoinRequested / "+connect_lobby"; consumed by CoopPlugin.Update
        public static bool JoinRequestPending;
        public static ulong JoinRequestLobbyId;

        private static bool _callbacksReady;
        private static CallResult<LobbyCreated_t> _lobbyCreated;
        private static CallResult<LobbyEnter_t> _lobbyEnter;
        private static Callback<GameLobbyJoinRequested_t> _joinRequested;
        private static Callback<LobbyDataUpdate_t> _lobbyDataUpdate;
        private static Callback<LobbyChatUpdate_t> _lobbyChatUpdate;
        private static int _nextReadyCheck;
        private static int _nextMemberPoll;
        private static bool _cmdLineChecked;
        private static bool _openInviteAfterCreate;

        /// <summary>Called every frame from CoopPlugin.Update (cheap when nothing changed).</summary>
        public static void Tick()
        {
            int now = Environment.TickCount;
            if (!SteamReady)
            {
                if (unchecked(now - _nextReadyCheck) < 0) return;
                _nextReadyCheck = now + 1000;
                if (!TryDetectSteam()) return;
            }
            EnsureCallbacks();
            if (!_cmdLineChecked)
            {
                _cmdLineChecked = true;
                TryCommandLineJoin();
            }
            if (unchecked(now - _nextMemberPoll) >= 0)
            {
                _nextMemberPoll = now + 1000;
                try
                {
                    if (HostLobbyId != 0) HostLobbyMembers = SteamMatchmaking.GetNumLobbyMembers(new CSteamID(HostLobbyId));
                    if (JoinedLobbyId != 0) JoinedLobbyMembers = SteamMatchmaking.GetNumLobbyMembers(new CSteamID(JoinedLobbyId));
                }
                catch { }
            }
        }

        private static bool TryDetectSteam()
        {
            try
            {
                if (!SteamAPI.IsSteamRunning()) return false;
                CSteamID id = SteamUser.GetSteamID();
                if (id.m_SteamID == 0) return false;
                MySteamId = id.m_SteamID;
                try { MyName = SteamFriends.GetPersonaName(); } catch { }
                SteamReady = true;
                CoopPlugin.Log.LogInfo("Steam ready: user " + MyName + " (" + MySteamId + ")");
                return true;
            }
            catch { return false; }
        }

        private static void EnsureCallbacks()
        {
            if (_callbacksReady) return;
            _callbacksReady = true;
            try
            {
                _lobbyCreated = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
                _lobbyEnter = CallResult<LobbyEnter_t>.Create(OnLobbyEnter);
                _joinRequested = Callback<GameLobbyJoinRequested_t>.Create(OnGameLobbyJoinRequested);
                _lobbyDataUpdate = Callback<LobbyDataUpdate_t>.Create(OnLobbyDataUpdate);
                _lobbyChatUpdate = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
                CoopPlugin.Log.LogInfo("Steam lobby callbacks registered.");
            }
            catch (Exception e)
            {
                _callbacksReady = false;
                CoopPlugin.Log.LogWarning("Steam callbacks failed: " + e.Message);
            }
        }

        private static void TryCommandLineJoin()
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (string.Equals(args[i], "+connect_lobby", StringComparison.OrdinalIgnoreCase))
                    {
                        ulong id;
                        if (ulong.TryParse(args[i + 1], out id) && id != 0)
                        {
                            CoopPlugin.Log.LogInfo("Steam invite: +connect_lobby " + id + " on command line");
                            RequestJoinLobby(id);
                        }
                        break;
                    }
                }
            }
            catch { }
        }

        // ------------------------------------------------------------------
        // host
        // ------------------------------------------------------------------

        /// <summary>Host: make sure the friends-only lobby exists (no dialog).</summary>
        public static void EnsureHostLobby()
        {
            if (!SteamReady) return;
            if (HostLobbyId != 0 || Creating) return;
            CreateLobby(false);
        }

        /// <summary>Host: create the Steam lobby if needed, then open the invite dialog.</summary>
        public static void InviteFriends()
        {
            if (!SteamReady) { LastError = "Steam 未就绪（请从 Steam 启动游戏）"; return; }
            if (HostLobbyId != 0) { OpenInviteDialog(); return; }
            if (Creating) { _openInviteAfterCreate = true; return; }
            CreateLobby(true);
        }

        private static void CreateLobby(bool openInvite)
        {
            try
            {
                Creating = true;
                _openInviteAfterCreate = openInvite;
                LastError = "";
                SteamAPICall_t call = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, 4);
                _lobbyCreated.Set(call);
                CoopPlugin.Log.LogInfo("Steam lobby: creating (friends-only, max 4)...");
            }
            catch (Exception e)
            {
                Creating = false;
                _openInviteAfterCreate = false;
                LastError = "创建 Steam 房间失败: " + e.Message;
                CoopPlugin.Log.LogWarning("CreateLobby failed: " + e.Message);
            }
        }

        public static void OpenInviteDialog()
        {
            try
            {
                if (HostLobbyId == 0) { LastError = "Steam 房间尚未创建"; return; }
                SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(HostLobbyId));
                CoopPlugin.Log.LogInfo("Steam invite dialog opened (lobby " + HostLobbyId + ")");
            }
            catch (Exception e)
            {
                LastError = "打开 Steam 邀请窗口失败: " + e.Message;
                CoopPlugin.Log.LogWarning("OpenInviteDialog failed: " + e.Message);
            }
        }

        private static void OnLobbyCreated(LobbyCreated_t r, bool ioFailure)
        {
            Creating = false;
            try
            {
                if (ioFailure || r.m_eResult != EResult.k_EResultOK)
                {
                    LastError = "创建 Steam 房间失败: " + r.m_eResult;
                    CoopPlugin.Log.LogWarning("Steam CreateLobby failed: " + r.m_eResult + " ioFailure=" + ioFailure);
                    return;
                }
                HostLobbyId = r.m_ulSteamIDLobby;
                var lobby = new CSteamID(HostLobbyId);
                var plugin = CoopPlugin.Local;
                string ipList = "";
                int port = Net.NetHost.DefaultPort;
                if (plugin != null)
                {
                    port = plugin.Port;
                    try { ipList = string.Join(",", Net.NetHost.GetLocalIPv4().ToArray()); } catch { }
                }
                SteamMatchmaking.SetLobbyData(lobby, KeyVer, CoopPlugin.PluginVersion);
                SteamMatchmaking.SetLobbyData(lobby, KeyHost, MySteamId.ToString());
                SteamMatchmaking.SetLobbyData(lobby, KeyIps, ipList);
                SteamMatchmaking.SetLobbyData(lobby, KeyPort, port.ToString());
                SteamMatchmaking.SetLobbyJoinable(lobby, true);
                SteamMatchmaking.SetLobbyMemberLimit(lobby, 4);
                try { SteamFriends.SetRichPresence("connect", "+connect_lobby " + HostLobbyId); } catch { }
                CoopPlugin.Log.LogInfo("Steam lobby created: " + HostLobbyId + " (friends-only, max 4) ips=" + ipList + " port=" + port);
                if (_openInviteAfterCreate)
                {
                    _openInviteAfterCreate = false;
                    OpenInviteDialog();
                }
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("OnLobbyCreated failed: " + e.Message); }
        }

        public static void LeaveHostLobby()
        {
            try
            {
                if (HostLobbyId != 0)
                {
                    SteamMatchmaking.LeaveLobby(new CSteamID(HostLobbyId));
                    try { SteamFriends.SetRichPresence("connect", ""); } catch { }
                    CoopPlugin.Log.LogInfo("Steam lobby left (host): " + HostLobbyId);
                }
            }
            catch { }
            HostLobbyId = 0;
            Creating = false;
            HostLobbyMembers = 0;
            _openInviteAfterCreate = false;
        }

        // ------------------------------------------------------------------
        // guest
        // ------------------------------------------------------------------

        private static void OnGameLobbyJoinRequested(GameLobbyJoinRequested_t r)
        {
            try
            {
                CoopPlugin.Log.LogInfo("Steam invite accepted: GameLobbyJoinRequested lobby=" + r.m_steamIDLobby.m_SteamID);
                RequestJoinLobby(r.m_steamIDLobby.m_SteamID);
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("GameLobbyJoinRequested failed: " + e.Message); }
        }

        public static void RequestJoinLobby(ulong lobbyId)
        {
            if (lobbyId == 0) return;
            JoinRequestLobbyId = lobbyId;
            JoinRequestPending = true;
        }

        public static void JoinLobby(ulong lobbyId)
        {
            if (!SteamReady) { LastError = "Steam 未就绪"; return; }
            if (Joining) return;
            try
            {
                Joining = true;
                LastError = "";
                SteamAPICall_t call = SteamMatchmaking.JoinLobby(new CSteamID(lobbyId));
                _lobbyEnter.Set(call);
                CoopPlugin.Log.LogInfo("Steam lobby: joining " + lobbyId + "...");
            }
            catch (Exception e)
            {
                Joining = false;
                LastError = "加入 Steam 房间失败: " + e.Message;
                CoopPlugin.Log.LogWarning("JoinLobby failed: " + e.Message);
            }
        }

        private static void OnLobbyEnter(LobbyEnter_t r, bool ioFailure)
        {
            Joining = false;
            try
            {
                if (ioFailure || r.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
                {
                    LastError = "加入 Steam 房间失败 (" + r.m_EChatRoomEnterResponse + ")";
                    CoopPlugin.Log.LogWarning("Steam LobbyEnter failed: resp=" + r.m_EChatRoomEnterResponse + " ioFailure=" + ioFailure);
                    return;
                }
                ulong lobbyId = r.m_ulSteamIDLobby;
                JoinedLobbyId = lobbyId;
                var lobby = new CSteamID(lobbyId);
                EnteredLobbyId = lobbyId;
                EnteredVersion = SteamMatchmaking.GetLobbyData(lobby, KeyVer) ?? "";
                EnteredHostSteamId = SteamMatchmaking.GetLobbyData(lobby, KeyHost) ?? "";
                EnteredIps = SteamMatchmaking.GetLobbyData(lobby, KeyIps) ?? "";
                int port;
                int.TryParse(SteamMatchmaking.GetLobbyData(lobby, KeyPort) ?? "", out port);
                EnteredPort = port;
                if (string.IsNullOrEmpty(EnteredHostSteamId))
                {
                    try { EnteredHostSteamId = SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID.ToString(); } catch { }
                }
                LobbyEntered = true;
                CoopPlugin.Log.LogInfo("Steam lobby entered: " + lobbyId + " ver=" + EnteredVersion
                    + " host=" + EnteredHostSteamId + " ips=" + EnteredIps + " port=" + EnteredPort);
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("OnLobbyEnter failed: " + e.Message); }
        }

        public static void LeaveJoinedLobby()
        {
            try
            {
                if (JoinedLobbyId != 0)
                {
                    SteamMatchmaking.LeaveLobby(new CSteamID(JoinedLobbyId));
                    CoopPlugin.Log.LogInfo("Steam lobby left (guest): " + JoinedLobbyId);
                }
            }
            catch { }
            JoinedLobbyId = 0;
            Joining = false;
            LobbyEntered = false;
            JoinedLobbyMembers = 0;
        }

        private static void OnLobbyDataUpdate(LobbyDataUpdate_t r)
        {
            try
            {
                if (r.m_bSuccess == 0) return;
                if (r.m_ulSteamIDLobby == HostLobbyId || r.m_ulSteamIDLobby == JoinedLobbyId)
                    CoopPlugin.Log.LogInfo("Steam lobby data updated: lobby=" + r.m_ulSteamIDLobby);
            }
            catch { }
        }

        private static void OnLobbyChatUpdate(LobbyChatUpdate_t r)
        {
            try
            {
                if (r.m_ulSteamIDLobby == HostLobbyId || r.m_ulSteamIDLobby == JoinedLobbyId)
                    CoopPlugin.Log.LogInfo("Steam lobby member changed: lobby=" + r.m_ulSteamIDLobby
                        + " user=" + r.m_ulSteamIDUserChanged + " state=" + r.m_rgfChatMemberStateChange);
            }
            catch { }
        }
    }
}
