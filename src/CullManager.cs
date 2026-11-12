using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Elements.Core;
using FrooxEngine;
using CrowdControl.Rating;
using Renderite.Shared;

namespace CrowdControl;

/// <summary>
/// Process-wide entry point (SPEC §3). Ticks the focused world once per frame from <see cref="Patches.WorldRefreshPatch"/>.
/// </summary>
internal static class CullManager
{
    private static readonly Dictionary<World, WorldCullState> Worlds = new();
    private static readonly ConditionalWeakTable<User, SubjectState> Subjects = new();

    public static SubjectState? Find(User? user) =>
        user != null && Subjects.TryGetValue(user, out SubjectState? s) ? s : null;

    public static WorldCullState? StateFor(World world) => Worlds.TryGetValue(world, out WorldCullState? s) ? s : null;

    public static SubjectState GetOrCreate(User user) => Subjects.GetValue(user, u => new SubjectState(u));

    public static void OnRefreshBegin(World world)
    {
        if (world.IsDestroyed || world.IsDisposed) return;
        if (world != Engine.Current?.WorldManager?.FocusedWorld) return;
        if (!world.CanMakeSynchronousChanges) return; // never mutate outside the engine's lock

        if (!Worlds.TryGetValue(world, out WorldCullState? state))
        {
            PruneWorlds();
            state = new WorldCullState(world);
            Worlds[world] = state;
        }
        state.Tick();
    }

    public static void OnSettingsChanged(Settings old, Settings now)
    {
        foreach (KeyValuePair<World, WorldCullState> kv in Worlds.ToList())
        {
            World w = kv.Key;
            if (w.IsDestroyed || w.IsDisposed) continue;
            WorldCullState state = kv.Value;
            w.RunSynchronously(() => state.OnSettingsChanged(old, now));
        }
    }

    /// <summary>
    /// Sets or clears a per-user override by editing the config lists (SPEC §13). The facet will use this.
    /// </summary>
    public static void SetOverride(string userId, OverrideKind kind)
    {
        Settings s = CrowdControlMod.Current;
        var show = new HashSet<string>(s.AlwaysShowUsers, StringComparer.OrdinalIgnoreCase);
        var cull = new HashSet<string>(s.AlwaysCullUsers, StringComparer.OrdinalIgnoreCase);
        show.Remove(userId);
        cull.Remove(userId);
        if (kind == OverrideKind.Show) show.Add(userId);
        if (kind == OverrideKind.Cull) cull.Add(userId);
        CrowdControlMod.WriteOverrideLists(string.Join(",", show), string.Join(",", cull));
    }

    private static void PruneWorlds()
    {
        foreach (World w in Worlds.Keys.Where(w => w.IsDestroyed || w.IsDisposed).ToList())
            Worlds.Remove(w);
    }

    /// <summary>Subjects the engine must never cull (invariant I2).</summary>
    public static bool IsNeverCulled(User user) =>
        user.IsRemoved || user.IsLocalUser || user.HeadDevice == HeadOutputDevice.Headless;
}

public enum OverrideKind
{
    None,
    Show,
    Cull,
}

/// <summary>Per-world subject tracking and the cull state machine (SPEC §4, §5).</summary>
internal sealed class WorldCullState
{
    private const double ContactCacheSeconds = 5.0;
    private const double GrabberRefreshSeconds = 2.0;

    private readonly World _world;
    private readonly List<SubjectState> _subjects = new();
    private readonly List<SubjectState> _pending = new();
    private long _tick;

    public WorldCullState(World world) => _world = world;

    public IReadOnlyList<SubjectState> Subjects => _subjects;

