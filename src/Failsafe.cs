using System;
using System.Collections.Generic;

namespace CrowdControl;

/// <summary>
/// Invariant I4 (fail open): a gate that throws runs the original engine code. The first exception per gate is
/// logged; after <see cref="MaxFailures"/> the gate disables itself for the session.
/// </summary>
internal static class Failsafe
{
    public const int MaxFailures = 10;

    private static readonly Dictionary<string, int> Failures = new();
    private static readonly HashSet<string> Disabled = new();

    public static bool IsDisabled(string gate) => Disabled.Contains(gate);

    public static void Report(string gate, Exception ex)
    {
        Failures.TryGetValue(gate, out int n);
        n++;
        Failures[gate] = n;
        if (n == 1)
            CrowdControlMod.LogError($"[{gate}] failed, running engine default instead: {ex}");
        if (n >= MaxFailures && Disabled.Add(gate))
            CrowdControlMod.LogError($"[{gate}] failed {n} times and is disabled for this session.");
    }
}
