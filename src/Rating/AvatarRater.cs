using System;
using System.Collections.Generic;
using FrooxEngine;
using FrooxEngine.PhotonDust;
using Renderite.Shared;

namespace CrowdControl.Rating;

/// <summary>
/// Time-sliced static scan of a subject's avatar (SPEC §8.1/8.2). Only the avatar root's subtree is rated, not
/// tools, menus or held items. A scan walks at most <see cref="Settings.ScanComponentsPerTick"/> components per tick
/// across all subjects. Results are cached per avatar; the measured CPU category is folded in on every evaluation.
/// </summary>
internal static class AvatarRater
{
    private const double ProvisionalRetrySeconds = 3.0;
    private const double RescanSeconds = 60.0;

    internal sealed class Scan
    {
        public readonly Stack<Slot> Pending = new();
        public readonly HashSet<IAssetProvider<Material>> Materials = new();
        public double Triangles, DrawCalls, Skinned, MaxBones, Blendshapes, Flux, DynBones, Lights, Particles, Cameras, Audio;
        public int PendingAssets;
    }

    /// <summary>Called on the evaluation interval: detect avatar changes, schedule (re)scans, refresh the rating.</summary>
    public static void Check(SubjectState s, Settings settings, double now)
    {
        Slot? avatar = CullApplier.ResolveAvatarRoot(s.User);
        if (avatar != null && avatar.IsRemoved) avatar = null;
        if (avatar != s.RatedAvatar)
        {
            s.RatedAvatar = avatar;
            s.Rating = null;
            s.StaticValues = null;
            s.Scan = null;
            s.AvatarFirstSeenAt = now;
            if (avatar != null) Start(s, now);
            return;
        }
        if (avatar == null || s.Scan != null) return;
        // While assets are force-unloaded a scan would see them missing and under-rate the avatar (SPEC §10).
        if (s.AssetsUnloaded)
        {
            if (s.StaticValues != null) Recompute(s, settings, s.Rating?.Provisional ?? false);
            return;
        }

        bool provisional = s.Rating?.Provisional ?? false;
        if (provisional && now - s.LastScanFinishedAt >= ProvisionalRetrySeconds) Start(s, now);
        else if (!provisional && s.StaticValues != null && now - s.LastScanFinishedAt >= RescanSeconds) Start(s, now);

        if (s.StaticValues != null) Recompute(s, settings, provisional);
    }

    private static void Start(SubjectState s, double now)
    {
        // A scan of force-unloaded assets would count missing meshes/textures as zero and under-rate the avatar
        // (seen live after switching to Performance mode). Reload first; the unload timer starts over.
        if (s.AssetsUnloaded)
        {
            AssetUnloader.Restore(s);
            s.CulledSince = now;
        }
        var scan = new Scan();
        scan.Pending.Push(s.RatedAvatar!);
        s.Scan = scan;
    }

    /// <summary>Advances active scans by up to the per-tick component budget.</summary>
    public static void Step(IReadOnlyList<SubjectState> subjects, Settings settings, double now)
    {
        int budget = settings.ScanComponentsPerTick;
        foreach (SubjectState s in subjects)
        {
            if (budget <= 0) return;
            Scan? scan = s.Scan;
            if (scan == null) continue;
            if (s.RatedAvatar == null || s.RatedAvatar.IsRemoved)
            {
                s.Scan = null;
                continue;
            }
            while (budget > 0 && scan.Pending.Count > 0)
            {
                Slot slot = scan.Pending.Pop();
                if (slot == null || slot.IsRemoved) continue;
                budget -= Visit(s, scan, slot);
                IReadOnlyList<Slot> children = slot.Children;
                for (int i = 0; i < children.Count; i++) scan.Pending.Push(children[i]);
            }
            if (scan.Pending.Count == 0) Finish(s, scan, settings, now);
        }
    }

    private static int Visit(SubjectState s, Scan scan, Slot slot)
    {
        int n = 0;
        bool active = slot.IsActive;
        foreach (Component c in slot.Components)
        {
            n++;
            switch (c)
            {
                case MeshRenderer mr:
                    VisitRenderer(scan, mr, active);
                    break;
                case FrooxEngine.ProtoFlux.ProtoFluxNode:
                    scan.Flux++;
                    break;
                case DynamicBoneChain chain:
                    scan.DynBones += chain.Bones.Count;
                    break;
                case Light light when light.Enabled && active:
                    scan.Lights += light.ShadowType.Value != ShadowType.None ? 3 : 1;
                    break;
                case ParticleSystem ps when ps.Enabled && active:
                    scan.Particles++;
                    break;
                case Camera cam when cam.Enabled && active:
                    scan.Cameras++;
                    break;
                case AudioOutput audio when audio.Enabled:
                    if (!(audio.Source.Target is Stream st && st.User == s.User)) scan.Audio++; // voice excluded
                    break;
            }
        }
        return Math.Max(1, n);
    }

