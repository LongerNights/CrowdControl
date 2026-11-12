using System;
using System.Collections.Generic;
using System.Reflection;
using FrooxEngine;
using HarmonyLib;

namespace CrowdControl;

/// <summary>
/// Experimental VRAM unload (SPEC §10). Avatars culled continuously for <see cref="Settings.UnloadAfterSeconds"/>
/// have their own <c>StaticTexture2D</c> / <c>StaticMesh</c> providers force-unloaded, and reloaded (from the local
/// cache) on uncull.
/// <list type="bullet">
/// <item>Only providers inside the avatar root whose every <c>AssetRef</c> referrer is inside the user's subtree and
/// outside held objects, so world objects never lose an asset.</item>
/// <item><c>FreeAsset</c> only drops this provider's request on the engine-wide asset
/// (<c>asset.RemoveRequest(this)</c>): memory is actually freed only when nothing else uses the same asset.</item>
/// <item>Local only: no synced member is written.</item>
/// </list>
/// Mechanism: the provider's own <c>FreeAsset()</c> is called directly. (A postfix on the generic
/// <c>AssetProvider&lt;T&gt;.ForceUnload</c> getter was tried first: Harmony applied it without error but it never
/// took effect, a shared-generic limitation, verified live.) Nothing reloads a freed provider unless it is marked
/// dirty, but a load already in flight or a new reference can bring it back, so freed providers are re-checked
/// every <see cref="RecheckSeconds"/> and freed again. Restore = <c>MarkChangeDirty</c> → <c>RefreshAssetState</c> →
/// <c>UpdateAsset</c> (reload from local cache), also verified live.
/// </summary>
internal static class AssetUnloader
{
    private const double RecheckSeconds = 1.0;

    /// <summary>
    /// An asset that comes back this many times while its user stays culled is in active use (laser cursors that
    /// swap textures, avatars that swap textures with ProtoFlux, ...): stop fighting the engine and leave it loaded.
    /// Seen live: 1,857 re-frees in one session, almost all laser/cursor textures, before this backoff existed.
    /// </summary>
    private const int MaxReloads = 2;

    private static readonly List<Slot> LaserRoots = new();

    private static readonly Dictionary<Type, MethodInfo?> FreeMethods = new();

    public static long Refrees;
    public static long GivenUp;

    private static bool Free(IAssetProvider p)
    {
        Type t = p.GetType();
        if (!FreeMethods.TryGetValue(t, out MethodInfo? m))
        {
            m = AccessTools.Method(t, "FreeAsset", Type.EmptyTypes);
            FreeMethods[t] = m;
        }
        if (m == null) return false;
        m.Invoke(p, null);
        return true;
    }

    /// <summary>Per tick for each subject: unload when due, restore when no longer eligible.</summary>
    public static void Update(SubjectState s, Settings settings, double now)
    {
        bool eligible = settings.ExperimentalUnloadAssets && s.Culled && !s.PeekUncull;
        if (!eligible)
        {
            if (s.AssetsUnloaded) Restore(s);
            return;
        }
        if (s.AssetsUnloaded)
        {
            if (now - s.UnloadCheckedAt < RecheckSeconds) return;
            s.UnloadCheckedAt = now;
            Slot? userRoot = s.User.Root?.Slot;
            for (int i = s.UnloadedProviders.Count - 1; i >= 0; i--)
            {
                IAssetProvider p = s.UnloadedProviders[i];
                if (p.IsRemoved)
                {
                    s.UnloadedProviders.RemoveAt(i);
                    continue;
                }
                if (!p.IsAssetAvailable) continue;
                // Something brought it back. If anything outside this user (or a held/equipped item) now references
                // it, it was reloaded for that reference: give it up and leave it loaded instead of freeing again.
                if (userRoot == null || !AllReferrersInside(p, userRoot, s))
                {
                    s.UnloadedProviders.RemoveAt(i);
                    GivenUp++;
                    continue;
                }
                s.ReloadCounts.TryGetValue(p, out int reloads);
                if (++reloads >= MaxReloads)
                {
                    s.UnloadedProviders.RemoveAt(i); // actively used: leave it loaded
                    s.ReloadCounts.Remove(p);
                    GivenUp++;
                    continue;
                }
                s.ReloadCounts[p] = reloads;
                if (Free(p)) Refrees++;
            }
            // Avatar swapped while unloaded: start over so the new avatar gets its own delay and rating rescans resume.
            Slot? current = CullApplier.ResolveAvatarRoot(s.User);
            if (current != s.UnloadedAvatar)
            {
                Restore(s);
                s.CulledSince = now;
            }
            return;
        }
        if (now - s.CulledSince < settings.UnloadAfterSeconds) return;
        s.UnloadCheckedAt = now;
        Unload(s);
    }

