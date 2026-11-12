using System.Runtime.CompilerServices;
using FrooxEngine;

namespace CrowdControl;

/// <summary>
/// Host safety (SPEC §7, invariant I3). Risky gates (collision, ProtoFlux updates/events; added in M4) may only run
/// in worlds where the local user is not the authority. Evaluated per world, every manager tick.
/// </summary>
internal static class HostGuard
{
    private sealed class Box { public bool Active; }

    private static readonly ConditionalWeakTable<World, Box> State = new();

    public static bool AllowRisky(World world) => !world.IsAuthority;

    /// <summary>True when host safety is overriding the user's Risky settings in this world.</summary>
    public static bool HostSafetyActive(World world) => State.TryGetValue(world, out Box? b) && b.Active;

    /// <summary>Called each tick. Returns true if the state changed this tick.</summary>
    public static bool Update(World world)
    {
        Box box = State.GetOrCreateValue(world);
        bool active = world.IsAuthority;
        if (active == box.Active) return false;
        box.Active = active;
        if (active)
            CrowdControlMod.Log($"Host safety: risky culling disabled in {world.Name}");
        return true;
    }
}
