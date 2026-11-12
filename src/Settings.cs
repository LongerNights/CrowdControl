using System;
using System.Collections.Generic;

namespace CrowdControl;

public enum CullMode
{
    Off,
    Distance,
    Performance,
    DistanceOrPerformance,
}

/// <summary>
/// Immutable snapshot of the mod configuration. Rebuilt whenever a config value changes, so hot paths read plain
/// fields instead of going through ModConfiguration lookups (SPEC §3, §11).
/// </summary>
public sealed class Settings
{
    public bool Enabled = true;
    public CullMode Mode = CullMode.Off;

    public float CullDistance = 15f;
    public float UncullMargin = 2f;
    public bool ScaleDistanceByUserSize;
    public float DwellTime = 1f;

    public bool ExemptContacts = true;
    public bool ExemptContactsMutualOnly = true;
    public bool CullAfkUsers;

    public HashSet<string> AlwaysShowUsers = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> AlwaysCullUsers = new(StringComparer.OrdinalIgnoreCase);

    public bool MuteAvatarSfx = true;
    public bool MuteVoice;

    // Safe gates (SPEC §6.1 S2-S8)
    public bool CullCameras = true;
    public bool CullReflectionProbes = true;
    public bool SkipIK = true;
    public bool SkipDynamicBones = true;
    public bool SkipFluxDrives = true;
    public bool SkipAvatarDrivers = true;

    public float CpuWindowSeconds = 10f;

    // Risky gates (SPEC §6.2) - always disabled in worlds the local user hosts (§7)
    public bool CullCollision;
    public bool SkipFluxUpdates;
    public bool SkipFluxEvents;

    // Temporary uncull triggers (SPEC §9)
    public bool UncullOnReach;
    public float ReachRadius = 0.5f;
    public bool UncullWhenCameraLive;
    public bool UncullOnPhoto;
    public float PhotoPeekSeconds = 2f;
    public bool UncullOnLook;
    public float LookDistance = 3f;
    public float LookAngle = 20f;
    public float PeekLingerSeconds = 1f;

    // Placeholder (SPEC §6.3)
    public PlaceholderStyle PlaceholderStyle = PlaceholderStyle.Crystal;
    public PlaceholderColorMode PlaceholderColorMode = PlaceholderColorMode.PerUser;
    public Elements.Core.colorX PlaceholderColor = new(0.78f, 0.7f, 1f, 1f);
    public PlaceholderSpecies PlaceholderSpecies = PlaceholderSpecies.Random;
    public bool PlaceholderAnimation = true;

    public bool PlaceholderDiffers(Settings o) =>
        PlaceholderStyle != o.PlaceholderStyle || PlaceholderSpecies != o.PlaceholderSpecies || PlaceholderAnimation != o.PlaceholderAnimation;

    // Experimental (SPEC §10)
    public bool ExperimentalUnloadAssets;
    public float UnloadAfterSeconds = 60f;

    // Performance rating (SPEC §8.4)
    public Rating.PerfTier PerformanceThresholdTier = Rating.PerfTier.Poor;
    public bool UseNumericThreshold;
    public int PerformanceThresholdScore = 40;
    public Dictionary<Rating.Category, Rating.Bands> Bands = DefaultBands();
    public int ScanComponentsPerTick = 500;
    public float RatingAssetTimeout = 30f;

    public static Dictionary<Rating.Category, Rating.Bands> DefaultBands()
    {
        var d = new Dictionary<Rating.Category, Rating.Bands>();
        foreach (var kv in Rating.Bands.Defaults) d[kv.Key] = Rating.Bands.ParseOrDefault(kv.Key, kv.Value);
        return d;
    }

    /// <summary>True when a rated subject is at or worse than the threshold.</summary>
    public bool ExceedsThreshold(Rating.RatingResult r) =>
        UseNumericThreshold ? r.Score < PerformanceThresholdScore : r.Overall >= PerformanceThresholdTier;

    public int MaxTransitionsPerTick = 2;
    public int EvalIntervalTicks = 10;

    public bool ModeUsesDistance => Mode is CullMode.Distance or CullMode.DistanceOrPerformance;
    public bool ModeUsesPerformance => Mode is CullMode.Performance or CullMode.DistanceOrPerformance;

    /// <summary>True when culling can be in effect at all.</summary>
    public bool Active => Enabled && Mode != CullMode.Off;

    public static HashSet<string> ParseUserList(string? raw)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return set;
        foreach (string part in raw!.Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            set.Add(part.Trim());
        return set;
    }
}
