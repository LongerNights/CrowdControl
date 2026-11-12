using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using FrooxEngine;
using FrooxEngine.ProtoFlux;
using FrooxEngine.ProtoFlux.CoreNodes;
using HarmonyLib;
using ProtoFlux.Runtimes.Execution;

namespace CrowdControl.Gates;

/// <summary>
/// S6 (SPEC §6.1): skip <c>ProtoFluxNodeGroup.RunNodeChanges</c> for groups on a culled avatar that are
/// <b>drive-only</b>: every change listener is a field drive or reference drive, so a skipped run only leaves driven
/// targets (local) at their last value. Only groups registered for continuous changes are touched. Change marks
/// stay queued in the group's dispatcher and are applied on the next run after the subject is shown again.
/// Update and event paths are not touched here (they are Risky, M4).
/// </summary>
[HarmonyPatch(typeof(ProtoFluxNodeGroup), nameof(ProtoFluxNodeGroup.RunNodeChanges))]
internal static class FluxDriveGate
{
    private const string Gate = "FluxDrives";

    internal sealed class GroupInfo
    {
        public int RebuildCount = int.MinValue;
        public Slot? FirstSlot;
        public bool DriveOnly;
    }

    private static readonly ConditionalWeakTable<ProtoFluxNodeGroup, GroupInfo> Infos = new();
    private static readonly Dictionary<Type, bool> SafeListenerTypes = new();

    [HarmonyPriority(HarmonyLib.Priority.First)]
    private static bool Prefix(ProtoFluxNodeGroup __instance, out long __state)
    {
        __state = 0L;
        if (Failsafe.IsDisabled(Gate) || !__instance.RegisteredForContinuousChanges) return true;
        try
        {
            GroupInfo info = Resolve(__instance);
            SubjectState? s = GateLookup.Subject(info.FirstSlot);
            if (s == null) return true;
            // Drive-only groups are Safe (S6); with Risky event skipping on, all continuous groups are skipped (R3).
            if (((s.SkipFluxDrives && info.DriveOnly) || s.SkipFluxEvents) && !CullApplier.IsExempt(s, info.FirstSlot!))
            {
                GateStats.FluxDrives++;
                return false;
            }
            __state = GateLookup.Start(s);
            return true;
        }
        catch (Exception ex)
        {
            Failsafe.Report(Gate, ex);
            return true;
        }
    }

    private static void Postfix(ProtoFluxNodeGroup __instance, long __state)
    {
        if (__state == 0L || !Infos.TryGetValue(__instance, out GroupInfo? info)) return;
        GateLookup.Stop(GateLookup.Subject(info.FirstSlot), __state);
    }

    /// <summary>Classification cached per group, rebuilt when the engine rebuilds the group.</summary>
    internal static GroupInfo Resolve(ProtoFluxNodeGroup group)
    {
        GroupInfo info = Infos.GetOrCreateValue(group);
        if (info.RebuildCount == group.RebuildCount) return info;
        Slot? first = null;
        bool driveOnly = true;
        int count = 0;
        foreach (ProtoFluxNode node in group.Nodes)
        {
            count++;
            first ??= node.Slot;
            if (driveOnly && node.NodeInstance is IExecutionChangeListener<FrooxEngineContext> listener && !IsSafeListener(listener.GetType()))
                driveOnly = false;
        }
        info.FirstSlot = first;
        info.DriveOnly = driveOnly && count > 0;
        info.RebuildCount = group.RebuildCount;
        return info;
    }

    private static bool IsSafeListener(Type type)
    {
        if (SafeListenerTypes.TryGetValue(type, out bool safe)) return safe;
        safe = false;
        for (Type? t = type; t != null; t = t.BaseType)
        {
            if (!t.IsGenericType) continue;
            Type def = t.GetGenericTypeDefinition();
            if (def == typeof(FieldDriveBase<>) || def == typeof(ReferenceDrive<>))
            {
                safe = true;
                break;
            }
        }
        SafeListenerTypes[type] = safe;
        return safe;
    }
}
