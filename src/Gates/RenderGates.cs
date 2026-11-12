using System;
using FrooxEngine;
using HarmonyLib;
using Renderite.Shared;

namespace CrowdControl.Gates;

/// <summary>
/// S2 (SPEC §6.1): cameras aren't covered by the engine's block flag. <c>CamerasManager.FillState</c> builds the
/// state sent to the renderer (<c>state.enabled = camera.Enabled &amp;&amp; camera.Slot.IsActive</c>); for a culled
/// subject we send <c>enabled = false</c>. Local only: the synced <c>Enabled</c> field is untouched.
/// </summary>
[HarmonyPatch(typeof(CamerasManager), "FillState")]
internal static class CameraGate
{
    private const string Gate = "Cameras";

    private static void Postfix(ref CameraState state, Camera camera)
    {
        if (!state.enabled || Failsafe.IsDisabled(Gate)) return;
        try
        {
            if (camera.Slot.IsLocalElement) return;
            SubjectState? s = GateLookup.Subject(camera.Slot);
            if (s != null && s.HideCameras) { state.enabled = false; GateStats.Cameras++; }
        }
        catch (Exception ex)
        {
            Failsafe.Report(Gate, ex);
        }
    }
}

/// <summary>
/// S3 (SPEC §6.1): <c>ReflectionProbeState</c> has no enabled field, so a culled subject's probes report
/// <c>IsRenderable = false</c>, which makes the engine deallocate their renderable (RenderableComponent.OnChanges).
/// </summary>
[HarmonyPatch(typeof(RenderableComponent), nameof(RenderableComponent.IsRenderable), MethodType.Getter)]
internal static class ReflectionProbeGate
{
    private const string Gate = "ReflectionProbes";

    private static void Postfix(RenderableComponent __instance, ref bool __result)
    {
        if (!__result || __instance is not ReflectionProbe || Failsafe.IsDisabled(Gate)) return;
        try
        {
            if (__instance.Slot.IsLocalElement) return;
            SubjectState? s = GateLookup.Subject(__instance.Slot);
            if (s != null && s.HideProbes) { __result = false; GateStats.ReflectionProbes++; }
        }
        catch (Exception ex)
        {
            Failsafe.Report(Gate, ex);
        }
    }
}