    private static void Unload(SubjectState s)
    {
        Slot? avatar = CullApplier.ResolveAvatarRoot(s.User);
        Slot? userRoot = s.User.Root?.Slot;
        if (avatar == null || userRoot == null) return;
        try
        {
            // Laser and cursor visuals live under the avatar's tool anchors, are tiny, and re-bind their textures
            // whenever the user points at something new: never unload them.
            LaserRoots.Clear();
            InteractionHandler.GetLaserRoots(s.User, LaserRoots);
            avatar.ForeachComponentInChildren((IAssetProvider p) =>
            {
                if (p is not (StaticTexture2D or StaticMesh) || p.IsRemoved || !p.IsAssetAvailable) return;
                if (p is not Component c || CullApplier.IsExempt(s, c.Slot)) return;
                foreach (Slot laser in LaserRoots)
                    if (c.Slot.IsChildOf(laser, includeSelf: true)) return;
                if (!AllReferrersInside(p, userRoot, s)) return;
                if (Free(p)) s.UnloadedProviders.Add(p);
            });
            s.AssetsUnloaded = true;
            s.UnloadedAvatar = avatar;
            CrowdControlMod.Log($"Unloaded {s.UnloadedProviders.Count} avatar assets of {s.User.UserName} (experimental)");
        }
        catch (Exception ex)
        {
            Failsafe.Report("AssetUnload", ex);
            Restore(s);
        }
    }

    private static bool AllReferrersInside(IAssetProvider p, Slot userRoot, SubjectState s)
    {
        foreach (IAssetRef r in p.References)
        {
            Slot? slot = r.FindNearestParent<Slot>();
            if (slot == null || !slot.IsChildOf(userRoot, includeSelf: true)) return false;
            if (CullApplier.IsExempt(s, slot)) return false;
        }
        return true;
    }

    public static void Restore(SubjectState s)
    {
        foreach (IAssetProvider p in s.UnloadedProviders)
            if (!p.IsRemoved && p is Component c) c.MarkChangeDirty(); // RefreshAssetState → UpdateAsset (reload)
        s.UnloadedProviders.Clear();
        s.ReloadCounts.Clear();
        s.AssetsUnloaded = false;
        s.UnloadedAvatar = null;
    }

    /// <summary>Reloads unloaded providers that are now inside, or referenced from, a held/equipped item.</summary>
    public static void RestoreExempt(SubjectState s)
    {
        if (s.ExemptRoots.Count == 0) return;
        for (int i = s.UnloadedProviders.Count - 1; i >= 0; i--)
        {
            IAssetProvider p = s.UnloadedProviders[i];
            if (p.IsRemoved || p is not Component c) continue;
            bool exempt = CullApplier.IsExempt(s, c.Slot);
            if (!exempt)
                foreach (IAssetRef r in p.References)
                {
                    Slot? slot = r.FindNearestParent<Slot>();
                    if (slot != null && CullApplier.IsExempt(s, slot)) { exempt = true; break; }
                }
            if (!exempt) continue;
            c.MarkChangeDirty(); // reload
            s.UnloadedProviders.RemoveAt(i);
        }
    }

    /// <summary>Called when a subject leaves: just forget, the providers go away with the user.</summary>
    public static void Forget(SubjectState s)
    {
        s.UnloadedProviders.Clear();
        s.ReloadCounts.Clear();
        s.AssetsUnloaded = false;
        s.UnloadedAvatar = null;
    }
}