    public void Tick()
    {
        _tick++;
        Settings s = CrowdControlMod.Current;
        double now = _world.Time.WorldTime;

        PruneSubjects();
        if (HostGuard.Update(_world))
        {
            // Hosting changed: re-derive Risky gates and the collision flag right away, bypassing the cap (SPEC §7).
            foreach (SubjectState subject in _subjects)
            {
                if (!subject.Culled) continue;
                CullApplier.RefreshGateFlags(subject);
                CullApplier.ApplyFlags(subject);
            }
        }
        RollCpu(s, now);

        if (!s.Active)
        {
            RestoreAll();
            return;
        }

        if (_tick % s.EvalIntervalTicks == 0)
        {
            foreach (User user in _world.AllUsers)
            {
                if (CullManager.IsNeverCulled(user) || user.Root == null) continue;
                SubjectState subject = CullManager.GetOrCreate(user);
                if (!_subjects.Contains(subject))
                {
                    _subjects.Add(subject);
                    subject.DesiredSince = now;
                    if (s.ModeUsesPerformance)
                    {
                        // Unrated users start culled with no dwell (SPEC §4, decision: start culled).
                        subject.Desired = true;
                        subject.DesiredSince = now - s.DwellTime - 1;
                    }
                }
                if (s.ModeUsesPerformance) AvatarRater.Check(subject, s, now);
                Evaluate(subject, s, now);
            }
        }

        if (s.ModeUsesPerformance) AvatarRater.Step(_subjects, s, now);

        // Peek transitions bypass dwell and the cap (SPEC §9); everything else is capped per tick (SPEC §4).
        _pending.Clear();
        foreach (SubjectState subject in _subjects)
        {
            bool peek = subject.Desired && subject.PeekActive(now);
            if (subject.Culled && peek)
            {
                CullApplier.Uncull(subject);
                subject.PeekUncull = true;
                continue;
            }
            if (subject.PeekUncull)
            {
                if (!subject.Desired) subject.PeekUncull = false;   // now genuinely visible
                else if (!peek)
                {
                    subject.PeekUncull = false;                     // trigger + linger over: back to culled
                    CullApplier.Cull(subject);
                }
                continue;
            }
            if (CullDecision.ShouldTransition(subject.Desired, subject.Culled, subject.DesiredSince, now, s.DwellTime))
                _pending.Add(subject);
        }
        int budget = s.MaxTransitionsPerTick;
        foreach (SubjectState subject in _pending)
        {
            if (budget-- <= 0) break;
            if (subject.Desired) CullApplier.Cull(subject);
            else CullApplier.Uncull(subject);
        }

        // Per-tick upkeep: VRAM unload/restore; for culled subjects also the proxy and held-object exemptions.
        foreach (SubjectState subject in _subjects)
        {
            AssetUnloader.Update(subject, s, now);
            if (!subject.Culled) continue;
            CullApplier.EnsureProxy(subject);
            Placeholder.Update(subject);
            if (now - subject.GrabbersRefreshedAt >= GrabberRefreshSeconds)
            {
                subject.Grabbers = subject.User.Root?.GetRegisteredComponents<Grabber>();
                subject.Handlers = subject.User.Root?.GetRegisteredComponents<InteractionHandler>();
                subject.GrabbersRefreshedAt = now;
            }
            CullApplier.UpdateHeldExemptions(subject);
        }
    }

    private void Evaluate(SubjectState subject, Settings s, double now)
    {
        User user = subject.User;
        CullReason reasons = CullReason.None;
        bool desired;
        string? id = user.UserID;

        if (id != null && s.AlwaysShowUsers.Contains(id))
        {
            desired = false;
        }
        else if (id != null && s.AlwaysCullUsers.Contains(id))
        {
            desired = true;
            reasons = CullReason.Override;
        }
        else if (s.ExemptContacts && IsContact(subject, s, now))
        {
            desired = false;
        }
        else
        {
            if (s.ModeUsesDistance)
            {
                float d = user.DistanceToLocalUserHead;
                if (s.ScaleDistanceByUserSize)
                {
                    float scale = user.Root?.GlobalScale ?? 1f;
                    if (scale > 0.0001f) d /= scale;
                }
                subject.DistanceFar = CullDecision.IsFar(subject.DistanceFar, d, s.CullDistance, s.UncullMargin);
                if (subject.DistanceFar) reasons |= CullReason.Distance;
            }
            if (s.ModeUsesPerformance && (subject.Rating == null || s.ExceedsThreshold(subject.Rating)))
                reasons |= CullReason.Performance; // unrated counts as over the threshold
            if (s.CullAfkUsers && !user.IsPresentInWorld) reasons |= CullReason.Afk;
            desired = reasons != CullReason.None;
        }

        if (desired && PeekTriggered(subject, s))
            subject.PeekUntil = Math.Max(subject.PeekUntil, now + s.PeekLingerSeconds);

        subject.Reasons = reasons;
        if (desired != subject.Desired)
        {
            subject.Desired = desired;
            subject.DesiredSince = now;
        }
    }

    /// <summary>Temporary uncull triggers evaluated on the evaluation interval (SPEC §9). Photo is handled in PhotoPeekPatch.</summary>
    private bool PeekTriggered(SubjectState subject, Settings s)
    {
        if (s.UncullWhenCameraLive && InteractiveCameraControl.IsLive) return true;
        UserRoot? them = subject.User.Root;
        if (them == null) return false;
        float3 head = them.HeadPosition;
        if (s.UncullOnReach)
        {
            UserRoot? me = _world.LocalUser?.Root;
            if (me != null)
            {
                float3 hips = them.HipsPosition;
                float r = s.ReachRadius;
                float3 l = me.LeftHandPosition, rr = me.RightHandPosition;
                if (MathX.Distance(l, head) <= r || MathX.Distance(l, hips) <= r ||
                    MathX.Distance(rr, head) <= r || MathX.Distance(rr, hips) <= r) return true;
            }
        }
        if (s.UncullOnLook)
        {
            float3 eye = _world.LocalUserViewPosition;
            float3 toThem = head - eye;
            float dist = toThem.Magnitude;
            if (dist <= s.LookDistance && dist > 0.0001f)
            {
                float3 forward = _world.LocalUserViewRotation * float3.Forward;
                float cos = MathX.Dot(forward, toThem / dist);
                if (cos >= MathX.Cos(s.LookAngle * MathX.Deg2Rad)) return true;
            }
        }
        return false;
    }

