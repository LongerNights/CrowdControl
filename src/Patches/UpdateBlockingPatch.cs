using System;
using FrooxEngine;
using HarmonyLib;

namespace CrowdControl.Patches;

/// <summary>
/// S1 (SPEC §6.1): the engine recomputes the block flags from the user's block settings and would clear ours.
/// The postfix records what the engine wanted (so uncull can restore it exactly) and ORs our cull back in. The engine
/// also destroys any proxy avatar when the user isn't avatar-blocked, so the proxy is re-created for culled users.
/// </summary>
[HarmonyPatch(typeof(User), nameof(User.UpdateBlocking))]
internal static class UpdateBlockingPatch
{
    private const string Gate = "UpdateBlocking";

    private static void Prefix(User __instance, out (bool r, bool a, bool c) __state)
    {
        __state = (__instance.IsRenderingLocallyBlocked, __instance.IsAudioLocallyBlocked, __instance.IsCollisionLocallyBlocked);
    }

    private static void Postfix(User __instance, (bool r, bool a, bool c) __state)
    {
        if (Failsafe.IsDisabled(Gate)) return;
        try
        {
            if (__instance.IsRemoved || __instance.IsLocalUser) return;
            SubjectState? s = CullManager.Find(__instance);
            bool engineR = __instance.IsRenderingLocallyBlocked;
            bool engineA = __instance.IsAudioLocallyBlocked;
            bool engineC = __instance.IsCollisionLocallyBlocked;

            if (s == null)
            {
                // Not tracked yet: these are pure engine values; nothing of ours to re-apply.
                return;
            }
            s.EngineRender = engineR;
            s.EngineAudio = engineA;
            s.EngineCollision = engineC;
            s.EngineKnown = true;
            if (!s.Culled) return;

            // The engine marked the subtree dirty only if its own values differ from the old (pre-call) ones.
            bool engineMarked = engineR != __state.r || engineA != __state.a || engineC != __state.c;
            (bool r, bool a, bool c) = CullApplier.Wanted(s);
            bool differsFromOld = r != __state.r || a != __state.a || c != __state.c;
            if (r != engineR || a != engineA || c != engineC)
            {
                // Re-apply ours without a redundant dirty pass if the engine already did one.
                CullApplier.ApplyFlagsNoDirty(s);
                if (differsFromOld && !engineMarked) CullApplier.MarkSubtreeDirty(__instance);
            }
            CullApplier.EnsureProxy(s);
        }
        catch (Exception ex)
        {
            Failsafe.Report(Gate, ex);
        }
    }
}
