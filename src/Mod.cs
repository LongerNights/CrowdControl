using System;
using System.Linq;
using System.Reflection;
using Elements.Core;
using FrooxEngine;
using HarmonyLib;
using CrowdControl.Rating;
using ResoniteModLoader;

namespace CrowdControl;

public class CrowdControlMod : ResoniteMod
{
    internal static ModConfiguration? Config;
    internal static volatile Settings Current = new();

    private static ModConfigurationKey<dummy> Header(string name, string title, string color = "#4fd9bd") =>
        new(name, $"<align=center><color={color}><b>[ {title} ]</b></color></align>");
    private static ModConfigurationKey<dummy> Note(string name, string text) =>
        new(name, $"<size=70%><color=#86888b>{text}</color></size>");

    // ---- General --------------------------------------------------------------------------------------------------
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> hdrGeneral = Header("_general", "General");
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> enabledKey = new("Enabled", "Mod enabled", () => true);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<CullMode> modeKey = new("Mode", "Cull mode", () => CullMode.Off);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> noteMode = Note("_modeNote",
        "Culling is client-side only: other users never see a difference. In Performance modes, users start hidden until their avatar has been rated.");

    // ---- Distance -------------------------------------------------------------------------------------------------
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> hdrDistance = Header("_distance", "Distance");
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<float> cullDistanceKey = new("CullDistance", "Cull users farther than (m, default 15)", () => 15f, false, v => v >= 0.5f);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<float> uncullMarginKey = new("UncullMargin", "Show again when this much closer (m, default 2)", () => 2f, false, v => v >= 0f);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> scaleByUserSizeKey = new("ScaleDistanceByUserSize", "Divide distance by the user's scale", () => false);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<float> dwellKey = new("DwellTime", "Seconds a change must hold before switching (default 1)", () => 1f, false, v => v >= 0f);

    // ---- Exemptions -----------------------------------------------------------------------------------------------
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> hdrExempt = Header("_exempt", "Who is culled");
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> exemptContactsKey = new("ExemptContacts", "Never cull contacts", () => true);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> exemptMutualKey = new("ExemptContactsMutualOnly", "Only mutually accepted contacts count", () => true);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> cullAfkKey = new("CullAfkUsers", "Cull users who are away (not present)", () => false);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> alwaysShowKey = new("AlwaysShowUsers", "Always show these user IDs (comma separated U-...)", () => "");
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> alwaysCullKey = new("AlwaysCullUsers", "Always cull these user IDs (comma separated U-...)", () => "");

    // ---- Placeholder ----------------------------------------------------------------------------------------------
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> hdrPlaceholder = Header("_placeholder", "What culled users look like");
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<PlaceholderStyle> placeholderStyleKey = new("PlaceholderStyle", "Placeholder", () => PlaceholderStyle.Crystal);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> notePlaceholder = Note("_placeholderNote",
        "Crystal (default): a glowing gem at their head. EarsAndTail: floating ears and a tail. ProfilePicture: their profile picture facing you. Spheres: the same look as blocking a user. Only you see it.");
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<PlaceholderSpecies> placeholderSpeciesKey = new("PlaceholderSpecies", "Ears and tail: species (Random = per user)", () => PlaceholderSpecies.Random);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<PlaceholderColorMode> placeholderColorModeKey = new("PlaceholderColorMode", "Placeholder colour", () => PlaceholderColorMode.PerUser);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<colorX> placeholderColorKey = new("PlaceholderColor", "Colour for SingleColor mode", () => new colorX(0.78f, 0.7f, 1f, 1f));
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> placeholderAnimKey = new("PlaceholderAnimation", "Idle animation (ear twitch, tail wag, spin)", () => true);

    // ---- What culling does ----------------------------------------------------------------------------------------
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> hdrEffects = Header("_effects", "What culling does");
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> muteSfxKey = new("MuteAvatarSfx", "Mute sounds from culled avatars (not voice)", () => true);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> muteVoiceKey = new("MuteVoice", "Also mute the voice of culled users", () => false);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> cullCamerasKey = new("CullCameras", "Turn off cameras on culled avatars (mirrors, render textures)", () => true);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> cullProbesKey = new("CullReflectionProbes", "Turn off reflection probes on culled avatars", () => true);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> skipIKKey = new("SkipIK", "Pause IK of culled avatars", () => true);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> skipBonesKey = new("SkipDynamicBones", "Pause dynamic bones of culled avatars", () => true);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> skipFluxDrivesKey = new("SkipFluxDrives", "Pause ProtoFlux that only drives values on culled avatars", () => true);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> skipDriversKey = new("SkipAvatarDrivers", "Pause expression, eye, viseme and look-at drivers of culled avatars", () => true);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> noteEffects = Note("_effectsNote",
        "All of the above only change what your own client does. Paused systems resume from where they were when the user is shown again.");


