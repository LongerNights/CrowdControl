using System.Diagnostics;
using System.Runtime.CompilerServices;
using FrooxEngine;

namespace CrowdControl.Gates;

/// <summary>Hot-path helpers shared by every gate: resolve a component to its tracked subject, and CPU timing.</summary>
internal static class GateLookup
{
    /// <summary>The tracked remote subject owning this slot, or null (local user, world objects, local slots).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SubjectState? Subject(Slot? slot)
    {
        if (slot == null || slot.IsLocalElement) return null; // local slots (e.g. placeholders) are never gated (I2)
        User? user = slot.ActiveUser;
        if (user == null || user.IsLocalUser) return null;
        return CullManager.Find(user);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Start(SubjectState? s) => s != null ? Stopwatch.GetTimestamp() : 0L;

    /// <summary>Adds elapsed time to the subject's per-frame CPU counter (SPEC §8.3).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Stop(SubjectState? s, long start)
    {
        if (s != null && start != 0L) s.CpuTicksThisFrame += Stopwatch.GetTimestamp() - start;
    }
}
