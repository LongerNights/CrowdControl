using System.Collections.Generic;
using FrooxEngine;

namespace CrowdControl;

public enum CullState
{
    Visible,
    Culled,
}

[System.Flags]
public enum CullReason
{
    None = 0,
    Distance = 1,
    Performance = 2,
    Afk = 4,
    Override = 8,
}

/// <summary>Per remote user state (SPEC §4). Only touched from the update thread.</summary>
internal sealed class SubjectState
{
    public readonly User User;

    public SubjectState(User user) => User = user;

    // ---- Engine block values, captured in the UpdateBlocking postfix (SPEC §6.1 S1) ----
    public bool EngineKnown;
    public bool EngineRender;
    public bool EngineAudio;
    public bool EngineCollision;

    /// <summary>The engine itself wants a proxy avatar (user is avatar-blocked).</summary>
    public bool EngineAvatarBlocked => EngineRender && !EngineAudio;

    // ---- Decision ----
    public bool Desired;
    public double DesiredSince;
    public CullReason Reasons;
    public bool DistanceFar; // hysteresis latch
    public CullState Effective = CullState.Visible;
    public bool Culled => Effective == CullState.Culled;

    // ---- Gate flags: precomputed each change so gates only read a bool (SPEC §3) ----
    public bool HideCameras;
    public bool HideProbes;
    public bool SkipIK;
    public bool SkipBones;
    public bool SkipFluxDrives;
    public bool SkipDrivers;
    public bool SkipFluxUpdates;   // Risky R2
    public bool SkipFluxEvents;    // Risky R3
    public bool CollisionApplied;  // Risky R1: we blocked collision beyond the engine's own value

    // ---- Temporary uncull (SPEC §9) ----
    public double PeekUntil = double.NegativeInfinity;
    public bool PeekUncull;        // currently visible because of a peek, while still desired culled
    public bool PeekActive(double now) => now < PeekUntil;

    // ---- Measured CPU (SPEC §8.3) ----
    public long CpuTicksThisFrame;
    public double CpuMs;          // moving average, ms per frame, while visible
    public bool CpuMeasured;      // at least one visible frame measured
    public bool CpuStale => Culled && CpuMeasured;

    // ---- Performance rating (SPEC §8) ----
    public Slot? RatedAvatar;
    public Rating.AvatarRater.Scan? Scan;
    public Dictionary<Rating.Category, double>? StaticValues;
    public Rating.RatingResult? Rating;
    public double AvatarFirstSeenAt;
    public double LastScanFinishedAt = double.NegativeInfinity;
    public int PendingAssets;
    public bool Rated => Rating != null;

    // ---- Placeholder ----
    public PlaceholderStyle? BuiltStyle;
    public Slot? TailRoot;
    public readonly List<System.Action<Elements.Core.colorX>> Tintables = new();
    public Elements.Core.colorX Tint;

    // ---- Contact cache ----
    public bool IsContact;
    public double ContactCheckedAt = double.NegativeInfinity;

    // ---- Grabbers and held-object exemption (SPEC §6.4) ----
    public List<Grabber>? Grabbers;
    public List<InteractionHandler>? Handlers; // for equipped tools (ToolHolder / ActiveTool)
    public double GrabbersRefreshedAt = double.NegativeInfinity;
    public readonly List<Slot> LastHeld = new();
    public readonly List<Slot> ExemptRoots = new();
    public readonly List<IRenderable> UnblockedRenderables = new();
    /// <summary>
    /// Something is held on a grabber inside the avatar (avatar hand grabbers sit on IK-driven hand bones). IK must
    /// keep running then, or the held item freezes where the hand was.
    /// </summary>
    public bool HoldingOnAvatar;

    // ---- Experimental VRAM unload (SPEC §10) ----
    public double CulledSince;
    public bool AssetsUnloaded;
    public double UnloadCheckedAt;
    public Slot? UnloadedAvatar;
    public readonly Dictionary<IAssetProvider, int> ReloadCounts = new();
    public readonly List<IAssetProvider> UnloadedProviders = new();
}