    // ---- Risky ----------------------------------------------------------------------------------------------------
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> hdrRisky = Header("_risky", "Risky options", "#ff6b6b");
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> noteRisky = Note("_riskyNote",
        "Collision and ProtoFlux options can make your client behave differently from others; they are always disabled in worlds you host.");
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> cullCollisionKey = new("CullCollision", "Disable colliders of culled avatars", () => false);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> skipFluxUpdatesKey = new("SkipFluxUpdates", "Pause per-frame ProtoFlux update logic on culled avatars", () => false);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> skipFluxEventsKey = new("SkipFluxEvents", "Drop ProtoFlux events on culled avatars (they are not replayed later)", () => false);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> unloadKey = new("ExperimentalUnloadAssets", "Unload textures and meshes of avatars culled for a while (frees VRAM)", () => false);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<float> unloadAfterKey = new("UnloadAfterSeconds", "Unload after culled for (s, default 60)", () => 60f, false, v => v >= 5f);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> noteUnload = Note("_unloadNote",
        "Affects only your own client and works in worlds you host too. When the user is shown again their avatar reloads from your local cache, so it may appear without textures for a moment and can cause a brief hitch. Assets used by anything else stay loaded.");

    // ---- Temporary uncull -----------------------------------------------------------------------------------------
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> hdrPeek = Header("_peek", "Show culled users temporarily");
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> uncullReachKey = new("UncullOnReach", "When my hand reaches toward them", () => false);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<float> reachRadiusKey = new("ReachRadius", "Reach radius (m, default 0.5)", () => 0.5f, false, v => v > 0f);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> uncullCameraKey = new("UncullWhenCameraLive", "While my camera is live (streaming)", () => false);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> uncullPhotoKey = new("UncullOnPhoto", "When I take a photo", () => false);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<float> photoPeekKey = new("PhotoPeekSeconds", "Seconds to show everyone for a photo (default 2)", () => 2f, false, v => v >= 0.5f);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> uncullLookKey = new("UncullOnLook", "When I look at them up close", () => false);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<float> lookDistanceKey = new("LookDistance", "Look distance (m, default 3)", () => 3f, false, v => v > 0f);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<float> lookAngleKey = new("LookAngle", "Look cone half-angle (degrees, default 20)", () => 20f, false, v => v > 0f && v < 90f);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<float> peekLingerKey = new("PeekLingerSeconds", "Keep showing them this long after (s, default 1)", () => 1f, false, v => v >= 0f);

    // ---- Performance ----------------------------------------------------------------------------------------------
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> hdrPerf = Header("_perf", "Performance rating");
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<PerfTier> thresholdTierKey = new("PerformanceThresholdTier", "Cull avatars rated this or worse", () => PerfTier.Poor);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<bool> useNumericKey = new("UseNumericThreshold", "Advanced: use a numeric score threshold instead", () => false);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<int> thresholdScoreKey = new("PerformanceThresholdScore", "Cull avatars scoring below (0-100, default 40)", () => 40, false, v => v >= 0 && v <= 100);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> noteBands = Note("_bandsNote",
        "Tier bands: four upper limits for Excellent, Good, Medium, Poor (above the last is Very Poor). An avatar's tier is its worst category, except audio sources and ProtoFlux nodes, which are display only. Invalid entries fall back to the default.");
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> bandTrianglesKey = new("Bands_Triangles", "Triangles", () => Bands.Defaults[Category.Triangles]);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> bandDrawCallsKey = new("Bands_DrawCalls", "Draw calls (material slots)", () => Bands.Defaults[Category.DrawCalls]);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> bandSkinnedMeshesKey = new("Bands_SkinnedMeshes", "Skinned meshes", () => Bands.Defaults[Category.SkinnedMeshes]);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> bandBonesKey = new("Bands_Bones", "Bones (largest skinned mesh)", () => Bands.Defaults[Category.Bones]);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> bandBlendshapesKey = new("Bands_Blendshapes", "Blendshapes (total)", () => Bands.Defaults[Category.Blendshapes]);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> bandTextureMemoryMBKey = new("Bands_TextureMemoryMB", "Texture memory (MB)", () => Bands.Defaults[Category.TextureMemoryMB]);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> bandProtoFluxNodesKey = new("Bands_ProtoFluxNodes", "ProtoFlux nodes (display only)", () => Bands.Defaults[Category.ProtoFluxNodes]);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> bandDynamicBoneBonesKey = new("Bands_DynamicBoneBones", "Dynamic bone bones", () => Bands.Defaults[Category.DynamicBoneBones]);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> bandLightsKey = new("Bands_Lights", "Lights (shadowed count x3)", () => Bands.Defaults[Category.Lights]);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> bandParticleSystemsKey = new("Bands_ParticleSystems", "Particle systems", () => Bands.Defaults[Category.ParticleSystems]);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> bandCamerasKey = new("Bands_Cameras", "Cameras", () => Bands.Defaults[Category.Cameras]);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> bandAudioSourcesKey = new("Bands_AudioSources", "Audio sources (not voice, display only)", () => Bands.Defaults[Category.AudioSources]);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<string> bandMeasuredCpuMsKey = new("Bands_MeasuredCpuMs", "Measured CPU (ms per frame)", () => Bands.Defaults[Category.MeasuredCpuMs]);

