using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Coop;
using Coop.Net;

namespace NetTest
{
    /// <summary>
    /// Automated transport tests for the REAL plugin network code (NetIo / NetHost /
    /// NetGuest, compiled from BomberCrewMultiplayer/Net into this console app).
    /// Covers: handshake + player ids, broadcast, guest command upload + relay that
    /// excludes the originator, latest-wins state, session snapshot + late-join
    /// replay + targeted session, command flood ordering, disconnect detection,
    /// room-full rejection, protocol-mismatch rejection and keepalive timeout.
    ///
    /// Run:  dotnet run --project test/NetTest.csproj -c Release
    /// </summary>
    static class Program
    {
        private static int _pass, _fail;

        private static void Check(bool ok, string name)
        {
            if (ok) { _pass++; Console.WriteLine("  PASS  " + name); }
            else { _fail++; Console.WriteLine("  FAIL  " + name); }
        }

        private static bool WaitFor(Func<bool> cond, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                try { if (cond()) return true; } catch { }
                Thread.Sleep(10);
            }
            try { return cond(); } catch { return false; }
        }

        private static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        private static NetHost StartHost(out int port)
        {
            port = FreePort();
            var host = new NetHost();
            host.Start(port);
            WaitFor(() => host.Listening, 2000);
            return host;
        }

        private static NetGuest Connect(int port)
        {
            var g = new NetGuest();
            g.Connect("127.0.0.1", port);
            WaitFor(() => g.Connected && g.ClientId != 0, 8000);
            return g;
        }

        private static void DrainInbox(NetGuest g, List<byte[]> into)
        {
            NetGuest.InMsg m;
            while (g.TryDequeueInbox(out m)) into.Add(m.Payload);
        }

        private static void DrainHostInbox(NetHost h, List<NetHost.InMsg> into)
        {
            NetHost.InMsg m;
            while (h.TryDequeueInbox(out m)) into.Add(m);
        }

        private static byte[] Cmd(byte kind, params byte[] tail)
        {
            var r = new byte[1 + tail.Length];
            r[0] = kind;
            Array.Copy(tail, 0, r, 1, tail.Length);
            return r;
        }

        // ------------------------------------------------------------------

        static void TestHandshakeAndIds()
        {
            Console.WriteLine("== handshake / player ids ==");
            int port;
            var host = StartHost(out port);
            try
            {
                var g1 = Connect(port);
                var g2 = Connect(port);
                Check(WaitFor(() => host.ClientCount == 2, 3000), "host sees 2 guests");
                Check(host.Connected && host.Listening, "host Connected & Listening with guests");
                Check(g1.ClientId == 1, "guest1 id = 1 (got " + g1.ClientId + ")");
                Check(g2.ClientId == 2, "guest2 id = 2 (got " + g2.ClientId + ")");
                Check(!string.IsNullOrEmpty(g1.HostName) && !string.IsNullOrEmpty(g2.HostName),
                    "WELCOME carries host name");
                int j1 = -1, j2 = -1;
                bool took1 = WaitFor(() => host.TryTakeJoin(out j1), 1000);
                bool took2 = WaitFor(() => host.TryTakeJoin(out j2), 1000);
                Check(took1 && j1 == 1 && took2 && j2 == 2, "join queue delivers new guest ids 1,2");
                Check(!host.TryTakeJoin(out int j3), "join queue empty afterwards");
                var clients = host.GetClients();
                Check(clients.Length == 2 && clients[0].Id != clients[1].Id, "GetClients lists both guests");
                g1.Disconnect(); g2.Disconnect();
            }
            finally { host.Stop(); }
        }

