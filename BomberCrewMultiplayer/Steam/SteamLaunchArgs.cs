using System;

namespace Coop.Steam
{
    /// <summary>
    /// v1.5.0: "+connect_lobby &lt;id&gt;" command-line detection (Steam invite
    /// launch). Same idea as BomberCrewMP's SteamFlight.CheckLaunchInvite: Steam
    /// starts the game with "+connect_lobby &lt;lobbyid&gt;" when a friend accepts
    /// an invite while the game is not running.
    ///
    /// Pure string logic (no Steamworks calls) so the Steam transport test can
    /// cover it without a lobby. Both Environment.CommandLine and
    /// SteamApps.GetLaunchCommandLine are scanned by SteamLobby.
    /// </summary>
    internal static class SteamLaunchArgs
    {
        public static bool TryParseConnectLobby(string commandLine, out ulong lobbyId)
        {
            lobbyId = 0;
            if (string.IsNullOrEmpty(commandLine)) return false;
            // Steam may quote the exe path and/or the argument; drop quotes and
            // split on whitespace (spaces and tabs).
            string[] args = commandLine.Replace("\"", "").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (string.Equals(args[i], "+connect_lobby", StringComparison.OrdinalIgnoreCase))
                {
                    ulong id;
                    if (ulong.TryParse(args[i + 1], out id) && id != 0)
                    {
                        lobbyId = id;
                        return true;
                    }
                    return false;      // first +connect_lobby wins even if malformed
                }
            }
            return false;
        }
    }
}