    // ---- Advanced -------------------------------------------------------------------------------------------------
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<dummy> hdrAdvanced = Header("_advanced", "Advanced", "#86888b");
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<int> maxTransitionsKey = new("MaxTransitionsPerTick", "Max users switched per frame (default 2)", () => 2, false, v => v >= 1 && v <= 64);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<int> scanBudgetKey = new("ScanComponentsPerTick", "Rating scan: components per frame (default 500)", () => 500, false, v => v >= 50 && v <= 20000);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<float> assetTimeoutKey = new("RatingAssetTimeout", "Rating: seconds to wait for avatar assets (default 30)", () => 30f, false, v => v >= 0f);
    [AutoRegisterConfigKey] private static readonly ModConfigurationKey<int> evalIntervalKey = new("EvalIntervalTicks", "Re-evaluate users every N frames (default 10)", () => 10, false, v => v >= 1 && v <= 600);

    private static Assembly Asm => typeof(CrowdControlMod).Assembly;
    public override string Name => "CrowdControl";
    public override string Author => "Winter";
    public override string Version => Asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.1.0";
    public override string Link => "";

    public override void OnEngineInit()
    {
        Config = GetConfiguration();
        RebuildSettings();
        if (Config != null)
            Config.OnThisConfigurationChanged += _ => RebuildSettings();

        var harmony = new Harmony("dev.winter.CrowdControl");
        // Patch class by class so one missing engine method disables only that gate (SPEC §12, I4).
        foreach (Type type in AccessTools.GetTypesFromAssembly(Asm))
        {
            if (type.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0) continue;
            try
            {
                harmony.CreateClassProcessor(type).Patch();
            }
            catch (Exception ex)
            {
                Error($"Patch {type.Name} failed; that gate is off for this session: {ex.Message}");
            }
        }

        if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "FrameBudget.Resonite"))
            Warn("FrameBudget.Resonite is loaded. It gates the same engine methods as this mod and is not supported alongside it; remove it.");

        Msg($"CrowdControl {Version} loaded. Mode: {Current.Mode}");
    }

    private static void RebuildSettings()
    {
        var c = Config;
        if (c == null) return;
        var s = new Settings
        {
            Enabled = c.GetValue(enabledKey),
            Mode = c.GetValue(modeKey),
            CullDistance = c.GetValue(cullDistanceKey),
            UncullMargin = c.GetValue(uncullMarginKey),
            ScaleDistanceByUserSize = c.GetValue(scaleByUserSizeKey),
            DwellTime = c.GetValue(dwellKey),
            ExemptContacts = c.GetValue(exemptContactsKey),
            ExemptContactsMutualOnly = c.GetValue(exemptMutualKey),
            CullAfkUsers = c.GetValue(cullAfkKey),
            AlwaysShowUsers = Settings.ParseUserList(c.GetValue(alwaysShowKey)),
            AlwaysCullUsers = Settings.ParseUserList(c.GetValue(alwaysCullKey)),
            MuteAvatarSfx = c.GetValue(muteSfxKey),
            MuteVoice = c.GetValue(muteVoiceKey),
            CullCameras = c.GetValue(cullCamerasKey),
            CullReflectionProbes = c.GetValue(cullProbesKey),
            SkipIK = c.GetValue(skipIKKey),
            SkipDynamicBones = c.GetValue(skipBonesKey),
            SkipFluxDrives = c.GetValue(skipFluxDrivesKey),
            SkipAvatarDrivers = c.GetValue(skipDriversKey),
            Bands = new System.Collections.Generic.Dictionary<Category, Bands>
            {
                [Category.Triangles] = Bands.ParseOrDefault(Category.Triangles, c.GetValue(bandTrianglesKey)),
                [Category.DrawCalls] = Bands.ParseOrDefault(Category.DrawCalls, c.GetValue(bandDrawCallsKey)),
                [Category.SkinnedMeshes] = Bands.ParseOrDefault(Category.SkinnedMeshes, c.GetValue(bandSkinnedMeshesKey)),
                [Category.Bones] = Bands.ParseOrDefault(Category.Bones, c.GetValue(bandBonesKey)),
                [Category.Blendshapes] = Bands.ParseOrDefault(Category.Blendshapes, c.GetValue(bandBlendshapesKey)),
                [Category.TextureMemoryMB] = Bands.ParseOrDefault(Category.TextureMemoryMB, c.GetValue(bandTextureMemoryMBKey)),
                [Category.ProtoFluxNodes] = Bands.ParseOrDefault(Category.ProtoFluxNodes, c.GetValue(bandProtoFluxNodesKey)),
                [Category.DynamicBoneBones] = Bands.ParseOrDefault(Category.DynamicBoneBones, c.GetValue(bandDynamicBoneBonesKey)),
                [Category.Lights] = Bands.ParseOrDefault(Category.Lights, c.GetValue(bandLightsKey)),
                [Category.ParticleSystems] = Bands.ParseOrDefault(Category.ParticleSystems, c.GetValue(bandParticleSystemsKey)),
                [Category.Cameras] = Bands.ParseOrDefault(Category.Cameras, c.GetValue(bandCamerasKey)),
                [Category.AudioSources] = Bands.ParseOrDefault(Category.AudioSources, c.GetValue(bandAudioSourcesKey)),
                [Category.MeasuredCpuMs] = Bands.ParseOrDefault(Category.MeasuredCpuMs, c.GetValue(bandMeasuredCpuMsKey)),
            },
            PerformanceThresholdTier = c.GetValue(thresholdTierKey),
            UseNumericThreshold = c.GetValue(useNumericKey),
            PerformanceThresholdScore = c.GetValue(thresholdScoreKey),
            ScanComponentsPerTick = c.GetValue(scanBudgetKey),
            RatingAssetTimeout = c.GetValue(assetTimeoutKey),
            CullCollision = c.GetValue(cullCollisionKey),
            SkipFluxUpdates = c.GetValue(skipFluxUpdatesKey),
            SkipFluxEvents = c.GetValue(skipFluxEventsKey),
            UncullOnReach = c.GetValue(uncullReachKey),
            ReachRadius = c.GetValue(reachRadiusKey),
            UncullWhenCameraLive = c.GetValue(uncullCameraKey),
            UncullOnPhoto = c.GetValue(uncullPhotoKey),
            PhotoPeekSeconds = c.GetValue(photoPeekKey),
            UncullOnLook = c.GetValue(uncullLookKey),
            LookDistance = c.GetValue(lookDistanceKey),
            LookAngle = c.GetValue(lookAngleKey),
            PeekLingerSeconds = c.GetValue(peekLingerKey),
            ExperimentalUnloadAssets = c.GetValue(unloadKey),
            UnloadAfterSeconds = c.GetValue(unloadAfterKey),
            PlaceholderStyle = c.GetValue(placeholderStyleKey),
            PlaceholderSpecies = c.GetValue(placeholderSpeciesKey),
            PlaceholderColorMode = c.GetValue(placeholderColorModeKey),
            PlaceholderColor = c.GetValue(placeholderColorKey),
            PlaceholderAnimation = c.GetValue(placeholderAnimKey),
            MaxTransitionsPerTick = c.GetValue(maxTransitionsKey),
            EvalIntervalTicks = c.GetValue(evalIntervalKey),
        };
        Settings old = Current;
        Current = s;
        CullManager.OnSettingsChanged(old, s);
    }

    /// <summary>Writes a user list back to config (used by <see cref="CullManager.SetOverride"/>, later by the facet).</summary>
    internal static void WriteOverrideLists(string alwaysShow, string alwaysCull)
    {
        Config?.Set(alwaysShowKey, alwaysShow);
        Config?.Set(alwaysCullKey, alwaysCull);
    }

    internal static void Log(string msg) => Msg(msg);
    internal static void LogWarn(string msg) => Warn(msg);
    internal static void LogError(string msg) => Error(msg);
}