        static void TestCommandsAndRelay()
        {
            Console.WriteLine("== commands: upload / relay excludes originator / broadcast ==");
            int port;
            var host = StartHost(out port);
            try
            {
                var g1 = Connect(port);
                var g2 = Connect(port);
                WaitFor(() => host.ClientCount == 2, 3000);
                WaitFor(() => host.TryTakeJoin(out _), 500); // consume joins

                byte[] p1 = Cmd(35, 1, 2, 3);       // guest1 -> host
                g1.SendCommand(p1);
                var got = new List<NetHost.InMsg>();
                Check(WaitFor(() => { DrainHostInbox(host, got); return got.Exists(m => ByteEq(m.Payload, p1)); }, 2000),
                    "host receives guest1's command");
                var inMsg = got.Find(m => ByteEq(m.Payload, p1));
                Check(inMsg != null && inMsg.SenderId == 1, "upload carries SenderId = 1");

                host.RelayCommand(p1, 1);
                var g2got = new List<byte[]>();
                Check(WaitFor(() => { DrainInbox(g2, g2got); return g2got.Exists(b => ByteEq(b, p1)); }, 2000),
                    "relayed command reaches other guest");
                Thread.Sleep(200);
                var g1got = new List<byte[]>();
                DrainInbox(g1, g1got);
                Check(!g1got.Exists(b => ByteEq(b, p1)), "relayed command is NOT echoed to originator");

                byte[] p2 = Cmd(8, 7, 7);
                host.SendCommand(p2);
                var gc1 = new List<byte[]>(); var gc2 = new List<byte[]>();
                Check(WaitFor(() => { DrainInbox(g1, gc1); DrainInbox(g2, gc2);
                                      return gc1.Exists(b => ByteEq(b, p2)) && gc2.Exists(b => ByteEq(b, p2)); }, 2000),
                    "host broadcast reaches every guest");

                byte[] p3 = Cmd(17, 9);
                g2.SendCommand(p3);
                var got2 = new List<NetHost.InMsg>();
                Check(WaitFor(() => { DrainHostInbox(host, got2); return got2.Exists(m => ByteEq(m.Payload, p3) && m.SenderId == 2); }, 2000),
                    "guest2 upload carries SenderId = 2");
                g1.Disconnect(); g2.Disconnect();
            }
            finally { host.Stop(); }
        }

        static void TestStateLatestWins()
        {
            Console.WriteLine("== state snapshot: latest wins ==");
            int port;
            var host = StartHost(out port);
            try
            {
                var g1 = Connect(port);
                WaitFor(() => host.ClientCount == 1, 2000);
                byte[] last = null;
                for (int i = 0; i < 30; i++)
                {
                    last = new byte[] { 5, (byte)i, (byte)(i * 3) };
                    host.SendState(last);
                }
                byte[] got = null;
                Check(WaitFor(() => { got = g1.TakeLatestState(); return got != null && ByteEq(got, last); }, 3000),
                    "latest state snapshot arrives (older ones may be coalesced)");
                Check(g1.StatesReceived >= 1, "StatesReceived counted (" + g1.StatesReceived + ")");
                Check(host.StatesSent >= 1, "host StatesSent counted (" + host.StatesSent + ")");
                g1.Disconnect();
            }
            finally { host.Stop(); }
        }

        static void TestSessionAndLateJoin()
        {
            Console.WriteLine("== session: broadcast / late-join replay / targeted ==");
            int port;
            var host = StartHost(out port);
            try
            {
                var g1 = Connect(port);
                WaitFor(() => host.ClientCount == 1, 2000);
                WaitFor(() => host.TryTakeJoin(out _), 500);

                byte[] s1 = Encoding.UTF8.GetBytes("SESSION-1");
                host.SendSession(s1);
                byte[] g1s = null;
                Check(WaitFor(() => { g1s = g1.TakeLatestSession(); return g1s != null && ByteEq(g1s, s1); }, 2000),
                    "guest1 receives session broadcast");

                var g2 = Connect(port);
                WaitFor(() => host.ClientCount == 2, 3000);
                byte[] g2s = null;
                Check(WaitFor(() => { g2s = g2.TakeLatestSession(); return g2s != null && ByteEq(g2s, s1); }, 2000),
                    "late joiner receives last session snapshot immediately");
                int jid = -1;
                WaitFor(() => host.TryTakeJoin(out jid), 1000);
                Check(jid == 2, "late joiner id queued for targeted snapshot (" + jid + ")");

                byte[] s2 = Encoding.UTF8.GetBytes("SESSION-ONLY-TO-2");
                host.SendSessionTo(2, s2);
                byte[] t2 = null;
                Check(WaitFor(() => { t2 = g2.TakeLatestSession(); return t2 != null && ByteEq(t2, s2); }, 2000),
                    "targeted SendSessionTo reaches the addressed guest");
                Thread.Sleep(250);
                byte[] t1 = g1.TakeLatestSession();
                Check(t1 == null || !ByteEq(t1, s2), "targeted SendSessionTo does not reach other guests");
                g1.Disconnect(); g2.Disconnect();
            }
            finally { host.Stop(); }
        }

