using System;
using Coop.Steam;

namespace Coop.Net
{
    /// <summary>
    /// v1.4.0: guest-side facade over the two transports. Either the TCP NetGuest
    /// (IP / LAN join) or the Steam P2P SteamGuest (Steam invite) is active at a
    /// time; CoopPlugin talks to this facade only.
    /// </summary>
    internal sealed class CoopGuest
    {
        public readonly NetGuest Tcp = new NetGuest();
        public readonly SteamGuest Steam = new SteamGuest();

        public bool Connected { get { return Tcp.Connected || Steam.Connected; } }
        public bool Connecting { get { return Tcp.Connecting || Steam.Connecting; } }
        public bool IsSteam { get { return Steam.Connected || Steam.Connecting; } }
        public byte ClientId { get { return Tcp.Connected ? Tcp.ClientId : Steam.ClientId; } }
        public string HostIp { get { return Tcp.Connected || Tcp.Connecting ? Tcp.HostIp : Steam.HostIp; } }
        public int StatesReceived { get { return Tcp.StatesReceived + Steam.StatesReceived; } }

        public string LastError
        {
            get
            {
                if (!string.IsNullOrEmpty(Steam.LastError)) return Steam.LastError;
                return Tcp.LastError ?? "";
            }
        }

        public void Connect(string ip, int port) { Tcp.Connect(ip, port); }
        public void ConnectSteam(ulong hostSteamId) { Steam.Connect(hostSteamId); }
        public void Pump() { Steam.Pump(); }

        public void SendCommand(byte[] payload)
        {
            if (Steam.Connected) Steam.SendCommand(payload);
            else if (Tcp.Connected) Tcp.SendCommand(payload);
        }

        public void Disconnect()
        {
            Tcp.Disconnect();
            Steam.Disconnect();
        }

        public bool TryDequeueInbox(out NetGuest.InMsg msg)
        {
            if (Steam.TryDequeueInbox(out msg)) return true;
            return Tcp.TryDequeueInbox(out msg);
        }

        public byte[] TakeLatestState()
        {
            byte[] s = Steam.TakeLatestState();
            if (s != null) return s;
            return Tcp.TakeLatestState();
        }

        public byte[] TakeLatestSession()
        {
            byte[] s = Steam.TakeLatestSession();
            if (s != null) return s;
            return Tcp.TakeLatestSession();
        }
    }
}