    private static void VisitRenderer(Scan scan, MeshRenderer mr, bool active)
    {
        // Materials are collected from every renderer: their textures are loaded (VRAM) even if hidden.
        for (int i = 0; i < mr.Materials.Count; i++)
            if (mr.Materials[i] is IAssetProvider<Material> m) scan.Materials.Add(m);
        if (!mr.Enabled || !active || mr.Mesh.Target == null) return;

        var data = mr.Mesh.Asset?.Data;
        if (data == null)
        {
            scan.PendingAssets++;
            return;
        }
        scan.Triangles += data.TotalTriangleCount;
        scan.DrawCalls += Math.Max(mr.Materials.Count, 1);
        if (mr is SkinnedMeshRenderer)
        {
            scan.Skinned++;
            scan.MaxBones = Math.Max(scan.MaxBones, data.BoneCount);
            scan.Blendshapes += data.BlendShapeCount;
        }
    }

    private static void Finish(SubjectState s, Scan scan, Settings settings, double now)
    {
        // Textures referenced by the collected materials (unique providers).
        var textures = new HashSet<IAssetProvider>();
        double textureBytes = 0;
        foreach (IAssetProvider<Material> material in scan.Materials)
        {
            if (material is not Worker worker || material.IsRemoved) continue;
            foreach (ISyncMember member in worker.SyncMembers)
            {
                if (member is not AssetRef<ITexture2D> texRef) continue;
                if (texRef.Target is not IAssetProvider provider || !textures.Add(provider)) continue;
                if (provider.GenericAsset is Texture2D tex)
                    textureBytes += TextureBytes(tex);
                else
                    scan.PendingAssets++;
            }
        }

        var values = new Dictionary<Category, double>
        {
            [Category.Triangles] = scan.Triangles,
            [Category.DrawCalls] = scan.DrawCalls,
            [Category.SkinnedMeshes] = scan.Skinned,
            [Category.Bones] = scan.MaxBones,
            [Category.Blendshapes] = scan.Blendshapes,
            [Category.TextureMemoryMB] = textureBytes / (1024.0 * 1024.0),
            [Category.ProtoFluxNodes] = scan.Flux,
            [Category.DynamicBoneBones] = scan.DynBones,
            [Category.Lights] = scan.Lights,
            [Category.ParticleSystems] = scan.Particles,
            [Category.Cameras] = scan.Cameras,
            [Category.AudioSources] = scan.Audio,
        };
        bool provisional = scan.PendingAssets > 0 && now - s.AvatarFirstSeenAt < settings.RatingAssetTimeout;
        s.StaticValues = values;
        s.Scan = null;
        s.LastScanFinishedAt = now;
        s.PendingAssets = scan.PendingAssets;
        Recompute(s, settings, provisional);
    }

    /// <summary>Static values + current measured CPU → rating.</summary>
    public static void Recompute(SubjectState s, Settings settings, bool provisional)
    {
        if (s.StaticValues == null) return;
        Dictionary<Category, double> values = s.StaticValues;
        if (s.CpuMeasured)
        {
            values = new Dictionary<Category, double>(s.StaticValues) { [Category.MeasuredCpuMs] = s.CpuMs };
        }
        s.Rating = RatingResult.Compute(values, c => settings.Bands[c], provisional);
    }

    public static double TextureBytes(Texture2D tex)
    {
        double pixels = (double)tex.Size.x * tex.Size.y;
        double bytes = pixels * BytesPerPixel(tex.Format);
        if (tex.MipMapCount > 1) bytes *= 4.0 / 3.0;
        return bytes;
    }

    private static double BytesPerPixel(TextureFormat f) => f switch
    {
        TextureFormat.BC1 or TextureFormat.BC4 or TextureFormat.ETC2_RGB or TextureFormat.ETC2_RGBA1 => 0.5,
        TextureFormat.BC2 or TextureFormat.BC3 or TextureFormat.BC5 or TextureFormat.BC6H or TextureFormat.BC7
            or TextureFormat.ETC2_RGBA8 or TextureFormat.ASTC_4x4 => 1,
        TextureFormat.ASTC_5x5 => 0.64,
        TextureFormat.ASTC_6x6 => 0.445,
        TextureFormat.ASTC_8x8 => 0.25,
        TextureFormat.ASTC_10x10 => 0.16,
        TextureFormat.ASTC_12x12 => 0.111,
        TextureFormat.Alpha8 or TextureFormat.R8 => 1,
        TextureFormat.RGB565 or TextureFormat.BGR565 or TextureFormat.RHalf => 2,
        TextureFormat.RGHalf or TextureFormat.RFloat => 4,
        TextureFormat.RGBAHalf or TextureFormat.ARGBHalf or TextureFormat.RGFloat => 8,
        TextureFormat.RGBAFloat or TextureFormat.ARGBFloat => 16,
        _ => 4, // RGB24 is padded to 4 on GPUs; RGBA32 / ARGB32 / BGRA32 / Unknown
    };
}
