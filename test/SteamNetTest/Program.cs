// Steam P2P transport loopback test (real SteamNetworkingMessages, same Steam account).
//
// Uses the REAL plugin sources SteamHost/SteamGuest + NetIo and the game's own
// Steamworks.NET (Assembly-CSharp-firstpass.dll) + steam_api64.dll.
// Because both ends run on this one Steam account, the "remote" peer is our own
// SteamID: SteamNetworkingMessages loops the messages back, and the two ends use
// different channels (host rx 0 / guest rx 1) so they do not steal each other's
// messages. This validates framing, HELLO/WELCOME, session/state/command flow,
// large messages, keepalive and timeout against the real Steam API.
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
        Console.WriteLine("SteamNetTest: Steam P2P loopback (SteamNetworkingMessages)");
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


