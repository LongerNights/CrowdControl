using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Elements.Core;
using FrooxEngine;
using CrowdControl.Rating;
using HarmonyLib;
using Renderite.Shared;

namespace CrowdControl;

public enum PlaceholderStyle
{
    EarsAndTail,
    Crystal,
    ProfilePicture,
    Spheres,
}

public enum PlaceholderColorMode
{
    PerUser,
    PerformanceTier,
    SingleColor,
}

public enum PlaceholderSpecies
{
    Random,
    Cat,
    Fox,
    Wolf,
    Bunny,
}

/// <summary>
/// The stand-in shown where a culled user is (SPEC §6.3, decision 2026-11-11). Everything is local: local slots,
/// procedural meshes shared per world, per-user materials. The slots are handed to the engine's private
/// <c>User._proxyAvatar</c> list, so <c>HasProxyAvatar</c> keeps the nameplate visible and the engine's own
/// <c>CleanupProxyAvatar</c> removes them. "Spheres" uses the engine's avatar-block proxy unchanged.
/// </summary>
internal static class Placeholder
{
    private static readonly MethodInfo SetupProxyMethod = AccessTools.Method(typeof(User), "SetupProxyAvatar")
        ?? throw new MissingMethodException(nameof(User), "SetupProxyAvatar");
    private static readonly MethodInfo CleanupProxyMethod = AccessTools.Method(typeof(User), "CleanupProxyAvatar")
        ?? throw new MissingMethodException(nameof(User), "CleanupProxyAvatar");
    internal static readonly AccessTools.FieldRef<User, List<Slot>?> ProxyField =
        AccessTools.FieldRefAccess<User, List<Slot>?>("_proxyAvatar");

    // ------------------------------------------------------------------------------------------------------------
    // Shared per-world meshes (one local slot per world)
    // ------------------------------------------------------------------------------------------------------------

    private sealed class Shared
    {
        public Slot Root = null!;
        public ConeMesh Ear = null!;
        public CapsuleMesh Capsule = null!;   // radius 0.5 / height 1 = a sphere: scaled, it gives leaf/bushy shapes
        public CapsuleMesh CatTail = null!;   // a real capsule (rounded ends) for the chained cat tail
        public SphereMesh Sphere = null!;
        public IcoSphereMesh Crystal = null!;
        public QuadMesh Quad = null!;
        public XiexeToonMaterial White = null!;
    }

    private static readonly ConditionalWeakTable<World, Shared> SharedAssets = new();
    private static readonly Dictionary<string, Uri?> IconCache = new();

