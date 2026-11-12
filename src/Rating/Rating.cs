using System;
using System.Collections.Generic;
using System.Globalization;

namespace CrowdControl.Rating;

public enum PerfTier
{
    Excellent = 0,
    Good = 1,
    Medium = 2,
    Poor = 3,
    VeryPoor = 4,
}

/// <summary>Rating categories (SPEC §8.2/8.3). Order is display order.</summary>
public enum Category
{
    Triangles,
    DrawCalls,
    SkinnedMeshes,
    Bones,
    Blendshapes,
    TextureMemoryMB,
    ProtoFluxNodes,
    DynamicBoneBones,
    Lights,
    ParticleSystems,
    Cameras,
    AudioSources,
    MeasuredCpuMs,
}

/// <summary>
/// Upper bounds for Excellent / Good / Medium / Poor (anything above Poor is Very Poor). Stored in config as
/// "a,b,c,d" so they can be calibrated without a rebuild (SPEC §8.4).
/// </summary>
public readonly struct Bands
{
    public readonly double Excellent, Good, Medium, Poor;

    public Bands(double e, double g, double m, double p)
    {
        Excellent = e; Good = g; Medium = m; Poor = p;
    }

    public static readonly IReadOnlyDictionary<Category, string> Defaults = new Dictionary<Category, string>
    {
        // Calibrated 2026-11-11 against 22 real Resonite avatars in two busy sessions (SPEC §8.4).
        [Category.Triangles] = "50000,100000,175000,300000",
        [Category.DrawCalls] = "16,32,48,80",
        [Category.SkinnedMeshes] = "3,6,12,20",
        [Category.Bones] = "100,200,300,500",
        [Category.Blendshapes] = "100,200,400,800",
        [Category.TextureMemoryMB] = "75,150,300,500",
        [Category.ProtoFluxNodes] = "500,1000,2000,4000",
        [Category.DynamicBoneBones] = "32,64,128,256",
        [Category.Lights] = "0,1,2,4",
        [Category.ParticleSystems] = "1,3,6,12",
        [Category.Cameras] = "0,0,1,2",
        [Category.AudioSources] = "4,8,16,32",
        [Category.MeasuredCpuMs] = "0.15,0.3,0.6,1.2",
    };

    public static bool TryParse(string? s, out Bands bands)
    {
        bands = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        string[] parts = s!.Split(',');
        if (parts.Length != 4) return false;
        var v = new double[4];
        for (int i = 0; i < 4; i++)
            if (!double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || v[i] < 0) return false;
        for (int i = 1; i < 4; i++)
            if (v[i] < v[i - 1]) return false;
        bands = new Bands(v[0], v[1], v[2], v[3]);
        return true;
    }

    public static Bands ParseOrDefault(Category c, string? s)
    {
        if (TryParse(s, out Bands b)) return b;
        TryParse(Defaults[c], out b);
        return b;
    }

    /// <summary>Tier: the first band the value fits.</summary>
    public PerfTier TierOf(double v)
    {
        if (v <= Excellent) return PerfTier.Excellent;
        if (v <= Good) return PerfTier.Good;
        if (v <= Medium) return PerfTier.Medium;
        if (v <= Poor) return PerfTier.Poor;
        return PerfTier.VeryPoor;
    }

    /// <summary>
    /// Score 0-100 (higher is better), piecewise-linear within the value's tier: Excellent 100-80, Good 80-60,
    /// Medium 60-40, Poor 40-20, Very Poor 20-0 tapering to 0 at 2× the Poor bound. Consistent with
    /// <see cref="TierOf"/> by construction.
    /// </summary>
    public double ScoreOf(double v)
    {
        double veryPoorEnd = Math.Max(Poor * 2, Poor + 1);
        double[] b = { 0, Excellent, Good, Medium, Poor, veryPoorEnd };
        int tier = (int)TierOf(v);
        double lo = b[tier], hi = b[tier + 1];
        double top = 100 - 20 * tier;
        if (hi <= lo) return top;
        double t = Math.Clamp((v - lo) / (hi - lo), 0, 1);
        return Math.Clamp(top - 20 * t, 0, 100);
    }
}

public static class CategoryInfo
{
    /// <summary>
    /// Display-only categories are shown in the breakdown but never set the tier or score: idle audio outputs cost
    /// almost nothing, and ProtoFlux node count double-counts what measured CPU already captures (decision 2026-11-11).
    /// </summary>
    public static bool IsTiered(Category c) => c is not (Category.AudioSources or Category.ProtoFluxNodes);
}

/// <summary>One finished rating (SPEC §8.4).</summary>
public sealed class RatingResult
{
    public readonly Dictionary<Category, double> Values = new();
    public readonly Dictionary<Category, PerfTier> Tiers = new();
    public readonly Dictionary<Category, double> Scores = new();
    public PerfTier Overall;
    public double Score = 100;
    public readonly List<Category> Worst = new();
    public bool Provisional;

    /// <summary>Overall = worst category; score = minimum category score.</summary>
    public static RatingResult Compute(IReadOnlyDictionary<Category, double> values, Func<Category, Bands> bands, bool provisional)
    {
        var r = new RatingResult { Provisional = provisional, Overall = PerfTier.Excellent, Score = 100 };
        foreach (KeyValuePair<Category, double> kv in values)
        {
            Bands b = bands(kv.Key);
            PerfTier tier = b.TierOf(kv.Value);
            double score = b.ScoreOf(kv.Value);
            r.Values[kv.Key] = kv.Value;
            r.Tiers[kv.Key] = tier;
            r.Scores[kv.Key] = score;
            if (!CategoryInfo.IsTiered(kv.Key)) continue;
            if (tier > r.Overall) r.Overall = tier;
            if (score < r.Score) r.Score = score;
        }
        foreach (KeyValuePair<Category, PerfTier> kv in r.Tiers)
            if (kv.Value == r.Overall && r.Overall != PerfTier.Excellent && CategoryInfo.IsTiered(kv.Key)) r.Worst.Add(kv.Key);
        return r;
    }
}
