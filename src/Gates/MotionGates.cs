using System;
using System.Runtime.CompilerServices;
using FrooxEngine;
using FrooxEngine.FinalIK;
using HarmonyLib;

namespace CrowdControl.Gates;

/// <summary>
/// S4 (SPEC §6.1, §12): remote avatars' IK is solved on this client every frame
/// (<c>if (!IsEquipped || !IsUnderLocalUser) IK.Target?.SolveIK();</c>). Skipped for culled subjects.
/// <c>Priority.First</c> so we decide before IkCulling; returning false skips the original whatever later prefixes
/// return. For visible subjects we return true and IkCulling's own rules apply.
/// </summary>
[HarmonyPatch(typeof(VRIKAvatar), "OnCommonUpdate")]
internal static class IKGate
{
    private const string Gate = "IK";

    [HarmonyPriority(HarmonyLib.Priority.First)]
    private static bool Prefix(VRIKAvatar __instance, out long __state)
    {
        __state = 0L;
        if (Failsafe.IsDisabled(Gate)) return true;
        try
        {
            SubjectState? s = GateLookup.Subject(__instance.Slot);
            if (s == null) return true;
            // Keep IK while holding on an avatar hand grabber: its holder rides the IK-driven hand bone.
            if (s.SkipIK && !s.HoldingOnAvatar) { GateStats.IK++; return false; }
            __state = GateLookup.Start(s);
            return true;
        }
        catch (Exception ex)
        {
            Failsafe.Report(Gate, ex);
            return true;
        }
    }

    private static void Postfix(VRIKAvatar __instance, long __state)
    {
        if (__state != 0L) GateLookup.Stop(GateLookup.Subject(__instance.Slot), __state);
    }
}

/// <summary>
/// S5 (SPEC §6.1): dynamic bones are simulated locally. <c>Prepare</c> (main thread) decides per chain and zeroes
/// <c>_collisionMask</c> when skipping so the manager schedules no collisions; <c>RunSimulation</c> (worker threads)
/// and <c>FinishSimulation</c> read the per-chain flag. Whole ticks only; a grabbed chain is never skipped.
/// </summary>
[HarmonyPatch]
internal static class DynamicBoneGate
{
    private const string Gate = "DynamicBones";

    private sealed class ChainState
    {
        public volatile bool Gated;
        public long PrepareTicks;
        public SubjectState? Subject;
    }

    private static readonly ConditionalWeakTable<DynamicBoneChain, ChainState> States = new();
    private static readonly AccessTools.FieldRef<DynamicBoneChain, byte> CollisionMask =
        AccessTools.FieldRefAccess<DynamicBoneChain, byte>("_collisionMask");

    [HarmonyPatch(typeof(DynamicBoneChain), "Prepare")]
    [HarmonyPrefix]
    private static bool PreparePrefix(DynamicBoneChain __instance, out long __state)
    {
        __state = 0L;
        ChainState? cs = null;
        try
        {
            SubjectState? s = Failsafe.IsDisabled(Gate) ? null : GateLookup.Subject(__instance.Slot);
            if (s == null)
            {
                if (States.TryGetValue(__instance, out cs)) cs.Gated = false;
                return true;
            }
            cs = States.GetOrCreateValue(__instance);
            cs.Subject = s;
            if (s.SkipBones && !__instance.IsGrabbed && !CullApplier.IsExempt(s, __instance.Slot))
            {
                CollisionMask(__instance) = 0;
                cs.Gated = true;
                GateStats.DynamicBones++;
                return false;
            }
            cs.Gated = false;
            __state = GateLookup.Start(s);
            return true;
        }
        catch (Exception ex)
        {
            Failsafe.Report(Gate, ex);
            if (cs != null) cs.Gated = false;
            return true;
        }
    }

    [HarmonyPatch(typeof(DynamicBoneChain), "Prepare")]
    [HarmonyPostfix]
    private static void PreparePostfix(DynamicBoneChain __instance, long __state)
    {
        if (__state != 0L && States.TryGetValue(__instance, out ChainState? cs))
            cs.PrepareTicks = System.Diagnostics.Stopwatch.GetTimestamp() - __state;
    }

    [HarmonyPatch(typeof(DynamicBoneChain), "RunSimulation")]
    [HarmonyPrefix]
    private static bool RunPrefix(DynamicBoneChain __instance) =>
        !(States.TryGetValue(__instance, out ChainState? cs) && cs.Gated);

    [HarmonyPatch(typeof(DynamicBoneChain), "FinishSimulation")]
    [HarmonyPrefix]
    private static bool FinishPrefix(DynamicBoneChain __instance, out long __state)
    {
        __state = 0L;
        if (States.TryGetValue(__instance, out ChainState? cs))
        {
            if (cs.Gated) return false;
            if (cs.Subject != null) __state = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        return true;
    }

    [HarmonyPatch(typeof(DynamicBoneChain), "FinishSimulation")]
    [HarmonyPostfix]
    private static void FinishPostfix(DynamicBoneChain __instance, long __state)
    {
        if (__state == 0L || !States.TryGetValue(__instance, out ChainState? cs) || cs.Subject == null) return;
        // Worker-thread simulation time isn't on the main thread; count Prepare + Finish only.
        cs.Subject.CpuTicksThisFrame += cs.PrepareTicks + (System.Diagnostics.Stopwatch.GetTimestamp() - __state);
        cs.PrepareTicks = 0L;
    }
}