        static void TestCommandFloodOrder()
        {
            Console.WriteLine("== command flood: framing + order ==");
            int port;
            var host = StartHost(out port);
            try
            {
                var g1 = Connect(port);
                WaitFor(() => host.ClientCount == 1, 2000);
                WaitFor(() => host.TryTakeJoin(out _), 500);
                const int N = 300;
                for (int i = 0; i < N; i++)
                    g1.SendCommand(Cmd(2, (byte)(i & 0xFF), (byte)(i >> 8)));
                var got = new List<NetHost.InMsg>();
                bool ok = WaitFor(() => { DrainHostInbox(host, got); return got.Count >= N; }, 10000);
                bool order = ok && got.Count == N;
                if (order)
                    for (int i = 0; i < N; i++)
                    {
                        var p = got[i].Payload;
                        if (p == null || p.Length != 3 || p[0] != 2 || p[1] != (byte)(i & 0xFF) || p[2] != (byte)(i >> 8))
                        { order = false; break; }
                    }
                Check(ok, "all " + N + " commands arrived (" + got.Count + ")");
                Check(order, "commands arrived in order with intact payloads");
                g1.Disconnect();
            }
            finally { host.Stop(); }
        }

        static void TestDisconnectAndBroadcastContinues()
        {
            Console.WriteLine("== disconnect: host drops guest, others keep working ==");
            int port;
            var host = StartHost(out port);
            try
            {
                var g1 = Connect(port);
                var g2 = Connect(port);
                WaitFor(() => host.ClientCount == 2, 3000);
                WaitFor(() => host.TryTakeJoin(out _), 1000); // drain joins for 1 & 2
                WaitFor(() => host.TryTakeJoin(out _), 1000);
                g1.Disconnect();
                Check(WaitFor(() => host.ClientCount == 1, 3000), "host sees guest1 leave (count 1)");
                Check(!host.TryTakeJoin(out _), "no bogus join after disconnect");

                byte[] p = Cmd(4, 1);
                host.SendCommand(p);
                var g2got = new List<byte[]>();
                Check(WaitFor(() => { DrainInbox(g2, g2got); return g2got.Exists(b => ByteEq(b, p)); }, 2000),
                    "remaining guest still receives broadcasts");
                Check(!g1.Connected, "disconnected guest is not Connected");
                g2.Disconnect();
            }
            finally { host.Stop(); }
        }

        static void TestRoomFullReject()
        {
            Console.WriteLine("== room full: 4th guest rejected with BYE ==");
            int port;
            var host = StartHost(out port);
            try
            {
                var g1 = Connect(port);
                var g2 = Connect(port);
                var g3 = Connect(port);
                WaitFor(() => host.ClientCount == 3, 4000);
                Check(g1.ClientId == 1 && g2.ClientId == 2 && g3.ClientId == 3, "three guests get ids 1,2,3");

                var g4 = new NetGuest();
                g4.Connect("127.0.0.1", port);
                bool rejected = WaitFor(() => !g4.Connecting && !g4.Connected && !string.IsNullOrEmpty(g4.LastError), 8000);
                Check(rejected, "4th guest is rejected (" + g4.LastError + ")");
                Check(host.ClientCount == 3, "host keeps exactly 3 guests");
                g4.Disconnect();
                g1.Disconnect(); g2.Disconnect(); g3.Disconnect();
            }
            finally { host.Stop(); }
        }

