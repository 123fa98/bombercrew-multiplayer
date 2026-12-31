// Steam P2P transport loopback test (real SteamNetworkingSockets P2P, same Steam account).
//
// Uses the REAL plugin sources SteamHost/SteamGuest + NetIo and the game's own
// Steamworks.NET (Assembly-CSharp-firstpass.dll) + steam_api64.dll.
// Because both ends run on this one Steam account, the "remote" peer is our own
// SteamID: SteamNetworkingSockets loops the connection back (ConnectP2P to self
// lands on our own listen socket), so the host gets a real accepted connection
// and the guest gets a real outgoing connection. This validates framing,
// HELLO/WELCOME, session/state/command flow, large messages, keepalive, timeout
// and reconnect against the real Steam API. +connect_lobby parsing is pure logic
// and is covered at the end as well.
//
// Requires the Steam client to be running and the Bomber Crew app (537800) owned.
// Run:  dotnet run --project test/SteamNetTest/SteamNetTest.csproj -c Release
using System;
using System.Diagnostics;
using System.Linq;
using Coop;
using Coop.Net;
using Coop.Steam;
using Steamworks;

internal static class Program
{
    private static int _pass, _fail;
    private static SteamHost _host;
    private static SteamGuest _guest;
    private static bool _pumpGuest = true;

    private static void Check(bool ok, string name)
    {
        if (ok) { _pass++; Console.WriteLine("  PASS  " + name); }
        else { _fail++; Console.WriteLine("  FAIL  " + name); }
    }

    private static void Pump()
    {
        _host.Pump();
        if (_pumpGuest) _guest.Pump();
        SteamAPI.RunCallbacks();
    }

