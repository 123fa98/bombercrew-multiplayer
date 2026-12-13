using HarmonyLib;
using UnityEngine;

namespace Coop
{
    /// <summary>
    /// The game reads "where is the pointer" through UISelector.GetScreenPosition()
    /// (mouse mode => Input.mousePosition). WalkableArea.OnClickToWalk and others
    /// use it to convert the click into a world-space ray. While dispatching a
    /// remote player's synthetic click we return that player's cursor position
    /// instead, so both players' clicks act at their own cursor.
    /// </summary>
    [HarmonyPatch(typeof(UISelector), "GetScreenPosition")]
    internal static class UISelector_GetScreenPosition_Patch
    {
        static void Postfix(ref Vector2 __result)
        {
            if (DispatchState.DispatchingP2)
                __result = DispatchState.P2UnityPos;
        }
    }
}
