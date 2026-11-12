using System;
using FrooxEngine;
using FrooxEngine.ProtoFlux;
using HarmonyLib;

namespace CrowdControl.Gates;

/// <summary>
/// R1 held-object exemption (SPEC §6.2, §6.4): with collision culling on, the engine's own check
/// (<c>activeUser.IsCollisionLocallyBlocked</c>) would also remove colliders of world objects a culled user holds.
/// This re-enables exactly those colliders by re-running the rest of the engine's check without the user flag.
/// </summary>
[HarmonyPatch(typeof(Collider), "EntityShouldBeActive", MethodType.Getter)]
internal static class ColliderExemptionGate
{
    private const string Gate = "ColliderExemption";

    private static readonly AccessTools.FieldRef<Collider, IColliderOwner?> Owner =
        AccessTools.FieldRefAccess<Collider, IColliderOwner?>("_owner");

    private static void Postfix(Collider __instance, ref bool __result)
    {
        if (__result || Failsafe.IsDisabled(Gate)) return;
        try
        {
            SubjectState? s = GateLookup.Subject(__instance.Slot);
            if (s == null || !s.CollisionApplied || s.ExemptRoots.Count == 0) return;
            if (!__instance.Enabled || !__instance.Slot.IsActive) return;
            IColliderOwner? owner = Owner(__instance);
            if (owner != null && !owner.ShouldBeActive(__instance)) return;
            if (CullApplier.IsExempt(s, __instance.Slot)) __result = true;
        }
        catch (Exception ex)
        {
            Failsafe.Report(Gate, ex);
        }
    }
}

/// <summary>
/// R2 (SPEC §6.2): skip per-frame update nodes of culled avatars. Groups stay in the engine's persistent update
/// list, so skipping a frame is structurally safe; the hazard is behavioural (logic that runs for everyone).
/// </summary>
[HarmonyPatch(typeof(ProtoFluxNodeGroup), nameof(ProtoFluxNodeGroup.RunNodeUpdates))]
internal static class FluxUpdatesGate
{
    private const string Gate = "FluxUpdates";

    [HarmonyPriority(HarmonyLib.Priority.First)]
    private static bool Prefix(ProtoFluxNodeGroup __instance, out long __state)
    {
        __state = 0L;
        if (Failsafe.IsDisabled(Gate)) return true;
        try
        {
            FluxDriveGate.GroupInfo info = FluxDriveGate.Resolve(__instance);
            SubjectState? s = GateLookup.Subject(info.FirstSlot);
            if (s == null) return true;
            if (s.SkipFluxUpdates && !CullApplier.IsExempt(s, info.FirstSlot!))
            {
                GateStats.FluxUpdates++;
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
        if (__state == 0L) return;
        GateLookup.Stop(GateLookup.Subject(FluxDriveGate.Resolve(__instance).FirstSlot), __state);
    }
}

/// <summary>
/// R3 (SPEC §6.2): <b>drop</b> ProtoFlux events of culled avatars. A group is registered for event dispatch once and
/// removed from the engine's list after each dispatch; it re-registers only when its dispatcher goes from empty to
/// non-empty while <c>_eventRegistered</c> is false. Simply skipping <c>RunNodeEvents</c> would leave the flag set
/// and the group would never be scheduled again (broken even after uncull, with an ever-growing queue). So a skip
/// clears the queued events and resets the flag: the next event re-registers the group normally. Dropped events
/// are not replayed on uncull.
/// </summary>
[HarmonyPatch(typeof(ProtoFluxNodeGroup), nameof(ProtoFluxNodeGroup.RunNodeEvents))]
internal static class FluxEventsGate
{
    private const string Gate = "FluxEvents";

    private static readonly AccessTools.FieldRef<ProtoFluxNodeGroup, bool> EventRegistered =
        AccessTools.FieldRefAccess<ProtoFluxNodeGroup, bool>("_eventRegistered");

    [HarmonyPriority(HarmonyLib.Priority.First)]
    private static bool Prefix(ProtoFluxNodeGroup __instance, out long __state)
    {
        __state = 0L;
        if (Failsafe.IsDisabled(Gate)) return true;
        try
        {
            FluxDriveGate.GroupInfo info = FluxDriveGate.Resolve(__instance);
            SubjectState? s = GateLookup.Subject(info.FirstSlot);
            if (s == null) return true;
            if (s.SkipFluxEvents && !CullApplier.IsExempt(s, info.FirstSlot!))
            {
                __instance.EventDispatcher.ClearEvents();
                EventRegistered(__instance) = false;
                GateStats.FluxEvents++;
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
        if (__state == 0L) return;
        GateLookup.Stop(GateLookup.Subject(FluxDriveGate.Resolve(__instance).FirstSlot), __state);
    }
}