    private static Shared GetShared(World world)
    {
        if (SharedAssets.TryGetValue(world, out Shared? sh) && !sh.Root.IsRemoved) return sh;
        SharedAssets.Remove(world);
        sh = new Shared { Root = world.RootSlot.AddLocalSlot("CrowdControl placeholder assets") };
        sh.Ear = sh.Root.AttachComponent<ConeMesh>();
        sh.Ear.Height.Value = 1f;
        sh.Ear.RadiusBase.Value = 0.5f;
        sh.Ear.RadiusTop.Value = 0f;
        sh.Ear.Sides.Value = 12;
        sh.Capsule = sh.Root.AttachComponent<CapsuleMesh>();
        sh.Capsule.Radius.Value = 0.5f;
        sh.Capsule.Height.Value = 1f;
        sh.CatTail = sh.Root.AttachComponent<CapsuleMesh>(); // CapsuleMesh.Height is the total length
        sh.CatTail.Radius.Value = 0.018f;
        sh.CatTail.Height.Value = 0.15f;
        sh.Sphere = sh.Root.AttachComponent<SphereMesh>();
        sh.Sphere.Radius.Value = 0.5f;
        sh.Crystal = sh.Root.AttachComponent<IcoSphereMesh>();
        sh.Crystal.Radius.Value = 0.5f;
        sh.Crystal.Subdivisions.Value = 0; // icosahedron: reads as a cut gem
        sh.Crystal.FlatShading.Value = true;
        sh.Quad = sh.Root.AttachComponent<QuadMesh>();
        sh.White = sh.Root.AttachComponent<XiexeToonMaterial>();
        sh.White.Color.Value = new colorX(1f, 1f, 1f, 1f);
        SharedAssets.Add(world, sh);
        return sh;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Lifecycle
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Builds the placeholder if the subject is culled and none (or the wrong style) is present.</summary>
    public static void Ensure(SubjectState s)
    {
        if (!s.Culled || s.EngineAvatarBlocked) return; // the engine manages its own proxy when avatar-blocked
        User u = s.User;
        if (u.Root?.HeadSlot == null) return; // retried next tick
        Settings settings = CrowdControlMod.Current;
        List<Slot>? proxy = ProxyField(u);
        bool intact = proxy != null && !proxy.Exists(p => p == null || p.IsRemoved);
        if (intact && s.BuiltStyle == settings.PlaceholderStyle) return;

        if (proxy != null) CleanupProxyMethod.Invoke(u, null);
        s.TailRoot = null;
        s.Tintables.Clear();
        try
        {
            if (settings.PlaceholderStyle == PlaceholderStyle.Spheres)
            {
                SetupProxyMethod.Invoke(u, null); // the exact avatar-block look
            }
            else
            {
                var slots = new List<Slot>();
                switch (settings.PlaceholderStyle)
                {
                    case PlaceholderStyle.EarsAndTail: BuildEarsAndTail(s, settings, slots); break;
                    case PlaceholderStyle.Crystal: BuildCrystal(s, settings, slots); break;
                    case PlaceholderStyle.ProfilePicture: BuildProfilePicture(s, slots); break;
                }
                foreach (Slot slot in slots)
                    slot.ForeachComponentInChildren((IRenderable r) => r.RenderingLocallyUnblocked = true, includeLocal: true);
                ProxyField(u) = slots;
            }
            s.BuiltStyle = settings.PlaceholderStyle;
            s.Tint = ColorFor(s, settings);
            ApplyTint(s);
        }
        catch (Exception ex)
        {
            Failsafe.Report("Placeholder", ex);
        }
    }

    public static void Remove(SubjectState s)
    {
        s.TailRoot = null;
        s.Tintables.Clear();
        s.BuiltStyle = null;
        if (s.EngineAvatarBlocked) return;
        if (ProxyField(s.User) != null) CleanupProxyMethod.Invoke(s.User, null);
    }

    /// <summary>Per tick while culled: keep the tail under the head, follow colour changes (tier mode).</summary>
    public static void Update(SubjectState s)
    {
        Settings settings = CrowdControlMod.Current;
        colorX tint = ColorFor(s, settings);
        if (tint != s.Tint)
        {
            s.Tint = tint;
            ApplyTint(s);
        }
        Slot? tail = s.TailRoot;
        Slot? head = s.User.Root?.HeadSlot;
        if (tail == null || tail.IsRemoved || head == null) return;
        // Tail root lives on the user root; place it at estimated hip height under the head, facing the head's yaw.
        float3 hp = head.LocalPosition;
        floatQ yaw = YawOnly(head.LocalRotation);
        tail.LocalPosition = new float3(hp.x, hp.y * 0.55f, hp.z) + yaw * new float3(0f, 0f, -0.1f);
        tail.LocalRotation = yaw;
    }

    private static floatQ YawOnly(floatQ q)
    {
        float3 f = q * float3.Forward;
        f = new float3(f.x, 0f, f.z);
        if (f.SqrMagnitude < 1e-6f) return floatQ.Identity;
        return floatQ.LookRotation(f.Normalized, float3.Up);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Colour
    // ------------------------------------------------------------------------------------------------------------

    public static colorX ColorFor(SubjectState s, Settings settings)
    {
        switch (settings.PlaceholderColorMode)
        {
            case PlaceholderColorMode.SingleColor:
                return settings.PlaceholderColor;
            case PlaceholderColorMode.PerformanceTier:
                return s.Rating == null ? new colorX(0.72f, 0.72f, 0.78f, 1f) : s.Rating.Overall switch
                {
                    PerfTier.Excellent => new colorX(0.35f, 0.9f, 0.45f, 1f),
                    PerfTier.Good => new colorX(0.7f, 0.92f, 0.35f, 1f),
                    PerfTier.Medium => new colorX(1f, 0.85f, 0.3f, 1f),
                    PerfTier.Poor => new colorX(1f, 0.55f, 0.25f, 1f),
                    _ => new colorX(1f, 0.3f, 0.3f, 1f),
                };
            default:
                return Pastel(Hash(s.User.UserID ?? s.User.UserName ?? "?"));
        }
    }

    private static uint Hash(string text)
    {
        uint h = 2166136261;
        foreach (char ch in text) { h ^= ch; h *= 16777619; }
        return h;
    }

    /// <summary>Stable pastel colour: hue from the hash, soft saturation, full value.</summary>
    private static colorX Pastel(uint hash)
    {
        float h = (hash % 360) / 360f, sat = 0.45f, v = 1f;
        float i = MathX.Floor(h * 6f), f = h * 6f - i;
        float p = v * (1 - sat), q = v * (1 - f * sat), t = v * (1 - (1 - f) * sat);
        (float r, float g, float b) = ((int)i % 6) switch
        {
            0 => (v, t, p), 1 => (q, v, p), 2 => (p, v, t), 3 => (p, q, v), 4 => (t, p, v), _ => (v, p, q),
        };
        return new colorX(r, g, b, 1f);
    }

    private static void ApplyTint(SubjectState s)
    {
        foreach (Action<colorX> set in s.Tintables) set(s.Tint);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Builders
    // ------------------------------------------------------------------------------------------------------------

    private static MeshRenderer Renderer(Slot slot, IAssetProvider<Mesh> mesh, IAssetProvider<Material> material)
    {
        MeshRenderer r = slot.AttachComponent<MeshRenderer>();
        r.Mesh.Target = mesh;
        r.Materials.Add(material);
        r.ShadowCastMode.Value = ShadowCastMode.Off;
        return r;
    }

    private static void Wiggle(Slot slot, float3 magnitude, float3 speed)
    {
        Wiggler w = slot.AttachComponent<Wiggler>(); // OnAttach: targets the slot, keeps its current rotation as base
        w.Magnitude = magnitude;
        w.Speed = speed;
    }

    private static PlaceholderSpecies SpeciesFor(SubjectState s, Settings settings)
    {
        if (settings.PlaceholderSpecies != PlaceholderSpecies.Random) return settings.PlaceholderSpecies;
        return (PlaceholderSpecies)(1 + (int)(Hash((s.User.UserID ?? "?") + "species") % 4));
    }

    /// <summary>Default: floating ears where the head is and a tail at hip height, nothing in between.</summary>
    private static void BuildEarsAndTail(SubjectState s, Settings settings, List<Slot> slots)
    {
        User u = s.User;
        Shared sh = GetShared(u.World);
        Slot head = u.Root!.HeadSlot;
        bool animate = settings.PlaceholderAnimation;
        PlaceholderSpecies species = SpeciesFor(s, settings);

        Slot earsRoot = head.AddLocalSlot("CrowdControl ears");
        slots.Add(earsRoot);
        XiexeToonMaterial mat = earsRoot.AttachComponent<XiexeToonMaterial>();
        s.Tintables.Add(c => mat.Color.Value = c);

        // (width, height, depth) of one ear, horizontal offset, outward roll in degrees, bunny ears are capsules
        (float3 size, float x, float roll, bool capsule) = species switch
        {
            PlaceholderSpecies.Cat => (new float3(0.06f, 0.075f, 0.045f), 0.06f, 16f, false),
            PlaceholderSpecies.Fox => (new float3(0.07f, 0.11f, 0.045f), 0.065f, 12f, false),
            PlaceholderSpecies.Wolf => (new float3(0.065f, 0.1f, 0.05f), 0.06f, 7f, false),
            _ => (new float3(0.045f, 0.22f, 0.025f), 0.035f, 8f, true),
        };
        for (int side = -1; side <= 1; side += 2)
        {
            Slot ear = earsRoot.AddLocalSlot(side < 0 ? "Left ear" : "Right ear");
            ear.LocalPosition = new float3(side * x, 0.09f + (capsule ? size.y * 0.5f : 0f), -0.01f);
            ear.LocalRotation = floatQ.Euler(-8f, 0f, -side * roll);
            ear.LocalScale = size;
            Renderer(ear, capsule ? sh.Capsule : sh.Ear, mat);
            if (animate) Wiggle(ear, new float3(6f, 0f, 9f), new float3(0.6f, 0f, 0.9f));
        }

        // Tail: parented to the user root (not the head) and kept under the head each tick by Update().
        Slot tailRoot = u.Root.Slot.AddLocalSlot("CrowdControl tail");
        slots.Add(tailRoot);
        s.TailRoot = tailRoot;
        Slot wag = tailRoot.AddLocalSlot("Wag");
        if (animate) Wiggle(wag, new float3(4f, 28f, 6f), new float3(0.8f, 1.6f, 0.7f));
        switch (species)
        {
            case PlaceholderSpecies.Cat:
            {
                // Three real capsules chained pivot-to-pivot: back-and-down, back, then curling up. Each pivot sits
                // slightly inside the previous segment so the rounded ends overlap into a smooth curve.
                Slot pivot = wag;
                float[] bends = { -105f, 35f, 35f };
                for (int i = 0; i < bends.Length; i++)
                {
                    Slot next = pivot.AddLocalSlot(i == 0 ? "Tail" : "Tail segment");
                    next.LocalPosition = i == 0 ? float3.Zero : new float3(0f, 0.13f, 0f);
                    next.LocalRotation = floatQ.Euler(bends[i], 0f, 0f);
                    Slot seg = next.AddLocalSlot("Capsule");
                    seg.LocalPosition = new float3(0f, 0.075f, 0f);
                    Renderer(seg, sh.CatTail, mat);
                    pivot = next;
                }
                break;
            }
            case PlaceholderSpecies.Fox:
            case PlaceholderSpecies.Wolf:
            {
                bool fox = species == PlaceholderSpecies.Fox;
                float len = fox ? 0.36f : 0.4f, thick = fox ? 0.12f : 0.1f, pitch = fox ? -115f : -150f;
                Slot t = wag.AddLocalSlot("Tail");
                t.LocalRotation = floatQ.Euler(pitch, 0f, 0f);
                t.LocalPosition = t.LocalRotation * new float3(0f, len * 0.5f, 0f);
                t.LocalScale = new float3(thick, len, thick);
                Renderer(t, sh.Capsule, mat);
                if (fox)
                {
                    Slot tip = t.AddLocalSlot("White tip");
                    tip.LocalPosition = new float3(0f, 0.42f, 0f);
                    tip.LocalScale = new float3(0.95f, 0.28f, 0.95f);
                    Renderer(tip, sh.Sphere, sh.White);
                }
                break;
            }
            default:
            {
                Slot puff = wag.AddLocalSlot("Tail puff");
                puff.LocalPosition = new float3(0f, 0f, -0.05f);
                puff.LocalScale = new float3(0.1f, 0.1f, 0.1f);
                Renderer(puff, sh.Sphere, sh.White);
                break;
            }
        }
        Update(s); // place the tail right away
    }

    /// <summary>Abstract: a spinning fresnel crystal at head height, small shards at the hands.</summary>
    private static void BuildCrystal(SubjectState s, Settings settings, List<Slot> slots)
    {
        User u = s.User;
        Shared sh = GetShared(u.World);
        bool animate = settings.PlaceholderAnimation;

        void Gem(Slot parent, string name, float size, List<Slot> list, FresnelMaterial mat, float spin)
        {
            Slot g = parent.AddLocalSlot(name);
            g.LocalScale = new float3(size * 0.65f, size, size * 0.65f);
            Renderer(g, sh.Crystal, mat);
            if (animate) g.AttachComponent<Spinner>().Speed = new float3(0f, spin, 0f);
            list.Add(g);
        }

        Slot? head = u.Root!.HeadSlot;
        if (head == null) return;
        FresnelMaterial mat = head.AddLocalSlot("CrowdControl crystal material").AttachComponent<FresnelMaterial>();
        slots.Add(mat.Slot);
        mat.BlendMode.Value = BlendMode.Alpha;
        mat.Exponent.Value = 2.2f;
        s.Tintables.Add(c =>
        {
            mat.FarColor.Value = new colorX(c.r, c.g, c.b, 0.95f);
            mat.NearColor.Value = new colorX(c.r * 0.6f, c.g * 0.6f, c.b * 0.6f, 0.12f);
        });
        Gem(head, "CrowdControl crystal", 0.22f, slots, mat, 40f);
        if (u.Root.LeftHandSlot != null) Gem(u.Root.LeftHandSlot, "CrowdControl shard", 0.06f, slots, mat, -70f);
        if (u.Root.RightHandSlot != null) Gem(u.Root.RightHandSlot, "CrowdControl shard", 0.06f, slots, mat, 70f);
    }

    /// <summary>The Resonite convention: the user's profile picture on a quad at their head, facing you.</summary>
    private static void BuildProfilePicture(SubjectState s, List<Slot> slots)
    {
        User u = s.User;
        Shared sh = GetShared(u.World);
        Slot quad = u.Root!.HeadSlot.AddLocalSlot("CrowdControl profile picture");
        slots.Add(quad);
        quad.LocalScale = new float3(0.25f, 0.25f, 0.25f);
        LookAtUser look = quad.AttachComponent<LookAtUser>();
        look.TargetAtLocalUser.Value = true;
        UnlitMaterial mat = quad.AttachComponent<UnlitMaterial>();
        mat.BlendMode.Value = BlendMode.Alpha;
        StaticTexture2D tex = quad.AttachComponent<StaticTexture2D>();
        Renderer(quad, sh.Quad, mat);
        // Until (or unless) the icon loads, the quad shows the placeholder colour; once it has a picture, white.
        s.Tintables.Add(c => { if (tex.URL.Value == null) mat.TintColor.Value = c; });
        string? id = u.UserID;
        if (id == null) return;
        if (IconCache.TryGetValue(id, out Uri? cached))
        {
            SetIcon(mat, tex, cached);
            return;
        }
        World world = u.World;
        Task.Run(async () =>
        {
            Uri? icon = null;
            try
            {
                var result = await Engine.Current.Cloud.Users.GetUserCached(id).ConfigureAwait(false);
                if (Uri.TryCreate(result?.Entity?.Profile?.IconUrl, UriKind.Absolute, out Uri? parsed)) icon = parsed;
            }
            catch (Exception) { /* no picture: keep the coloured quad */ }
            world.RunSynchronously(() =>
            {
                IconCache[id] = icon;
                if (!quad.IsRemoved) SetIcon(mat, tex, icon);
            });
        });
    }

    private static void SetIcon(UnlitMaterial mat, StaticTexture2D tex, Uri? icon)
    {
        if (icon == null) return;
        tex.URL.Value = icon;
        mat.Texture.Target = tex;
        mat.TintColor.Value = new colorX(1f, 1f, 1f, 1f);
    }
}
