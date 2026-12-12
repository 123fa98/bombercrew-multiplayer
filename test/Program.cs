using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

// Protocol under test: [1 type][4 len LE][payload]
//   MSG_HELLO=1 guest->host name
//   MSG_WELCOME=2 host->guest name
//   MSG_CMD=3    both ways semantic command
//   MSG_STATE=4  host->guest world snapshot
//   MSG_BYE=5
//   MSG_PING=6   host->guest keepalive
//   MSG_PONG=7   guest->host keepalive reply
//   MSG_SESSION=8 host->guest lobby/session state
static class Proto
{
    public const byte MSG_HELLO = 1, MSG_WELCOME = 2, MSG_CMD = 3, MSG_STATE = 4, MSG_BYE = 5, MSG_PING = 6, MSG_PONG = 7, MSG_SESSION = 8;

    public static byte[] Build(byte type, byte[] payload)
    {
        payload ??= Array.Empty<byte>();
        var msg = new byte[5 + payload.Length];
        msg[0] = type;
        int len = payload.Length;
        msg[1] = (byte)(len & 0xFF);
        msg[2] = (byte)((len >> 8) & 0xFF);
        msg[3] = (byte)((len >> 16) & 0xFF);
        msg[4] = (byte)((len >> 24) & 0xFF);
        payload.CopyTo(msg, 5);
        return msg;
    }

    public static bool Read(Stream s, out byte type, out byte[] payload)
    {
        type = 0; payload = null;
        var head = new byte[5];
        if (!ReadExact(s, head, 5)) return false;
        int len = head[1] | (head[2] << 8) | (head[3] << 16) | (head[4] << 24);
        if (len < 0 || len > 32 * 1024 * 1024) return false;
        var body = new byte[len];
        if (len > 0 && !ReadExact(s, body, len)) return false;
        type = head[0]; payload = body; return true;
    }

    static bool ReadExact(Stream s, byte[] b, int n)
    {
        int off = 0;
        while (off < n)
        {
            int r;
            try { r = s.Read(b, off, n - off); } catch { return false; }
            if (r <= 0) return false;
            off += r;
        }
        return true;
    }

    // Minimal state-snapshot payload (VERSION 2), valid enough for the plugin to parse:
    //   byte version=2, string scene, byte hasBomber=1, 3 doubles + 4 floats pose,
    //   int altitude=0, 3 bytes flags, 2 bytes door/gear, byte crewCount=0, byte fighterCount=0.
    public static byte[] MakeStateV2()
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write((byte)2);
        WriteStr(w, "Mission_Main");
        w.Write((byte)1);
        w.Write(0.0); w.Write(0.0); w.Write(0.0);              // position
        w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f);     // rotation
        w.Write(0);                                            // altitude target
        w.Write((byte)0); w.Write((byte)0); w.Write((byte)0);   // bailout, emergency, doorState
        w.Write((byte)0);                                      // gearState
        w.Write((byte)0);                                      // crewCount
        w.Write((byte)0);                                      // fighterCount
        w.Flush();
        return ms.ToArray();
    }

    static void WriteStr(BinaryWriter w, string s)
    {
        s ??= string.Empty;
        var bytes = Encoding.UTF8.GetBytes(s);
        w.Write(bytes.Length);
        w.Write(bytes);
    }

    // Minimal session payload: byte phase=1(slot), byte slot=0, str saveJson, str missionRef.
    public static byte[] MakeSessionV1()
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write((byte)1);              // phase = slot-selected
        w.Write((byte)0);              // slot
        WriteStr(w, "{\"test\":1}");   // save json
        WriteStr(w, "FIRST_MISSION");  // mission ref
        w.Flush();
        return ms.ToArray();
    }
}