        static void TestProtocolMismatchReject()
        {
            Console.WriteLine("== protocol mismatch: wrong HELLO version gets BYE ==");
            int port;
            var host = StartHost(out port);
            try
            {
                using (var c = new TcpClient())
                {
                    c.NoDelay = true;
                    c.Connect("127.0.0.1", port);
                    var s = c.GetStream();
                    s.ReadTimeout = 3000;
                    // host sends WELCOME first
                    byte type; byte[] payload;
                    bool welcome = ReadRaw(s, out type, out payload);
                    Check(welcome && type == NetIo.MSG_WELCOME, "raw client gets WELCOME");

                    // HELLO with a bogus protocol version (99)
                    var ms = new MemoryStream();
                    var bw = new BinaryWriter(ms, Encoding.UTF8);
                    bw.Write((byte)99);
                    bw.Write("raw-wrong-version");
                    bw.Flush();
                    byte[] hello = NetIo.Build(NetIo.MSG_HELLO, ms.ToArray());
                    s.Write(hello, 0, hello.Length);
                    s.Flush();

                    bool gotBye = false;
                    bool byeOk = WaitFor(() =>
                    {
                        if (!ReadRaw(s, out byte t, out byte[] pl)) return false;
                        if (t == NetIo.MSG_BYE) { gotBye = true; return true; }
                        return false;
                    }, 3000);
                    Check(byeOk && gotBye, "wrong-version HELLO is answered with BYE");
                }
                Check(WaitFor(() => host.ClientCount == 0, 3000), "rejected raw client is dropped (count 0)");
            }
            finally { host.Stop(); }
        }