    private static bool WaitFor(Func<bool> cond, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Pump();
            if (cond()) return true;
            System.Threading.Thread.Sleep(10);
        }
        return cond();
    }

    private static void PumpFor(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { Pump(); System.Threading.Thread.Sleep(10); }
    }

    private static byte[] Pattern(int len, byte seed)
    {
        var b = new byte[len];
        for (int i = 0; i < len; i++) b[i] = (byte)(seed + i * 31);
        return b;
    }

    private static bool Same(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static int Main()
    {
        Console.WriteLine("SteamNetTest: Steam P2P loopback (SteamNetworkingSockets)");
        CoopPlugin.Quiet = true;
        try
        {
            if (!SteamAPI.IsSteamRunning()) { Console.WriteLine("SKIP: Steam client is not running"); return 0; }
            if (!SteamAPI.Init()) { Console.WriteLine("SKIP: SteamAPI.Init failed"); return 0; }
            ulong myId = SteamUser.GetSteamID().m_SteamID;
            Console.WriteLine("Steam user: " + SteamFriends.GetPersonaName() + " (" + myId + ")");

            _host = new SteamHost();
            _host.Start();
            _guest = new SteamGuest();

            // ---- 1. handshake ----
            Console.WriteLine("[1] HELLO / WELCOME handshake");
            _guest.Connect(myId);
            Check(WaitFor(() => _guest.Connected, 10000), "guest connected (WELCOME received)");
            Check(_host.ClientCount == 1, "host sees 1 guest");
            Check(_guest.ClientId == 1, "guest got slot id 1 (ClientId=" + _guest.ClientId + ")");
            var clients = _host.GetClients();
            Check(clients.Length == 1 && clients[0].Id == SteamHost.IdBase, "host client id = " + SteamHost.IdBase + " (got " + (clients.Length > 0 ? clients[0].Id : -1) + ")");
            Check(clients.Length == 1 && clients[0].EndPoint.StartsWith("steam:"), "client endpoint is steam:<id>");
            int joined;
            Check(_host.TryTakeJoin(out joined) && joined == SteamHost.IdBase, "TryTakeJoin reports the Steam guest");

            // ---- 2. targeted session snapshot ----
            Console.WriteLine("[2] SESSION snapshot (targeted)");
            byte[] session = Pattern(777, 5);
            _host.SendSessionTo(SteamHost.IdBase, session);
            byte[] gotSession = null;
            Check(WaitFor(() => { gotSession = _guest.TakeLatestSession(); return gotSession != null; }, 5000), "guest received SESSION");
            Check(Same(session, gotSession), "SESSION payload identical");

            // ---- 3. state stream ----
            Console.WriteLine("[3] STATE stream");
            byte[] lastState = null;
            for (int i = 0; i < 5; i++)
            {
                lastState = Pattern(300 + i, (byte)i);
                _host.SendState(lastState);
            }
            Check(WaitFor(() => _guest.StatesReceived >= 5, 5000), "guest received 5 STATE packets (got " + _guest.StatesReceived + ")");
            byte[] gotState = _guest.TakeLatestState();
            Check(Same(lastState, gotState), "latest STATE payload identical");

            // ---- 4. guest -> host command ----
            Console.WriteLine("[4] CMD guest -> host");
            byte[] cmd1 = { 3, 48, 1, 2, 3 };
            _guest.SendCommand(cmd1);
            NetHost.InMsg msg = null;
            Check(WaitFor(() => _host.TryDequeueInbox(out msg), 5000), "host inbox got guest CMD");
            Check(msg != null && msg.Type == NetIo.MSG_CMD && msg.SenderId == SteamHost.IdBase, "CMD type + SenderId=1000");
            Check(msg != null && Same(cmd1, msg.Payload), "CMD payload identical");

            // ---- 5. host -> guest command ----
            Console.WriteLine("[5] CMD host -> guest");
            byte[] cmd2 = { 3, 49, 9, 8 };
            _host.SendCommand(cmd2);
            NetGuest.InMsg gmsg = null;
            Check(WaitFor(() => _guest.TryDequeueInbox(out gmsg), 5000), "guest inbox got host CMD");
            Check(gmsg != null && gmsg.Type == NetIo.MSG_CMD && Same(cmd2, gmsg.Payload), "guest CMD payload identical");

            // ---- 6. large session snapshot (~135 KB, real save JSON size) ----
            Console.WriteLine("[6] large snapshot (~135 KB)");
            byte[] big = Pattern(135390, 7);
            _host.SendSessionTo(SteamHost.IdBase, big);
            byte[] gotBig = null;
            Check(WaitFor(() => { gotBig = _guest.TakeLatestSession(); return gotBig != null; }, 8000), "guest received 135 KB SESSION");
            Check(Same(big, gotBig), "135 KB payload identical");

            // ---- 7. keepalive: host PING / guest PONG for ~2.6 s ----
            Console.WriteLine("[7] keepalive (PING/PONG)");
            PumpFor(2600);
            Check(_host.ClientCount == 1 && _guest.Connected, "still connected after PING/PONG rounds");

            // ---- 8. guest BYE -> host removes the peer ----
            Console.WriteLine("[8] guest disconnect (BYE)");
            _guest.Disconnect();
            Check(WaitFor(() => _host.ClientCount == 0, 4000), "host removed guest after BYE");

            // ---- 9. reconnect gets a fresh id ----
            Console.WriteLine("[9] reconnect");
            _guest.Connect(myId);
            Check(WaitFor(() => _guest.Connected && _host.ClientCount == 1, 10000), "reconnected");
            Check(_guest.ClientId == 2, "second connection gets slot id 2 (got " + _guest.ClientId + ")");
            clients = _host.GetClients();
            Check(clients.Length == 1 && clients[0].Id == SteamHost.IdBase + 1, "host client id = 1001");
            Check(_host.TryTakeJoin(out joined) && joined == SteamHost.IdBase + 1, "TryTakeJoin reports the new id");

            // ---- 10. timeout: stop pumping the guest -> host drops it after ~8 s ----
            Console.WriteLine("[10] keepalive timeout (no guest reply)");
            _pumpGuest = false;
            var sw = Stopwatch.StartNew();
            bool dropped = WaitFor(() => _host.ClientCount == 0, 14000);
            Check(dropped, "host timed out the silent guest after " + sw.ElapsedMilliseconds + " ms");

            // ---- 11. "+connect_lobby <id>" command-line parsing (v1.5.0) ----
            Console.WriteLine("[11] +connect_lobby command-line parsing");
            ulong lobbyId;
            bool ok = SteamLaunchArgs.TryParseConnectLobby(
                "\"C:\\Program Files (x86)\\Steam\\steamapps\\common\\BomberCrew\\BomberCrew.exe\" +connect_lobby 109775243775300661 -windowed", out lobbyId);
            Check(ok && lobbyId == 109775243775300661UL, "quoted exe path + lobby id parsed");
            ok = SteamLaunchArgs.TryParseConnectLobby("BomberCrew.exe +CONNECT_LOBBY 42", out lobbyId);
            Check(ok && lobbyId == 42UL, "case-insensitive flag + short id");
            ok = SteamLaunchArgs.TryParseConnectLobby("  +connect_lobby\t109775243775300661  ", out lobbyId);
            Check(ok && lobbyId == 109775243775300661UL, "tabs / surrounding spaces tolerated");
            ok = SteamLaunchArgs.TryParseConnectLobby("BomberCrew.exe -windowed", out lobbyId);
            Check(!ok && lobbyId == 0UL, "no flag -> not a join");
            ok = SteamLaunchArgs.TryParseConnectLobby("BomberCrew.exe +connect_lobby", out lobbyId);
            Check(!ok, "flag without value -> not a join");
            ok = SteamLaunchArgs.TryParseConnectLobby("BomberCrew.exe +connect_lobby notanumber", out lobbyId);
            Check(!ok, "non-numeric id -> not a join");
            ok = SteamLaunchArgs.TryParseConnectLobby("BomberCrew.exe +connect_lobby 0", out lobbyId);
            Check(!ok, "zero id -> not a join");
            ok = SteamLaunchArgs.TryParseConnectLobby("BomberCrew.exe -connect_lobby 5", out lobbyId);
            Check(!ok, "single-dash flag -> not a join");
            ok = SteamLaunchArgs.TryParseConnectLobby("", out lobbyId);
            Check(!ok, "empty command line -> not a join");

            // ---- 12. localisation (v1.5.0): zh is the default, en via dictionary ----
            Console.WriteLine("[12] localisation (zh / en)");
            Loc.Lang = Loc.Zh;
            Check(Loc.T("● 未联机") == "● 未联机", "zh: Chinese text passes through");
            Check(Loc.F("● 房主 · {0}/{1} 人在线", 2, 4) == "● 房主 · 2/4 人在线", "zh: template filled");
            Loc.Lang = Loc.En;
            Check(Loc.T("● 未联机") == "● Offline", "en: status pill translated");
            Check(Loc.T("创建房间（我当房主）") == "Create room (I'm host)", "en: primary button translated");
            Check(Loc.F("● 房主 · {0}/{1} 人在线", 2, 4) == "● Hosting · 2/4 online", "en: template filled");
            Check(Loc.F("房间已满（最多 {0} 人）", 4) == "Room is full (max 4 players)", "en: transport error template");
            Check(Loc.T("某个未翻译的字符串") == "某个未翻译的字符串", "en: unknown string falls back to zh");
            Check(Loc.Resolve("auto", "schinese", "en-US") == "zh", "auto: Steam schinese -> zh");
            Check(Loc.Resolve("auto", "english", "zh-CN") == "en", "auto: Steam english -> en");
            Check(Loc.Resolve("auto", "", "zh-CN") == "zh", "auto: no Steam, Windows zh-CN -> zh");
            Check(Loc.Resolve("auto", "", "en-US") == "en", "auto: no Steam, Windows en-US -> en");
            Check(Loc.Resolve("zh", "english", "en-US") == "zh", "explicit zh overrides Steam");
            Check(Loc.Resolve("en", "schinese", "zh-CN") == "en", "explicit en overrides Steam");
            Loc.Lang = Loc.Zh;

            _host.Stop();
            SteamAPI.Shutdown();
        }
        catch (Exception e)
        {
            Console.WriteLine("EXCEPTION: " + e);
            _fail++;
        }
        Console.WriteLine();
        Console.WriteLine("SteamNetTest: " + _pass + " passed, " + _fail + " failed");
        return _fail == 0 ? 0 : 1;
    }
}