static class Program
{
    static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0] : "client";
        int port = args.Length > 1 ? int.Parse(args[1]) : 27015;
        return mode == "server" ? RunServer(port) : RunClient(port);
    }

    // Stand-in HOST: accepts the game-as-guest, checks HELLO/CMD/PONG, sends STATE/PING.
    static int RunServer(int port)
    {
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        Console.WriteLine($"TEST SERVER listening :{port}");
        using var c = listener.AcceptTcpClient();
        c.NoDelay = true;
        var s = c.GetStream();
        Console.WriteLine("guest connected");

        s.Write(Proto.Build(Proto.MSG_WELCOME, Encoding.UTF8.GetBytes("test-host")));
        s.Flush();

        int cmds = 0, pongs = 0; bool hello = false;
        var reader = new Thread(() =>
        {
            while (Proto.Read(s, out byte tp, out byte[] pl))
            {
                if (tp == Proto.MSG_HELLO)
                {
                    hello = true;
                    Console.WriteLine($"HELLO: {Encoding.UTF8.GetString(pl)}");
                }
                else if (tp == Proto.MSG_CMD)
                {
                    cmds++;
                    if (cmds <= 3)
                        Console.WriteLine($"CMD kind={pl[0]} len={pl.Length}");
                }
                else if (tp == Proto.MSG_PONG)
                {
                    pongs++;
                }
            }
        }) { IsBackground = true };
        reader.Start();

        byte[] state = Proto.MakeStateV2();
        byte[] session = Proto.MakeSessionV1();
        int sent = 0;
        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                s.Write(Proto.Build(Proto.MSG_STATE, state));
                if (sent == 1) s.Write(Proto.Build(Proto.MSG_SESSION, session));
                if (sent % 5 == 0) s.Write(Proto.Build(Proto.MSG_PING, null));
                s.Flush();
                sent++;
            }
            catch { break; }
            Thread.Sleep(200);
        }
        Console.WriteLine($"RESULT hello={hello} cmds={cmds} pongs={pongs} states_sent={sent}");
        return hello ? 0 : 1;
    }

    // Stand-in GUEST: connects to the game-as-host, sends HELLO/CMD/PONG, checks STATE/PING.
    static int RunClient(int port)
    {
        using var c = new TcpClient();
        c.NoDelay = true;
        c.Connect("127.0.0.1", port);
        var s = c.GetStream();
        Console.WriteLine($"connected to 127.0.0.1:{port}");
        s.Write(Proto.Build(Proto.MSG_HELLO, Encoding.UTF8.GetBytes("test-guest")));
        s.Flush();

        int states = 0, pings = 0, sessions = 0; bool welcome = false;

        var sender = new Thread(() =>
        {
            var start = DateTime.UtcNow;
            int i = 0;
            while ((DateTime.UtcNow - start).TotalSeconds < 12)
            {
                try
                {
                    if (i == 5)
                    {
                        // A minimal KIND_CLICK command (payload starts with byte 1).
                        var cmd = new byte[] { 1, 255, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                        s.Write(Proto.Build(Proto.MSG_CMD, cmd));
                        Console.WriteLine("sent CMD (KIND_CLICK)");
                    }
                    s.Flush();
                }
                catch { break; }
                i++;
                Thread.Sleep(100);
            }
        }) { IsBackground = true };
        sender.Start();

        var deadline = DateTime.UtcNow.AddSeconds(14);
        while (DateTime.UtcNow < deadline)
        {
            if (!Proto.Read(s, out byte tp, out byte[] pl)) break;
            if (tp == Proto.MSG_WELCOME)
            {
                welcome = true;
                Console.WriteLine($"WELCOME: {Encoding.UTF8.GetString(pl)}");
            }
            else if (tp == Proto.MSG_STATE)
            {
                states++;
                if (states == 1)
                    Console.WriteLine($"first STATE bytes={pl.Length} version={pl[0]}");
            }
            else if (tp == Proto.MSG_SESSION)
            {
                sessions++;
                Console.WriteLine($"SESSION bytes={pl.Length} phase={pl[0]} slot={pl[1]}");
            }
            else if (tp == Proto.MSG_PING)
            {
                pings++;
                s.Write(Proto.Build(Proto.MSG_PONG, null));
                s.Flush();
            }
        }
        Console.WriteLine($"RESULT welcome={welcome} states={states} sessions={sessions} pings={pings}");
        return welcome && states > 0 && sessions > 0 ? 0 : 1;
    }
}