        static void TestKeepaliveTimeout()
        {
            Console.WriteLine("== keepalive: silent client is dropped after ~8s ==");
            int port;
            var host = StartHost(out port);
            try
            {
                using (var c = new TcpClient())
                {
                    c.NoDelay = true;
                    c.Connect("127.0.0.1", port);
                    var s = c.GetStream();
                    s.ReadTimeout = 500;
                    byte type; byte[] payload;
                    ReadRaw(s, out type, out payload); // WELCOME
                    var ms = new MemoryStream();
                    var bw = new BinaryWriter(ms, Encoding.UTF8);
                    bw.Write((byte)NetIo.PROTOCOL_VERSION);
                    bw.Write("silent-client");
                    bw.Flush();
                    byte[] hello = NetIo.Build(NetIo.MSG_HELLO, ms.ToArray());
                    s.Write(hello, 0, hello.Length);
                    s.Flush();
                    Check(WaitFor(() => host.ClientCount == 1, 3000), "silent client accepted & counted");

                    // Drain incoming frames (PINGs) WITHOUT replying PONG.
                    bool sawPing = false;
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 9000)
                    {
                        try
                        {
                            byte t; byte[] pl;
                            if (ReadRaw(s, out t, out pl) && t == NetIo.MSG_PING) sawPing = true;
                        }
                        catch (IOException) { /* read timeout; keep waiting */ }
                        if (host.ClientCount == 0) break;
                    }
                    Check(sawPing, "host sent keepalive PINGs");
                    Check(WaitFor(() => host.ClientCount == 0, 4000), "silent client timed out and was removed");
                }
            }
            finally { host.Stop(); }
        }

        static void TestPayloadCodecAndFraming()
        {
            Console.WriteLine("== payload codec + frame format ==");
            var w = new PayloadWriter();
            w.Byte(0xA5); w.UShort(0xBEEF); w.UInt(0xDEADBEEF); w.Int(-12345);
            w.Float(3.5f); w.Double(-1e-9); w.Str(""); w.Str("中文 · bombe");
            string big = "{\"k\":\"" + new string('x', 135000) + "\"}";
            w.Str(big);
            byte[] payload = w.ToArray();

            var r = new PayloadReader(payload);
            Check(r.Byte() == 0xA5, "byte roundtrip");
            Check(r.UShort() == 0xBEEF, "ushort roundtrip");
            Check(r.UInt() == 0xDEADBEEFu, "uint roundtrip");
            Check(r.Int() == -12345, "int roundtrip");
            Check(r.Float() == 3.5f, "float roundtrip");
            Check(r.Double() == -1e-9, "double roundtrip");
            Check(r.Str() == "", "empty string roundtrip");
            Check(r.Str() == "中文 · bombe", "unicode string roundtrip");
            Check(r.Str() == big, "135 KB string roundtrip (save-JSON sized)");
            Check(!r.HasMore, "reader consumed exactly the payload");

            byte[] frame = NetIo.Build(NetIo.MSG_CMD, payload);
            using (var ms = new MemoryStream(frame))
            {
                byte type; byte[] got;
                Check(NetIo.ReadMessage(ms, out type, out got), "frame readable");
                Check(type == NetIo.MSG_CMD, "frame type preserved");
                Check(ByteEq(got, payload), "frame payload identical (" + (got != null ? got.Length : -1) + " bytes)");
            }

            byte[] emptyFrame = NetIo.Build(NetIo.MSG_PING, null);
            using (var ms = new MemoryStream(emptyFrame))
            {
                byte type; byte[] got;
                Check(NetIo.ReadMessage(ms, out type, out got) && type == NetIo.MSG_PING && got.Length == 0,
                    "empty payload frame");
            }

            byte[] huge = new byte[1024 * 1024];
            new Random(7).NextBytes(huge);
            byte[] hugeFrame = NetIo.Build(NetIo.MSG_STATE, huge);
            using (var ms = new MemoryStream(hugeFrame))
            {
                byte type; byte[] got;
                Check(NetIo.ReadMessage(ms, out type, out got) && ByteEq(got, huge), "1 MB payload frame roundtrip");
            }

            byte[] bad = new byte[5];
            bad[0] = NetIo.MSG_STATE; bad[1] = 0xFF; bad[2] = 0xFF; bad[3] = 0xFF; bad[4] = 0x7F; // ~2 GB length
            using (var ms = new MemoryStream(bad))
            {
                byte type; byte[] got;
                Check(!NetIo.ReadMessage(ms, out type, out got), "absurd frame length rejected (no huge alloc)");
            }
        }

        static void TestRelayToThreeGuests()
        {
            Console.WriteLine("== relay / broadcast with 3 guests ==");
            int port;
            var host = StartHost(out port);
            try
            {
                var g1 = Connect(port);
                var g2 = Connect(port);
                var g3 = Connect(port);
                WaitFor(() => host.ClientCount == 3, 4000);
                WaitFor(() => host.TryTakeJoin(out _), 1000);
                WaitFor(() => host.TryTakeJoin(out _), 1000);
                WaitFor(() => host.TryTakeJoin(out _), 1000);

                byte[] up = Cmd(35, 11, 22);
                g1.SendCommand(up);
                var hin = new List<NetHost.InMsg>();
                Check(WaitFor(() => { DrainHostInbox(host, hin); return hin.Exists(m => ByteEq(m.Payload, up)); }, 2000),
                    "host receives guest1 upload (3 guests online)");
                int sid = -1;
                foreach (var m in hin) if (ByteEq(m.Payload, up)) sid = m.SenderId;
                Check(sid == 1, "SenderId is 1");

                host.RelayCommand(up, sid);
                var got2 = new List<byte[]>(); var got3 = new List<byte[]>();
                Check(WaitFor(() =>
                {
                    DrainInbox(g2, got2); DrainInbox(g3, got3);
                    return got2.Exists(b => ByteEq(b, up)) && got3.Exists(b => ByteEq(b, up));
                }, 2000), "relay reaches both other guests");
                Thread.Sleep(200);
                var got1 = new List<byte[]>();
                DrainInbox(g1, got1);
                Check(!got1.Exists(b => ByteEq(b, up)), "relay not echoed to originator");

                byte[] bcast = Cmd(6, 1);
                host.SendCommand(bcast);
                var c1 = new List<byte[]>(); var c2 = new List<byte[]>(); var c3 = new List<byte[]>();
                Check(WaitFor(() =>
                {
                    DrainInbox(g1, c1); DrainInbox(g2, c2); DrainInbox(g3, c3);
                    return c1.Exists(b => ByteEq(b, bcast)) && c2.Exists(b => ByteEq(b, bcast)) && c3.Exists(b => ByteEq(b, bcast));
                }, 2000), "host broadcast reaches all 3 guests");
                g1.Disconnect(); g2.Disconnect(); g3.Disconnect();
            }
            finally { host.Stop(); }
        }

        static void TestGuestReconnect()
        {
            Console.WriteLine("== guest reconnect (same NetGuest instance after Disconnect) ==");
            int port;
            var host = StartHost(out port);
            try
            {
                var g = Connect(port);
                WaitFor(() => host.ClientCount == 1, 2000);
                Check(g.ClientId == 1, "first connect gets id 1");
                g.Disconnect();
                Check(WaitFor(() => host.ClientCount == 0, 3000), "host sees the disconnect");
                WaitFor(() => !g.Connecting && !g.Connected, 1000);

                g.Connect("127.0.0.1", port);
                bool reconnected = WaitFor(() => g.Connected && g.ClientId != 0, 8000);
                Check(reconnected, "reconnect handshake completes");
                Check(g.ClientId == 2, "reconnect gets a fresh id (" + g.ClientId + ")");
                Check(WaitFor(() => host.ClientCount == 1, 2000), "host sees the reconnected guest");

                byte[] p = Cmd(4, 9);
                host.SendCommand(p);
                var got = new List<byte[]>();
                Check(WaitFor(() => { DrainInbox(g, got); return got.Exists(b => ByteEq(b, p)); }, 2000),
                    "broadcast works after reconnect");
                g.Disconnect();
            }
            finally { host.Stop(); }
        }

        static void TestNoGuestsAndConnectRefused()
        {
            Console.WriteLine("== host without guests + refused connect + port-in-use ==");
            int port;
            var host = StartHost(out port);
            try
            {
                Check(host.Listening && !host.Connected, "lone host: Listening=true, Connected=false");
                Check(host.ClientCount == 0, "lone host: ClientCount=0");
                try
                {
                    host.SendState(new byte[] { 1, 2, 3 });
                    host.SendSession(new byte[] { 4, 5 });
                    host.SendCommand(new byte[] { 8 });
                    Check(true, "sends with zero guests do not throw");
                }
                catch { Check(false, "sends with zero guests do not throw"); }

                var g = Connect(port);
                Check(WaitFor(() => host.ClientCount == 1 && host.Connected, 2000), "guest joins the lone host");
                byte[] st = new byte[] { 9, 9 };
                host.SendState(st);
                byte[] got = null;
                Check(WaitFor(() => { got = g.TakeLatestState(); return got != null && ByteEq(got, st); }, 2000),
                    "state flows once a guest is connected");
                g.Disconnect();

                // start a second host on the same port -> must fail cleanly (Listening=false)
                var host2 = new NetHost();
                host2.Start(port);
                Check(!host2.Listening, "host.Start on a busy port fails cleanly (Listening=false)");
                try { host2.Stop(); } catch { }
            }
            finally { host.Stop(); }

            // connect to a port nobody listens on
            var refused = new NetGuest();
            refused.Connect("127.0.0.1", FreePort());
            bool done = WaitFor(() => !refused.Connecting && !refused.Connected && !string.IsNullOrEmpty(refused.LastError), 10000);
            Check(done, "connect to a dead port fails fast with LastError (" + refused.LastError + ")");
            refused.Disconnect();
        }

        static void TestHostStopAndGuestSendAfter()
        {
            Console.WriteLine("== host stops: guests notice, later sends are harmless ==");
            int port;
            var host = StartHost(out port);
            var g1 = Connect(port);
            var g2 = Connect(port);
            WaitFor(() => host.ClientCount == 2, 3000);
            host.Stop();
            Check(WaitFor(() => !g1.Connected && !g2.Connected, 4000),
                "both guests notice the host stopping (Connected=false)");
            Check(host.ClientCount == 0 && !host.Listening, "host is fully stopped");

            try
            {
                g1.SendCommand(new byte[] { 35, 1 });
                g2.SendCommand(new byte[] { 38, 2 });
                var g1in = new List<byte[]>();
                DrainInbox(g1, g1in);
                Check(true, "SendCommand after the host is gone does not throw");
            }
            catch { Check(false, "SendCommand after the host is gone does not throw"); }
            g1.Disconnect(); g2.Disconnect();
        }

        static void TestConcurrentGuestSends()
        {
            Console.WriteLine("== concurrent sender threads on one guest ==");
            int port;
            var host = StartHost(out port);
            try
            {
                var g1 = Connect(port);
                WaitFor(() => host.ClientCount == 1, 2000);
                WaitFor(() => host.TryTakeJoin(out _), 1000);

                const int threads = 4, per = 60;
                var errs = new List<string>();
                var workers = new List<Thread>();
                for (int t = 0; t < threads; t++)
                {
                    int tt = t;
                    var th = new Thread(() =>
                    {
                        try
                        {
                            for (int i = 0; i < per; i++)
                                g1.SendCommand(Cmd(35, (byte)tt, (byte)i, (byte)((tt << 4) | (i & 0x0F))));
                        }
                        catch (Exception e) { lock (errs) errs.Add(e.Message); }
                    }) { IsBackground = true };
                    workers.Add(th);
                    th.Start();
                }
                foreach (var th in workers) th.Join(5000);

                var got = new List<NetHost.InMsg>();
                WaitFor(() => { DrainHostInbox(host, got); return got.Count >= threads * per; }, 5000);
                var seen = new HashSet<string>();
                bool intact = got.Count == threads * per;
                foreach (var m in got)
                {
                    var p = m.Payload;
                    if (p == null || p.Length != 4 || p[0] != 35) { intact = false; break; }
                    seen.Add(p[1] + ":" + p[2]);
                }
                Check(errs.Count == 0, "no exceptions in sender threads (" + errs.Count + ")");
                Check(got.Count == threads * per, "host received every command (" + got.Count + "/" + (threads * per) + ")");
                Check(intact && seen.Count == threads * per, "each frame intact; no interleaving (" + seen.Count + " unique)");
                g1.Disconnect();
            }
            finally { host.Stop(); }
        }

        static void TestLockedQueueConcurrency()
        {
            Console.WriteLine("== LockedQueue: multi-producer / multi-consumer ==");
            var q = new LockedQueue<int>();
            const int producers = 2, consumers = 2, per = 2000;
            var consumed = new List<int>();
            var errs = 0;
            var prodThreads = new List<Thread>();
            for (int p = 0; p < producers; p++)
            {
                int pp = p;
                var t = new Thread(() =>
                {
                    try { for (int i = 0; i < per; i++) q.Enqueue(pp * per + i); }
                    catch { Interlocked.Increment(ref errs); }
                }) { IsBackground = true };
                prodThreads.Add(t);
                t.Start();
            }
            var consThreads = new List<Thread>();
            int remaining = producers * per;
            for (int c = 0; c < consumers; c++)
            {
                var t = new Thread(() =>
                {
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 4000)
                    {
                        int v;
                        if (q.TryDequeue(out v))
                        {
                            lock (consumed) consumed.Add(v);
                            if (Interlocked.Decrement(ref remaining) <= 0) return;
                        }
                        else Thread.Sleep(1);
                    }
                }) { IsBackground = true };
                consThreads.Add(t);
                t.Start();
            }
            foreach (var t in prodThreads) t.Join(5000);
            foreach (var t in consThreads) t.Join(5000);
            Check(errs == 0, "no producer exceptions");
            Check(consumed.Count == producers * per, "every enqueued item was dequeued once (" + consumed.Count + "/" + (producers * per) + ")");
            var uniq = new HashSet<int>(consumed);
            Check(uniq.Count == consumed.Count, "no duplicates / no torn items");
            Check(q.Count == 0, "queue empty at the end");
        }

        static void TestMalformedPayloadsThrow()
        {
            Console.WriteLine("== malformed payload readers throw (callers wrap them) ==");
            bool threwEmpty = false;
            try { new PayloadReader(new byte[0]).Byte(); } catch { threwEmpty = true; }
            Check(threwEmpty, "reading past the end throws instead of returning garbage");

            byte[] truncated;
            {
                var w = new PayloadWriter();
                w.Byte(1); w.Int(1234); w.Str("hello");
                byte[] full = w.ToArray();
                truncated = new byte[full.Length - 6]; // cut into the string
                Array.Copy(full, truncated, truncated.Length);
            }
            bool threwTrunc = false;
            try
            {
                var r = new PayloadReader(truncated);
                r.Byte(); r.Int(); r.Str();
            }
            catch { threwTrunc = true; }
            Check(threwTrunc, "truncated string payload throws");

            // The real transport rejects a corrupt frame header instead of hanging.
            byte[] junk = new byte[] { 3, 200, 0, 0, 0 }; // claims 200 bytes, sends none
            using (var ms = new MemoryStream(junk))
            {
                byte type; byte[] payload;
                Check(!NetIo.ReadMessage(ms, out type, out payload), "truncated frame body is rejected (ReadMessage=false)");
            }
        }

        // ------------------------------------------------------------------

        private static bool ByteEq(byte[] a, byte[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static bool ReadRaw(Stream s, out byte type, out byte[] payload)
        {
            type = 0; payload = null;
            byte[] head = new byte[5];
            int off = 0;
            while (off < 5)
            {
                int n = s.Read(head, off, 5 - off);
                if (n <= 0) return false;
                off += n;
            }
            int len = head[1] | (head[2] << 8) | (head[3] << 16) | (head[4] << 24);
            payload = new byte[len];
            off = 0;
            while (off < len)
            {
                int n = s.Read(payload, off, len - off);
                if (n <= 0) return false;
                off += n;
            }
            type = head[0];
            return true;
        }

        static int Main(string[] args)
        {
            CoopPlugin.Quiet = args.Length > 0 && args[0] == "--quiet";
            Console.WriteLine("Bomber Crew co-op transport tests (real NetIo/NetHost/NetGuest source)");
            Console.WriteLine("PROTOCOL_VERSION = " + NetIo.PROTOCOL_VERSION + ", MaxClients = " + NetHost.MaxClients);
            var sw = Stopwatch.StartNew();
            TestHandshakeAndIds();
            TestCommandsAndRelay();
            TestStateLatestWins();
            TestSessionAndLateJoin();
            TestCommandFloodOrder();
            TestDisconnectAndBroadcastContinues();
            TestRoomFullReject();
            TestProtocolMismatchReject();
            TestKeepaliveTimeout();
            TestPayloadCodecAndFraming();
            TestRelayToThreeGuests();
            TestGuestReconnect();
            TestNoGuestsAndConnectRefused();
            TestHostStopAndGuestSendAfter();
            TestConcurrentGuestSends();
            TestLockedQueueConcurrency();
            TestMalformedPayloadsThrow();
            sw.Stop();
            Console.WriteLine();
            Console.WriteLine("RESULT: " + _pass + " passed, " + _fail + " failed  (" + sw.ElapsedMilliseconds + " ms)");
            return _fail == 0 ? 0 : 1;
        }
    }
}
