using UnityEngine;

namespace DualMouse
{
    /// <summary>Shared state between the plugin component and Harmony patches.</summary>
    internal static class DualMouseState
    {
        /// <summary>True while we are dispatching player 2's synthetic click.</summary>
        public static bool DispatchingP2;

        /// <summary>Player 2 cursor position in Unity screen coordinates (origin bottom-left), valid only while dispatching.</summary>
        public static Vector2 P2UnityPos;
    }
}
