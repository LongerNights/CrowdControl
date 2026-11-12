using System;
using FrooxEngine;
using HarmonyLib;

namespace CrowdControl.Patches;

/// <summary>
/// S9 (SPEC §6.1): mute non-voice audio under a culled user. Voice is any output whose source is a stream owned by
/// that user (the voice assigner wires the user's voice stream into the avatar's output). Outputs under held
/// world objects are exempt (§6.4). Voice muting itself (S10) goes through the engine audio flag instead.
/// </summary>
[HarmonyPatch(typeof(AudioOutput), nameof(AudioOutput.ShouldBeEnabled), MethodType.Getter)]
internal static class AudioOutputPatch
{
    private const string Gate = "AvatarSfx";

    private static void Postfix(AudioOutput __instance, ref bool __result)
    {
        if (!__result || Failsafe.IsDisabled(Gate)) return;
        try
        {
            Settings settings = CrowdControlMod.Current;
            if (!settings.MuteAvatarSfx) return;
            Slot slot = __instance.Slot;
            if (slot == null || slot.IsLocalElement) return;
            User? user = slot.ActiveUser;
            if (user == null || user.IsLocalUser) return;
            SubjectState? s = CullManager.Find(user);
            if (s == null || !s.Culled) return;
            if (__instance.Source.Target is Stream stream && stream.User == user) return; // voice
            if (CullApplier.IsExempt(s, slot)) return;
            __result = false;
            Gates.GateStats.AvatarSfx++;
        }
        catch (Exception ex)
        {
            Failsafe.Report(Gate, ex);
        }
    }
}
