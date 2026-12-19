// Minimal stand-ins for the BepInEx/Unity-side types the transport files reference.
// NetHost/NetGuest only call CoopPlugin.Log.*, so the real network code can run in a
// plain .NET console test without the game.

namespace Coop
{
    public static class CoopPlugin
    {
        public static readonly LogProxy Log = new LogProxy();
        public static bool Quiet;

        public class LogProxy
        {
            public void LogInfo(object message)
            {
                if (!Quiet) System.Console.WriteLine("[I] " + message);
            }

            public void LogWarning(object message)
            {
                if (!Quiet) System.Console.WriteLine("[W] " + message);
            }

            public void LogError(object message)
            {
                System.Console.WriteLine("[E] " + message);
            }
        }
    }
}
