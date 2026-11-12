using System;
using System.Reflection;
using Elements.Core;
using FrooxEngine;
using CrowdControl.Gates;
using HarmonyLib;

namespace CrowdControl.Patches;

/// <summary>
/// "Show everyone when I take a photo" (SPEC §9). <c>TakePhoto</c> issues the render asynchronously, but culled
/// avatars that are unculled in the same frame still need their renderables reallocated and their pose updated. So
/// the first call unculls every culled subject immediately (peek for <c>PhotoPeekSeconds</c>), skips the original,
/// and re-invokes it a few frames later with the same arguments. Capture position/preview are read at that later
/// call, a ~50 ms shift. Only the local user's own capture goes through here.
/// </summary>
[HarmonyPatch(typeof(MediaCaptureManager), "TakePhoto")]
internal static class PhotoPeekPatch
{
    private const string Gate = "PhotoPeek";
    private const int DelayFrames = 3;

    private static readonly MethodInfo? TakePhoto = AccessTools.Method(typeof(MediaCaptureManager), "TakePhoto");
    [ThreadStatic] private static bool _reentry;

    private static bool Prefix(MediaCaptureManager __instance, Slot rootSpace, int2 resolution, bool addTemporaryHolder)
    {
        if (_reentry || Failsafe.IsDisabled(Gate) || TakePhoto == null) return true;
        try
        {
            Settings s = CrowdControlMod.Current;
            if (!s.Active || !s.UncullOnPhoto) return true;
            WorldCullState? state = CullManager.StateFor(__instance.World);
            if (state == null || !state.PeekAll(s.PhotoPeekSeconds)) return true;

            GateStats.PhotoPeeks++;
            __instance.RunInUpdates(DelayFrames, () =>
            {
                if (__instance.IsRemoved) return;
                _reentry = true;
                try
                {
                    TakePhoto.Invoke(__instance, new object[] { rootSpace, resolution, addTemporaryHolder });
                }
                catch (Exception ex)
                {
                    Failsafe.Report(Gate, ex);
                }
                finally
                {
                    _reentry = false;
                }
            });
            return false;
        }
        catch (Exception ex)
        {
            Failsafe.Report(Gate, ex);
            return true; // take the photo normally
        }
    }
}
