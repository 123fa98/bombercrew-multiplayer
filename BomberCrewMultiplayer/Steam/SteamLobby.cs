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
    ///
    /// v1.5.0 (robustness pass modelled on BomberCrewMP's SteamFlight):
    ///  - game build id is published in the lobby (coop_build) and checked by the
    ///    guest next to the plugin version (his version = protocol + app build);
    ///  - the invite dialog is only opened while the Steam overlay is enabled and
    ///    the F8 panel says so otherwise;
    ///  - CreateLobby / JoinLobby calls time out (20 s) and are cancelled instead
    ///    of leaving the UI busy forever;
    ///  - the lobby is polled: a vanished host lobby is re-created, and a guest
    ///    notices when the host is no longer the lobby owner;
    ///  - "+connect_lobby" is read from both the process command line and
    ///    SteamApps.GetLaunchCommandLine.
    /// </summary>
    internal static class SteamLobby
    {
        public const string KeyVer = "coop_ver";
        public const string KeyHost = "coop_host";
        public const string KeyIps = "coop_ips";
        public const string KeyPort = "coop_port";
        public const string KeyBuild = "coop_build";
        private const int CallTimeoutMs = 20000;

        public static bool SteamReady;
        public static ulong MySteamId;
        public static string MyName = "";
        public static int GameBuildId;          // SteamApps.GetAppBuildId() (0 = unknown)
        public static bool OverlayEnabled;       // SteamUtils.IsOverlayEnabled() (sampled ~1 Hz)

        // Host side
        public static ulong HostLobbyId;
        public static bool Creating;
        public static int HostLobbyMembers;
        // Host: our lobby vanished (Steam dropped it) — CoopPlugin logs it and the
        // lobby is re-created for the still-running room.
        public static bool HostLobbyLost;

        // Guest side
        public static ulong JoinedLobbyId;
        public static bool Joining;
        public static string LastError = "";
        public static int JoinedLobbyMembers;
        // Guest: the host is no longer the owner of the joined lobby.
        public static bool HostLeftLobby;

        // Guest: set by OnLobbyEnter; consumed by CoopPlugin.Update
        public static bool LobbyEntered;
        public static ulong EnteredLobbyId;
        public static string EnteredVersion = "";
        public static string EnteredBuild = "";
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
        private static int _nextOverlayPoll;
        private static int _createDeadline;
        private static int _joinDeadline;
        private static int _nextHostLobbyAttempt;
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

            // v1.5.0 (ref. BomberCrewMP: created/entered.Cancel() when busy too long):
            // a CreateLobby / JoinLobby call that never calls back must not leave the
            // panel busy forever — cancel it after 20 s with a readable error.
            if (Creating && unchecked(now - _createDeadline) >= 0)
            {
                Creating = false;
                _openInviteAfterCreate = false;
                _nextHostLobbyAttempt = now + 5000;
                try { _lobbyCreated.Cancel(); } catch { }
                LastError = Loc.T("创建 Steam 房间超时，请重试");
                CoopPlugin.Log.LogWarning("Steam CreateLobby timed out after " + CallTimeoutMs + " ms");
            }
            if (Joining && unchecked(now - _joinDeadline) >= 0)
            {
                Joining = false;
                try { _lobbyEnter.Cancel(); } catch { }
                LastError = Loc.T("加入 Steam 房间超时（房主可能已取消邀请或房间已关闭）");
                CoopPlugin.Log.LogWarning("Steam JoinLobby timed out after " + CallTimeoutMs + " ms");
            }

            if (unchecked(now - _nextOverlayPoll) >= 0)
            {
                _nextOverlayPoll = now + 1000;
                try { OverlayEnabled = SteamUtils.IsOverlayEnabled(); } catch { }
            }

            if (unchecked(now - _nextMemberPoll) >= 0)
            {
                _nextMemberPoll = now + 1000;
                PollLobbies();
            }
        }

        /// <summary>
        /// v1.5.0 (ref. BomberCrewMP SteamFlight.Refresh): once a second check that
        /// the lobby still exists / is still owned by the host.
        ///  - host: member count 0 or owner != me -> HostLobbyId = 0, HostLobbyLost = true
        ///    (CoopPlugin then re-creates the lobby; the TCP/Steam P2P room is unaffected);
        ///  - guest: lobby empty or owner != the host we joined -> HostLeftLobby = true.
        /// </summary>
        private static void PollLobbies()
        {
            try
            {
                if (HostLobbyId != 0)
                {
                    var lobby = new CSteamID(HostLobbyId);
                    int n = SteamMatchmaking.GetNumLobbyMembers(lobby);
                    HostLobbyMembers = n;
                    ulong owner = 0;
                    try { owner = SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID; } catch { }
                    if (n == 0 || owner != MySteamId)
                    {
                        CoopPlugin.Log.LogWarning("Steam lobby lost (members=" + n + " owner=" + owner
                            + ") — a new lobby will be created for this room");
                        HostLobbyId = 0;
                        Creating = false;
                        HostLobbyMembers = 0;
                        _openInviteAfterCreate = false;
                        HostLobbyLost = true;
                        try { SteamFriends.SetRichPresence("connect", ""); } catch { }
                    }
                }
                if (JoinedLobbyId != 0)
                {
                    var lobby = new CSteamID(JoinedLobbyId);
                    int n = SteamMatchmaking.GetNumLobbyMembers(lobby);
                    JoinedLobbyMembers = n;
                    ulong owner = 0;
                    try { owner = SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID; } catch { }
                    ulong expectedHost;
                    ulong.TryParse(EnteredHostSteamId ?? "", out expectedHost);
                    if (n == 0 || (expectedHost != 0 && owner != expectedHost))
                    {
                        CoopPlugin.Log.LogWarning("Steam lobby: host is no longer in the lobby (members=" + n
                            + " owner=" + owner + ")");
                        HostLeftLobby = true;
                    }
                }
            }
            catch (Exception e) { CoopPlugin.Log.LogWarning("Steam lobby poll failed: " + e.Message); }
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
                try { GameBuildId = SteamApps.GetAppBuildId(); } catch { GameBuildId = 0; }
                try { OverlayEnabled = SteamUtils.IsOverlayEnabled(); } catch { OverlayEnabled = false; }
                // v1.5.0: for Loc "auto" (Steam game language, e.g. "schinese" / "english")
                try { Loc.SteamLanguage = SteamApps.GetCurrentGameLanguage() ?? ""; } catch { Loc.SteamLanguage = ""; }
                SteamReady = true;
                CoopPlugin.Log.LogInfo("Steam ready: user " + MyName + " (" + MySteamId + ") build=" + GameBuildId
                    + " overlay=" + (OverlayEnabled ? "on" : "off") + " lang=" + Loc.SteamLanguage);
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
                // v1.5.0 (ref. BomberCrewMP CheckLaunchInvite): Steam can hand the
                // "+connect_lobby <id>" over either the process command line or its
                // own launch command line — check both.
                ulong id;
                bool fromProcess = SteamLaunchArgs.TryParseConnectLobby(Environment.CommandLine, out id);
                if (!fromProcess)
                {
                    string launch = "";
                    try
                    {
                        int n = SteamApps.GetLaunchCommandLine(out launch, 4096);
                        if (n <= 0) launch = "";
                    }
                    catch { launch = ""; }
                    if (!SteamLaunchArgs.TryParseConnectLobby(launch, out id)) return;
                }
                CoopPlugin.Log.LogInfo("Steam invite: +connect_lobby " + id + " on "
                    + (fromProcess ? "command line" : "Steam launch command line"));
                RequestJoinLobby(id);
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
            // v1.5.0: after a failed / timed-out CreateLobby or a lost lobby, wait
            // 5 s before retrying instead of hammering Steam every frame.
            if (unchecked(Environment.TickCount - _nextHostLobbyAttempt) < 0) return;
            CreateLobby(false);
        }

        /// <summary>Host: create the Steam lobby if needed, then open the invite dialog.</summary>
        public static void InviteFriends()
        {
            if (!SteamReady) { LastError = Loc.T("Steam 未就绪（请从 Steam 启动游戏）"); return; }
            LastError = "";
            // v1.5.0 (ref. BomberCrewMP HostOrInvite): without the overlay the invite
            // dialog cannot show, so tell the player instead of silently doing nothing.
            if (!CheckOverlay()) return;
            if (HostLobbyId != 0) { OpenInviteDialog(); return; }
            if (Creating) { _openInviteAfterCreate = true; return; }
            CreateLobby(true);
        }

        /// <summary>Sample SteamUtils.IsOverlayEnabled(); false also sets LastError.</summary>
        private static bool CheckOverlay()
        {
            try { OverlayEnabled = SteamUtils.IsOverlayEnabled(); } catch { OverlayEnabled = false; }
            if (OverlayEnabled) return true;
            LastError = Loc.T("Steam 覆盖层未启用：请先按 Shift+Tab 启用覆盖层再邀请好友");
            CoopPlugin.Log.LogWarning("Steam overlay is disabled — cannot open the invite dialog");
            return false;
        }

        private static void CreateLobby(bool openInvite)
        {
            try
            {
                Creating = true;
                _openInviteAfterCreate = openInvite;
                LastError = "";
                _createDeadline = Environment.TickCount + CallTimeoutMs;
                SteamAPICall_t call = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, 4);
                _lobbyCreated.Set(call);
                CoopPlugin.Log.LogInfo("Steam lobby: creating (friends-only, max 4)...");
            }
            catch (Exception e)
            {
                Creating = false;
                _openInviteAfterCreate = false;
                _nextHostLobbyAttempt = Environment.TickCount + 5000;
                LastError = Loc.F("创建 Steam 房间失败: {0}", e.Message);
                CoopPlugin.Log.LogWarning("CreateLobby failed: " + e.Message);
            }
        }

        public static void OpenInviteDialog()
        {
            try
            {
                if (HostLobbyId == 0) { LastError = Loc.T("Steam 房间尚未创建"); return; }
                LastError = "";
                if (!CheckOverlay()) return;
                SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(HostLobbyId));
                CoopPlugin.Log.LogInfo("Steam invite dialog opened (lobby " + HostLobbyId + ")");
            }
            catch (Exception e)
            {
                LastError = Loc.F("打开 Steam 邀请窗口失败: {0}", e.Message);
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
                    _nextHostLobbyAttempt = Environment.TickCount + 5000;
                    LastError = Loc.F("创建 Steam 房间失败: {0}", r.m_eResult);
                    CoopPlugin.Log.LogWarning("Steam CreateLobby failed: " + r.m_eResult + " ioFailure=" + ioFailure);
                    return;
                }
                LastError = "";
                _nextHostLobbyAttempt = 0;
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
                // v1.5.0 (ref. BomberCrewMP: lobby version includes SteamApps.GetAppBuildId):
                // guests on a different game build are rejected with a clear message.
                if (GameBuildId > 0) SteamMatchmaking.SetLobbyData(lobby, KeyBuild, GameBuildId.ToString());
                SteamMatchmaking.SetLobbyJoinable(lobby, true);
                SteamMatchmaking.SetLobbyMemberLimit(lobby, 4);
                try { SteamFriends.SetRichPresence("connect", "+connect_lobby " + HostLobbyId); } catch { }
                CoopPlugin.Log.LogInfo("Steam lobby created: " + HostLobbyId + " (friends-only, max 4) ips=" + ipList
                    + " port=" + port + " ver=" + CoopPlugin.PluginVersion + " build=" + GameBuildId);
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
            HostLobbyLost = false;
            _openInviteAfterCreate = false;
            _nextHostLobbyAttempt = 0;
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
            if (!SteamReady) { LastError = Loc.T("Steam 未就绪"); return; }
            if (Joining) return;
            try
            {
                Joining = true;
                LastError = "";
                HostLeftLobby = false;
                _joinDeadline = Environment.TickCount + CallTimeoutMs;
                SteamAPICall_t call = SteamMatchmaking.JoinLobby(new CSteamID(lobbyId));
                _lobbyEnter.Set(call);
                CoopPlugin.Log.LogInfo("Steam lobby: joining " + lobbyId + "...");
            }
            catch (Exception e)
            {
                Joining = false;
                LastError = Loc.F("加入 Steam 房间失败: {0}", e.Message);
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
                    LastError = Loc.F("加入 Steam 房间失败 ({0})", r.m_EChatRoomEnterResponse);
                    CoopPlugin.Log.LogWarning("Steam LobbyEnter failed: resp=" + r.m_EChatRoomEnterResponse + " ioFailure=" + ioFailure);
                    return;
                }
                ulong lobbyId = r.m_ulSteamIDLobby;
                JoinedLobbyId = lobbyId;
                HostLeftLobby = false;
                var lobby = new CSteamID(lobbyId);
                EnteredLobbyId = lobbyId;
                EnteredVersion = SteamMatchmaking.GetLobbyData(lobby, KeyVer) ?? "";
                EnteredBuild = SteamMatchmaking.GetLobbyData(lobby, KeyBuild) ?? "";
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
                    + " build=" + EnteredBuild + " host=" + EnteredHostSteamId + " ips=" + EnteredIps + " port=" + EnteredPort);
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
            HostLeftLobby = false;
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
