using HarmonyLib;
using UnityEngine;

namespace DualMouse
{
    /// <summary>
    /// The game reads "where is the pointer" through UISelector.GetScreenPosition()
    /// (mouse mode => Input.mousePosition). WalkableArea.OnClickToWalk and others
    /// use it to convert the click into a world-space ray. While dispatching
    /// player 2's synthetic click we return player 2's cursor position instead,
    /// so both players' clicks act at their own cursor.
    /// </summary>
    [HarmonyPatch(typeof(UISelector), "GetScreenPosition")]
    internal static class UISelector_GetScreenPosition_Patch
    {
        static void Postfix(ref Vector2 __result)
        {
            if (DualMouseState.DispatchingP2)
                __result = DualMouseState.P2UnityPos;
        }
    }
}
