using System;
using System.Linq;
using System.Text;
using FrooxEngine;
using CrowdControl.Gates;
using CrowdControl.Rating;

namespace CrowdControl;

/// <summary>
/// Plain-text state dump for live verification and debugging. Call through McpLink:
/// <c>call_method target:"type:CrowdControl.Diagnostics" method:"Report"</c>.
/// Reads only; safe to call any time.
/// </summary>
public static class Diagnostics
{
    public static string Report()
    {
        var sb = new StringBuilder();
        Settings s = CrowdControlMod.Current;
        World? world = Engine.Current?.WorldManager?.FocusedWorld;
        sb.AppendLine($"Mode={s.Mode} Enabled={s.Enabled} CullDistance={s.CullDistance} Threshold={(s.UseNumericThreshold ? "score<" + s.PerformanceThresholdScore : s.PerformanceThresholdTier + "+")}");
        if (world != null)
            sb.AppendLine($"World={world.Name} Authority={world.IsAuthority} HostSafety={HostGuard.HostSafetyActive(world)}");

        WorldCullState? state = world != null ? CullManager.StateFor(world) : null;
        if (state == null)
        {
            sb.AppendLine("(no tracked state for the focused world)");
        }
        else
        {
            foreach (SubjectState sub in state.Subjects)
            {
                User u = sub.User;
                sb.Append($"- {u.UserName} [{u.UserID}] {(sub.Culled ? "CULLED" : "visible")} desired={(sub.Desired ? "cull" : "show")} reasons={sub.Reasons}");
                sb.Append($" dist={u.DistanceToLocalUserHead:0.0}m contact={sub.IsContact}");
                sb.Append($" cpu={(sub.CpuMeasured ? sub.CpuMs.ToString("0.000") + "ms" + (sub.CpuStale ? "(stale)" : "") : "n/a")}");
                sb.Append($" held={sub.ExemptRoots.Count} proxy={u.HasProxyAvatar}");
                if (sub.PeekUncull) sb.Append(" PEEKING");
                if (sub.HoldingOnAvatar) sb.Append(" IK-kept(holding)");
                if (sub.AssetsUnloaded) sb.Append($" unloaded={sub.UnloadedProviders.Count}");
                if (sub.CollisionApplied || sub.SkipFluxUpdates || sub.SkipFluxEvents)
                    sb.Append($" risky=[{(sub.CollisionApplied ? "collision " : "")}{(sub.SkipFluxUpdates ? "updates " : "")}{(sub.SkipFluxEvents ? "events" : "")}]");
                sb.AppendLine();
                if (sub.Scan != null) sb.AppendLine($"    rating: scanning ({sub.Scan.Pending.Count} slots queued)");
                RatingResult? r = sub.Rating;
                if (r == null)
                {
                    sb.AppendLine(sub.RatedAvatar == null ? "    rating: no avatar" : "    rating: unrated");
                    continue;
                }
                sb.AppendLine($"    rating: {r.Overall} score={r.Score:0}{(r.Provisional ? " (provisional, " + sub.PendingAssets + " assets pending)" : "")} worst=[{string.Join(",", r.Worst)}]");
                sb.AppendLine("    " + string.Join(" ", r.Values.Select(kv => $"{kv.Key}={Fmt(kv.Value)}({Short(r.Tiers[kv.Key])}{(CategoryInfo.IsTiered(kv.Key) ? "" : "*")})")));
            }
        }
        sb.AppendLine("(* = display only, does not affect the tier)");
        sb.AppendLine($"Skips: Cameras={GateStats.Cameras} Probes={GateStats.ReflectionProbes} IK={GateStats.IK} Bones={GateStats.DynamicBones} FluxDrives={GateStats.FluxDrives} Drivers={GateStats.AvatarDrivers} Sfx={GateStats.AvatarSfx} FluxUpdates={GateStats.FluxUpdates} FluxEvents={GateStats.FluxEvents} PhotoPeeks={GateStats.PhotoPeeks} AssetRefrees={AssetUnloader.Refrees} AssetGivenUp={AssetUnloader.GivenUp}");
        return sb.ToString();
    }

    private static string Fmt(double v) => v >= 100 ? v.ToString("0") : v.ToString("0.###");

    private static string Short(PerfTier t) => t switch
    {
        PerfTier.Excellent => "E",
        PerfTier.Good => "G",
        PerfTier.Medium => "M",
        PerfTier.Poor => "P",
        _ => "VP",
    };
}
