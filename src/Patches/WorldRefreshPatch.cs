using System;
using System.Runtime.CompilerServices;
using FrooxEngine;
using HarmonyLib;

namespace CrowdControl.Patches;

/// <summary>
/// Manager tick, once per world frame. RefreshBegin itself runs while the data model is locked, so modifying slots
/// or components there throws ("Modifications from a non-locking thread are disallowed"). The tick is therefore
/// queued with <see cref="World.RunSynchronously"/>, which runs it right after RefreshBegin with the engine's locks
/// held: the same path the engine uses to apply blocking (<c>User.OnBlockingChanged</c>).
/// </summary>
[HarmonyPatch(typeof(World), "RefreshStep")]
internal static class WorldRefreshPatch
{
    private const string Gate = "Tick";

    private sealed class Flag { public bool Queued; }

    private static readonly ConditionalWeakTable<World, Flag> Queued = new();

    private static void Prefix(World __instance)
    {
        if (__instance.Stage != World.RefreshStage.RefreshBegin || Failsafe.IsDisabled(Gate)) return;
        try
        {
            Flag flag = Queued.GetOrCreateValue(__instance);
            if (flag.Queued) return; // previous frame's tick hasn't run yet (world not running): don't pile up
            flag.Queued = true;
            World world = __instance;
            world.RunSynchronously(() =>
            {
                flag.Queued = false;
                try
                {
                    CullManager.OnRefreshBegin(world);
                }
                catch (Exception ex)
                {
                    Failsafe.Report(Gate, ex);
                }
            });
        }
        catch (Exception ex)
        {
            Failsafe.Report(Gate, ex);
        }
    }
}
