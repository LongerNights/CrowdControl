using System;
using System.Collections.Generic;
using System.Reflection;
using FrooxEngine;
using FrooxEngine.CommonAvatar;
using HarmonyLib;
using Renderite.Shared;

namespace CrowdControl;

/// <summary>
/// Applies and removes a cull (SPEC §6.1 S1/S9/S10, §6.3, §6.4, §6.5). Never writes synced state (I1): the block
/// flags, <c>RenderingLocallyUnblocked</c> and the proxy slots are all local-only.
/// </summary>
internal static class CullApplier
{
    private static readonly Action<User, bool> SetRender = Setter("IsRenderingLocallyBlocked");
    private static readonly Action<User, bool> SetAudio = Setter("IsAudioLocallyBlocked");
    private static readonly Action<User, bool> SetCollision = Setter("IsCollisionLocallyBlocked");

    private static readonly List<Slot> HeldBuffer = new();
    private static readonly AccessTools.FieldRef<Grabber, SyncRef<Slot>> HolderField =
        AccessTools.FieldRefAccess<Grabber, SyncRef<Slot>>("_holderSlot");

    private static Action<User, bool> Setter(string property)
    {
        MethodInfo m = AccessTools.PropertySetter(typeof(User), property)
            ?? throw new MissingMethodException(nameof(User), "set_" + property);
        return (Action<User, bool>)Delegate.CreateDelegate(typeof(Action<User, bool>), m);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Cull / uncull
    // ---------------------------------------------------------------------------------------------------------------

    public static void Cull(SubjectState s)
    {
        try
        {
            CaptureEngineValuesIfUnknown(s);
            s.Effective = CullState.Culled;
            s.CulledSince = s.User.World.Time.WorldTime;
            RefreshGateFlags(s); // before the dirty pass, so camera/probe re-evaluation sees them
            if (ApplyFlagsNoDirty(s)) MarkSubtreeDirty(s.User);
            else if (s.HideCameras || s.HideProbes) MarkRenderGatesDirty(s.User.Root?.Slot);
            EnsureProxy(s);
            UpdateHeldExemptions(s);
        }
        catch (Exception ex)
        {
            Failsafe.Report("Cull", ex);
            SafeUncull(s);
        }
    }

    public static void Uncull(SubjectState s)
    {
        try
        {
            s.Effective = CullState.Visible;
            if (s.AssetsUnloaded) AssetUnloader.Restore(s);
            bool hadRenderGates = s.HideCameras || s.HideProbes;
            RefreshGateFlags(s);
            ClearExemptions(s);
            if (!ApplyFlagsNoDirty(s))
            {
                // Flags unchanged (e.g. engine avatar block keeps rendering off): cameras/probes still need re-evaluating.
                if (hadRenderGates) MarkRenderGatesDirty(s.User.Root?.Slot);
            }
            else
            {
                MarkSubtreeDirty(s.User);
            }
            RemoveProxy(s);
        }
        catch (Exception ex)
        {
            Failsafe.Report("Uncull", ex);
        }
    }

    private static void SafeUncull(SubjectState s)
    {
        try { Uncull(s); } catch { /* already reported */ }
    }

    /// <summary>The user left or changed world: undo exemptions on objects that still exist.</summary>
    public static void ForgetRemovedSubject(SubjectState s)
    {
        try
        {
            ClearExemptions(s);
            AssetUnloader.Forget(s);
            s.Effective = CullState.Visible;
        }
        catch (Exception ex)
        {
            Failsafe.Report("Forget", ex);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Block flags (S1, S10)
    // ---------------------------------------------------------------------------------------------------------------

    private static void CaptureEngineValuesIfUnknown(SubjectState s)
    {
        if (s.EngineKnown) return;
        // We haven't modified this user's flags yet, so the current values are the engine's.
        User u = s.User;
        s.EngineRender = u.IsRenderingLocallyBlocked;
        s.EngineAudio = u.IsAudioLocallyBlocked;
        s.EngineCollision = u.IsCollisionLocallyBlocked;
        s.EngineKnown = true;
    }

    public static (bool render, bool audio, bool collision) Wanted(SubjectState s)
    {
        Settings settings = CrowdControlMod.Current;
        bool culled = s.Culled;
        bool cullCollision = culled && settings.CullCollision && HostGuard.AllowRisky(s.User.World); // R1, host safety
        s.CollisionApplied = cullCollision && !s.EngineCollision;
        return (
            s.EngineRender || culled,
            s.EngineAudio || (culled && settings.MuteVoice),
            s.EngineCollision || cullCollision);
    }

    /// <summary>Sets flags to engine ∨ ours; marks the user subtree dirty if anything changed.</summary>
    public static void ApplyFlags(SubjectState s)
    {
        if (ApplyFlagsNoDirty(s)) MarkSubtreeDirty(s.User);
    }

    /// <summary>Sets flags to engine ∨ ours. Returns true if any flag changed.</summary>
    public static bool ApplyFlagsNoDirty(SubjectState s)
    {
        CaptureEngineValuesIfUnknown(s);
        User u = s.User;
        (bool r, bool a, bool c) = Wanted(s);
        bool changed = false;
        if (u.IsRenderingLocallyBlocked != r) { SetRender(u, r); changed = true; }
        if (u.IsAudioLocallyBlocked != a) { SetAudio(u, a); changed = true; }
        if (u.IsCollisionLocallyBlocked != c) { SetCollision(u, c); changed = true; }
        return changed;
    }

    /// <summary>Same call the engine makes in <c>User.UpdateBlocking</c> after a flag change.</summary>
    public static void MarkSubtreeDirty(User u)
    {
        u.Root?.Slot?.ForeachComponentInChildren((Component c) => c.MarkChangeDirty());
    }

    public static void MarkAudioDirty(Slot? root)
    {
        root?.ForeachComponentInChildren((AudioOutput a) => a.MarkChangeDirty());
    }

    public static void MarkRenderGatesDirty(Slot? root)
    {
        root?.ForeachComponentInChildren((Camera c) => c.MarkChangeDirty());
        root?.ForeachComponentInChildren((ReflectionProbe p) => p.MarkChangeDirty());
    }

    /// <summary>Recomputes the per-gate bools from the cull state and settings (SPEC §3).</summary>
    public static void RefreshGateFlags(SubjectState s)
    {
        Settings settings = CrowdControlMod.Current;
        bool c = s.Culled;
        s.HideCameras = c && settings.CullCameras;
        s.HideProbes = c && settings.CullReflectionProbes;
        s.SkipIK = c && settings.SkipIK;
        s.SkipBones = c && settings.SkipDynamicBones;
        s.SkipFluxDrives = c && settings.SkipFluxDrives;
        s.SkipDrivers = c && settings.SkipAvatarDrivers;
        bool risky = c && HostGuard.AllowRisky(s.User.World); // host safety (SPEC §7, I3)
        s.SkipFluxUpdates = risky && settings.SkipFluxUpdates;
        s.SkipFluxEvents = risky && settings.SkipFluxEvents;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Placeholder (§6.3): see Placeholder.cs (style chosen in settings; nameplate kept via HasProxyAvatar).
    // ---------------------------------------------------------------------------------------------------------------

    public static void EnsureProxy(SubjectState s) => Placeholder.Ensure(s);

    private static void RemoveProxy(SubjectState s) => Placeholder.Remove(s);

    // ---------------------------------------------------------------------------------------------------------------
    // Held-object exemption (§6.4)
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Held objects are the children of each grabber's holder slot. <c>Grabber.GrabbedObjects</c> can't be used: it
    /// is a non-synced list that is only filled on the grabbing user's own client. The holder is read through the
    /// synced <c>_holderSlot</c> reference, never the <c>HolderSlot</c> getter, which creates a holder (a synced
    /// write) when one is missing. Holders can sit inside the avatar (avatar hand grabbers), so no avatar-root filter.
    /// </summary>
    public static void UpdateHeldExemptions(SubjectState s)
    {
        if (!s.Culled) return;
        List<Grabber>? grabbers = s.Grabbers;
        if (grabbers == null)
        {
            grabbers = s.User.Root?.GetRegisteredComponents<Grabber>();
            s.Grabbers = grabbers;
        }

        List<InteractionHandler>? handlers = s.Handlers;
        if (handlers == null)
        {
            handlers = s.User.Root?.GetRegisteredComponents<InteractionHandler>();
            s.Handlers = handlers;
        }

        HeldBuffer.Clear();
        // Equipped tools: children of each handler's synced ToolHolder (on the avatar's IK-driven Tool Anchor),
        // plus the active tool itself if it sits elsewhere.
        if (handlers != null)
            foreach (InteractionHandler h in handlers)
            {
                if (h == null || h.IsRemoved) continue;
                Slot? toolHolder = h.ToolHolder.Target;
                if (toolHolder != null && !toolHolder.IsRemoved)
                    foreach (Slot child in toolHolder.Children)
                        if (child != null && !child.IsRemoved) HeldBuffer.Add(child);
                Slot? toolSlot = h.ActiveTool?.Slot;
                if (toolSlot != null && !toolSlot.IsRemoved && (toolHolder == null || !toolSlot.IsChildOf(toolHolder)))
                    HeldBuffer.Add(toolSlot);
            }
        if (grabbers != null)
            foreach (Grabber g in grabbers)
            {
                if (g == null || g.IsRemoved) continue;
                Slot? holder = HolderField(g).Target;
                if (holder == null || holder.IsRemoved) continue;
                foreach (Slot child in holder.Children)
                    if (child != null && !child.IsRemoved) HeldBuffer.Add(child);
            }

        if (SameItems(HeldBuffer, s.LastHeld)) return;
        ClearExemptions(s); // also clears LastHeld, so it must run before LastHeld is refilled
        s.LastHeld.AddRange(HeldBuffer);
        if (HeldBuffer.Count > 0)
        {
            Slot? avatar = ResolveAvatarRoot(s.User);
            s.HoldingOnAvatar = avatar != null && HeldBuffer.Exists(h => h.IsChildOf(avatar));
        }
        if (s.AssetsUnloaded) AssetUnloader.RestoreExempt(s); // newly held/equipped items must have their assets

        foreach (Slot root in HeldBuffer)
        {
            s.ExemptRoots.Add(root);
            root.ForeachComponentInChildren((IRenderable r) =>
            {
                if (r.RenderingLocallyUnblocked) return; // set by someone else (e.g. engine proxy)
                r.RenderingLocallyUnblocked = true;
                s.UnblockedRenderables.Add(r);
                (r as Component)?.MarkChangeDirty();
            });
            MarkAudioDirty(root);
            MarkCollidersDirty(root);
        }
    }

    public static void MarkCollidersDirty(Slot? root)
    {
        root?.ForeachComponentInChildren((Collider c) => c.MarkChangeDirty());
    }

    private static void ClearExemptions(SubjectState s)
    {
        foreach (IRenderable r in s.UnblockedRenderables)
        {
            if (r == null || r.IsRemoved) continue;
            r.RenderingLocallyUnblocked = false;
            (r as Component)?.MarkChangeDirty();
        }
        s.UnblockedRenderables.Clear();
        foreach (Slot root in s.ExemptRoots)
            if (root != null && !root.IsRemoved)
            {
                MarkAudioDirty(root);
                MarkCollidersDirty(root);
            }
        s.ExemptRoots.Clear();
        s.LastHeld.Clear();
        s.HoldingOnAvatar = false;
    }

    public static bool IsExempt(SubjectState s, Slot slot)
    {
        List<Slot> roots = s.ExemptRoots;
        for (int i = 0; i < roots.Count; i++)
            if (slot.IsChildOf(roots[i], includeSelf: true)) return true;
        return false;
    }

    private static bool SameItems(List<Slot> a, List<Slot> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (!ReferenceEquals(a[i], b[i])) return false;
        return true;
    }

    /// <summary>The slot of the avatar equipped on the user's root body node.</summary>
    public static Slot? ResolveAvatarRoot(User user)
    {
        UserRoot? root = user.Root;
        if (root == null) return null;
        List<AvatarObjectSlot> slots = root.GetRegisteredComponents((AvatarObjectSlot a) => a.Node.Value == BodyNode.Root);
        foreach (AvatarObjectSlot a in slots)
        {
            Slot? avatar = a.Equipped.Target?.Slot;
            if (avatar != null) return avatar;
        }
        return null;
    }
}
