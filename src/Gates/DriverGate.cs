using System;
using System.Collections.Generic;
using System.Reflection;
using FrooxEngine;
using FrooxEngine.CommonAvatar;
using HarmonyLib;

namespace CrowdControl.Gates;

/// <summary>
/// S7/S8 (SPEC §6.1): per-type <c>OnCommonUpdate</c> gates for avatar drivers whose updates write only through
/// drives or <c>RawOutput</c> (verified in the decompiled source; FrameBudget's V11 list plus the viseme drivers and
/// analyzer). For remote users <c>VisemeAnalyzer</c> only copies the owner's viseme stream into RawOutputs and never
/// analyzes audio, so skipping it is local. Each type is patched on its own declared method, never a shared base.
/// </summary>
[HarmonyPatch]
internal static class DriverGate
{
    private const string Gate = "AvatarDrivers";

    private static readonly Type[] Types =
    {
        typeof(AvatarExpressionDriver),
        typeof(EyeManager),
        typeof(DirectVisemeDriver),
        typeof(DynamicVisemeDriver),
        typeof(VisemeAnalyzer),
        typeof(LookAtUser),
        typeof(CopyGlobalTransform),
        typeof(AxisAligner),
        typeof(PositionAtUser),
    };

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (Type t in Types)
        {
            MethodInfo? m = AccessTools.DeclaredMethod(t, "OnCommonUpdate", Type.EmptyTypes);
            if (m != null) yield return m;
            else CrowdControlMod.LogWarn($"Driver gate skipped: {t.Name}.OnCommonUpdate not found");
        }
    }

    private static bool Prefix(Component __instance, out long __state)
    {
        __state = 0L;
        if (Failsafe.IsDisabled(Gate)) return true;
        try
        {
            SubjectState? s = GateLookup.Subject(__instance.Slot);
            if (s == null) return true;
            if (s.SkipDrivers && !CullApplier.IsExempt(s, __instance.Slot)) { GateStats.AvatarDrivers++; return false; }
            __state = GateLookup.Start(s);
            return true;
        }
        catch (Exception ex)
        {
            Failsafe.Report(Gate, ex);
            return true;
        }
    }

    private static void Postfix(Component __instance, long __state)
    {
        if (__state != 0L) GateLookup.Stop(GateLookup.Subject(__instance.Slot), __state);
    }
}