    /// <summary>Shows every culled subject now and for <paramref name="seconds"/> (photo trigger).</summary>
    public bool PeekAll(double seconds)
    {
        double now = _world.Time.WorldTime;
        bool any = false;
        foreach (SubjectState subject in _subjects)
        {
            if (!subject.Desired) continue;
            subject.PeekUntil = Math.Max(subject.PeekUntil, now + seconds);
            if (subject.Culled && _world.CanMakeSynchronousChanges)
            {
                CullApplier.Uncull(subject);
                subject.PeekUncull = true;
            }
            any = true;
        }
        return any;
    }

    private double _lastCpuRoll = double.NaN;

    /// <summary>
    /// CpuMeter (SPEC §8.3): fold last frame's gate timings into a moving average per subject. Only visible frames
    /// count; while culled the last value is kept (and reported as stale).
    /// </summary>
    private void RollCpu(Settings s, double now)
    {
        double dt = double.IsNaN(_lastCpuRoll) ? 0 : now - _lastCpuRoll;
        _lastCpuRoll = now;
        double alpha = s.CpuWindowSeconds > 0 ? Math.Min(1.0, dt / s.CpuWindowSeconds) : 1.0;
        double ticksToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        foreach (SubjectState subject in _subjects)
        {
            long ticks = subject.CpuTicksThisFrame;
            subject.CpuTicksThisFrame = 0;
            if (subject.Culled || dt <= 0) continue;
            double ms = ticks * ticksToMs;
            if (!subject.CpuMeasured)
            {
                subject.CpuMs = ms;
                subject.CpuMeasured = true;
            }
            else
            {
                subject.CpuMs += (ms - subject.CpuMs) * alpha;
            }
        }
    }

    private static bool IsContact(SubjectState subject, Settings s, double now)
    {
        if (now - subject.ContactCheckedAt < ContactCacheSeconds) return subject.IsContact;
        subject.ContactCheckedAt = now;
        string? id = subject.User.UserID;
        try
        {
            subject.IsContact = id != null && Engine.Current.Cloud.Contacts.IsContact(id, s.ExemptContactsMutualOnly);
        }
        catch (Exception ex)
        {
            Failsafe.Report("Contacts", ex);
            subject.IsContact = false;
        }
        return subject.IsContact;
    }

    private void PruneSubjects()
    {
        for (int i = _subjects.Count - 1; i >= 0; i--)
        {
            SubjectState subject = _subjects[i];
            if (subject.User.IsRemoved || subject.User.World != _world)
            {
                CullApplier.ForgetRemovedSubject(subject);
                _subjects.RemoveAt(i);
            }
        }
    }

    /// <summary>Immediately shows everyone, bypassing dwell and the transition cap (invariant I5).</summary>
    public void RestoreAll()
    {
        foreach (SubjectState subject in _subjects)
        {
            subject.Desired = false;
            if (subject.Culled) CullApplier.Uncull(subject);
        }
    }

    public void OnSettingsChanged(Settings old, Settings now)
    {
        if (!now.Active)
        {
            RestoreAll();
            return;
        }
        // Voice / SFX toggles: re-apply flags and re-evaluate audio outputs of culled subjects.
        if (old.MuteVoice != now.MuteVoice || old.MuteAvatarSfx != now.MuteAvatarSfx)
        {
            foreach (SubjectState subject in _subjects)
            {
                if (!subject.Culled) continue;
                CullApplier.ApplyFlags(subject);
                CullApplier.MarkAudioDirty(subject.User.Root?.Slot);
            }
        }
        if (old.PlaceholderDiffers(now))
            foreach (SubjectState subject in _subjects)
                if (subject.Culled)
                {
                    Placeholder.Remove(subject);
                    Placeholder.Ensure(subject);
                }
        if (old.CullCollision != now.CullCollision)
            foreach (SubjectState subject in _subjects)
                if (subject.Culled) CullApplier.ApplyFlags(subject);
        // Gate settings: recompute the bools; cameras/probes need re-evaluating if their setting changed.
        bool renderGatesChanged = old.CullCameras != now.CullCameras || old.CullReflectionProbes != now.CullReflectionProbes;
        foreach (SubjectState subject in _subjects)
        {
            if (!subject.Culled) continue;
            CullApplier.RefreshGateFlags(subject);
            if (renderGatesChanged) CullApplier.MarkRenderGatesDirty(subject.User.Root?.Slot);
        }
        // Rating bands / threshold: recompute ratings from cached static values (no rescan needed).
        foreach (SubjectState subject in _subjects)
            if (subject.StaticValues != null)
                AvatarRater.Recompute(subject, now, subject.Rating?.Provisional ?? false);
        // Contact settings changed: drop the cache.
        if (old.ExemptContacts != now.ExemptContacts || old.ExemptContactsMutualOnly != now.ExemptContactsMutualOnly)
            foreach (SubjectState subject in _subjects)
                subject.ContactCheckedAt = double.NegativeInfinity;
    }
}
