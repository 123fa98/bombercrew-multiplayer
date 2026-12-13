using UnityEngine;

namespace Coop
{
    /// <summary>Shared state between the plugin component and Harmony patches.</summary>
    internal static class DispatchState
    {
        /// <summary>True while we are dispatching a remote player's synthetic click.</summary>
        public static bool DispatchingP2;

        /// <summary>Remote player cursor position in Unity screen coordinates (origin bottom-left), valid only while dispatching.</summary>
        public static Vector2 P2UnityPos;
    }
}
