using System;
using Coop.Steam;

namespace Coop.Net
{
    /// <summary>
    /// v1.4.0: one room, two transports. TCP (LAN / IP join) and Steam P2P
    /// (Steam invite) guests coexist in the same host: their client ids never
    /// collide (TCP ids are 1..N, Steam ids start at SteamHost.IdBase = 1000) and
    /// every broadcast goes out on both.
    /// </summary>
    internal sealed class CoopHost
    {
        public readonly NetHost Tcp = new NetHost();
        public readonly SteamHost Steam = new SteamHost();

        public bool Listening { get { return Tcp.Listening || Steam.Running; } }
        public bool Connected { get { return Tcp.Connected || Steam.Connected; } }
        public int ClientCount { get { return Tcp.ClientCount + Steam.ClientCount; } }
        public int StatesSent { get { return Tcp.StatesSent + Steam.StatesSent; } }
        public int StatesDropped { get { return Tcp.StatesDropped; } }

        public void Start(int port) { Tcp.Start(port); }
        public void Stop() { Tcp.Stop(); Steam.Stop(); }
        public void Pump() { Steam.Pump(); }

        public NetHost.ClientInfo[] GetClients()
        {
            var a = Tcp.GetClients();
            var b = Steam.GetClients();
            if (b.Length == 0) return a;
            var all = new NetHost.ClientInfo[a.Length + b.Length];
            Array.Copy(a, all, a.Length);
            Array.Copy(b, 0, all, a.Length, b.Length);
            return all;
        }

        public bool TryDequeueInbox(out NetHost.InMsg msg)
        {
            if (Tcp.TryDequeueInbox(out msg)) return true;
            return Steam.TryDequeueInbox(out msg);
        }

        public bool TryTakeJoin(out int clientId)
        {
            if (Tcp.TryTakeJoin(out clientId)) return true;
            return Steam.TryTakeJoin(out clientId);
        }

        public void SendState(byte[] snapshot) { Tcp.SendState(snapshot); Steam.SendState(snapshot); }
        public void SendSession(byte[] payload) { Tcp.SendSession(payload); Steam.SendSession(payload); }

        public void SendSessionTo(int clientId, byte[] payload)
        {
            if (clientId >= SteamHost.IdBase) Steam.SendSessionTo(clientId, payload);
            else Tcp.SendSessionTo(clientId, payload);
        }

        public void SendCommand(byte[] payload) { Tcp.SendCommand(payload); Steam.SendCommand(payload); }

        public void RelayCommand(byte[] payload, int senderId)
        {
            if (senderId >= SteamHost.IdBase)
            {
                Steam.RelayCommand(payload, senderId);
                Tcp.SendCommand(payload);
            }
            else
            {
                Tcp.RelayCommand(payload, senderId);
                Steam.SendCommand(payload);
            }
        }
    }
}
