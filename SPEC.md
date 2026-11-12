# CrowdControl: specification v1

*Status: draft for review, 2026-11-11. The background and evidence are in
[RESEARCH-AND-PLAN.md](RESEARCH-AND-PLAN.md), and the decisions it records (§10) are binding here. File
references point into `ref/FrooxEngine/`. Items marked **[verify]** are design assumptions to confirm
against the engine during implementation, before relying on them.*

---

## 1. Purpose and scope

CrowdControl is an RML mod. It hides and suspends other users' avatars **on the local client only**,
to reduce frame time in crowded sessions. Users are culled by distance, by an avatar performance rating,
or both.

**In scope**
- Distance and performance cull triggers.
- Contact exemption and per-user overrides.
- Culling rendering, cameras, reflection probes, IK, dynamic bones, avatar ProtoFlux (drives), avatar
  blendshape drivers, avatar SFX.
- Opt-in risky culls: collision, ProtoFlux updates and events.
- Experimental VRAM unload.
- Host safety.
- The engine's proxy-sphere placeholder.
- Performance rating with static and measured inputs.
- Temporary uncull triggers.

**Out of scope for v1**
- The facet UI (the core is designed for it, see §13).
- A custom placeholder design.
- Anything that changes what other users see.
- Network-level culling of sync data.

### 1.1 Invariants (must hold in every configuration)

- **I1. No synced writes.** The mod never writes a synced member. That includes `Enabled`,
  `Slot.ActiveSelf`, `User.blockUsers` and drive targets owned by others. It never calls `BanManager`
  block or unblock methods, and never changes user restriction settings. Every slot it creates is local
  (`AddLocalSlot`).
- **I2. Never culled:** the local user, headless users, `Slot.IsLocalElement` content, userspace.
- **I3. Host safety.** In any world where the local user is the authority, no Risky gate (§6) is active.
- **I4. Fail open.** Any exception in a gate makes that call run the original code (visible, un-gated).
  It's logged once per gate per session. After 10 failures in a gate, that gate disables itself for the
  session.
- **I5. Clean restore.** Unculling, disabling the mod, leaving a world, or the user leaving restores every
  flag and gate to engine-default behaviour within one manager tick.

---

## 2. Terms

| Term | Meaning |
|---|---|
| **Subject** | A remote, non-headless user in a world. |
| **Avatar root** | The slot of the avatar the subject has equipped. Resolved from the `AvatarObjectSlot` with `Node == BodyNode.Root` in the user's `UserRoot` (`Equipped` link). **[verify]** the exact resolution path. |
| **User subtree** | Everything under the subject's `UserRoot.Slot`: avatar, tools, menus, held items. Engine block flags act on this whole subtree via `Slot.ActiveUser`. |
| **Culled** | The subject's effective state is "hidden". See §4. |
| **Gate** | A Harmony patch that skips or alters engine work for a culled subject. |
| **Safe / Risky** | Risk class of a gate (§6). Risky gates can make this client disagree with the session. |
| **Authority** | `World.IsAuthority == true`, meaning the local user is hosting that world. |

---

## 3. Architecture

```
CrowdControlMod (ResoniteMod)        config keys, Harmony.PatchAll, lifecycle
 └─ CullManager                          one per process; ticks the focused world
     ├─ WorldCullState (per World)       subjects, HostGuard result, tick counter
     │   └─ SubjectState (per User)      desired/effective cull, timers, rating, applied flags
     ├─ TriggerEvaluator                 distance / performance / AFK / overrides / uncull triggers → desired state
     ├─ CullApplier                      applies/removes block flags, proxy, held-object exemptions; spreads work over frames
     ├─ HostGuard                        per-world authority check; exposes AllowRisky(world)
     ├─ AvatarRater                      time-sliced static scan + measured CPU → Rating
     ├─ CpuMeter                         per-subject accumulators fed by gate prefix/postfix timing
     ├─ AssetUnloader (experimental)     force-unload / reload of long-culled avatars' providers
     └─ Gates/                           one static class per patched engine method (§6)
```

- **Tick:** a postfix on `World.RefreshStep` (the same hook FrameBudget used). Only the focused world runs
  the manager. Background worlds don't render or update, so their subjects keep their last state. Other
  worlds' states are pruned when the world is disposed.
- **Lookup in gates:** gates need "is this component's subject culled?" on hot paths. `SubjectState` is
  stored in a `ConditionalWeakTable<User, SubjectState>`. A gate resolves
  `component.Slot.ActiveUser` → state, and checks a single `bool` per subsystem (`SkipIK`, `SkipBones`,
  `SkipFluxChanges`, ...). Those bools are precomputed by `CullApplier` each tick (culled ∧ setting
  enabled ∧ host-guard allows). Gates never evaluate settings themselves.
- **Threading:** all state mutates on the update thread. `DynamicBoneChain.RunSimulation` runs on worker
  threads and only *reads* a per-chain flag written in `Prepare`, as FrameBudget does.

---

## 4. Subject state machine

Each subject has:
- **desired**: the output of `TriggerEvaluator`
- **effective**: what's currently applied

```
            desired=Cull for ≥ DwellTime             desired=Show for ≥ DwellTime
 VISIBLE ─────────────────────────────────▶ CULLED ─────────────────────────────────▶ VISIBLE
    ▲   (or immediately if Unrated policy)    │  temporary-uncull trigger active
    │                                         ▼
    └──────────────────────────────── PEEKING (effective=visible, desired still Cull;
                                                returns to CULLED when trigger clears + PeekLinger)
```

- **New subject:** in Performance-including modes, a subject starts **CULLED (unrated)** with no dwell
  until its first rating completes. In Distance-only mode it starts VISIBLE and is evaluated on the next
  tick.
- **Avatar change** (the equipped avatar root changes): rating is invalidated → re-scan. The cull state
  is kept meanwhile. If performance-culled, the subject stays culled until rated, regardless of the new
  avatar.
- **Transitions are spread out:** `CullApplier` processes at most `MaxTransitionsPerTick` subjects (default
  2). The rest queue. Each transition calls `MarkChangeDirty` on the user subtree once.
- **Mode = Off or mod disabled:** every subject goes VISIBLE immediately, bypassing dwell and the
  transition cap (I5).

---

## 5. Triggers (TriggerEvaluator)

Evaluated every `EvalIntervalTicks` (default 10) per subject. The steps run in order, and the first match
wins:

1. **Exempt:** local user, headless, or not yet having a `UserRoot`/head slot → Show (never tracked).
2. **Override "always show"** (user ID in `AlwaysShowUsers`) → Show.
3. **Override "always cull"** (user ID in `AlwaysCullUsers`) → Cull. Temporary uncull triggers still apply.
4. **Contacts exempt** (`ExemptContacts` on and
   `Engine.Cloud.Contacts.IsContact(userId, mutuallyAccepted: ExemptContactsMutualOnly)`) → Show.
5. **Mode Off** → Show.
6. Compute these conditions:
   - **Distance:** `d = User.DistanceToLocalUserHead` (`User.cs:247`). If `ScaleDistanceByUserSize`, divide
     by the subject's `UserRoot.GlobalScale`. Hysteresis: culls when `d > CullDistance`, shows when
     `d < CullDistance − UncullMargin`, otherwise keeps the current state.
   - **Performance:** the subject is unrated (→ Cull, per decision), or its rating is worse than the
     threshold (§8.4).
   - **AFK:** `CullAfkUsers ∧ ¬User.IsPresentInWorld`.

   Desired = Cull if any active condition holds (distance only if the mode includes Distance, performance
   only if the mode includes Performance, AFK independently). Otherwise Show.
7. **Temporary uncull** (§9): if desired is Cull and any enabled uncull trigger holds → PEEKING.

**Modes:** `Off` · `Distance` · `Performance` · `DistanceOrPerformance`. The default is `Off`, so
installing the mod changes nothing until the user opts in.

---

## 6. What a cull does (CullApplier and gates)

Each entry has a setting, a risk class, and an implementation. "Default" is the setting's default value.

### 6.1 Safe

| # | Subsystem | Setting (default) | Implementation |
|---|---|---|---|
| S1 | **Rendering**: meshes, skinned meshes, lights, text, canvases, splats, particles | always on while culled | Set `User.IsRenderingLocallyBlocked = true` via `AccessTools.PropertySetter`, then `MarkChangeDirty()` on every component in the user subtree. A postfix on `User.UpdateBlocking(bool)` re-ORs our flags after any engine recompute and marks dirty if the postfix changed a value. On restore, set the flag back to what `UpdateBlocking` computes alone (recompute by calling the engine's logic **without** our postfix contribution: track `engineValue` captured in the postfix). |
| S2 | **Cameras** under the user subtree | `CullCameras` (true) | Postfix on `CamerasManager.FillState` (`CamerasManager.cs:33`): if the camera's subject is culled, set `state.enabled = false`. On cull/uncull, mark the camera changed so `FillState` re-runs. **[verify]** that `MarkChangeDirty` triggers `RegisterChanged`. |
| S3 | **Reflection probes** under the user subtree | `CullReflectionProbes` (true) | `ReflectionProbeState` has no enabled field. Instead, postfix `RenderableComponent.IsRenderable`: when `__instance is ReflectionProbe` and the subject is culled, return false. That deallocates the renderable, then mark the probe changed. **[verify]** the deallocation path for probes. |
| S4 | **VRIK** | `SkipIK` (true) | Prefix on `VRIKAvatar.OnCommonUpdate` (`FrooxEngine.FinalIK/VRIKAvatar.cs:1000`) with `Priority.First`. It returns false when the subject is culled, **except while the subject holds something on an avatar hand grabber**: that grabber's holder rides the IK-driven hand bone (`AvatarToolAnchor`), so pausing IK would leave the held item where the hand was (found live). Otherwise it returns true and doesn't interfere (IkCulling decides). |
| S5 | **Dynamic bones** | `SkipDynamicBones` (true) | FrameBudget's pattern (`ref/mods/FrameBudget.Resonite/.../DynamicBonePatch.cs`): `Prepare` prefix decides and records the frame index per chain, and zeroes `_collisionMask` when skipping. `RunSimulation` and `FinishSimulation` prefixes read the flag. A chain with `IsGrabbed` is never skipped. Re-written in our code, not copied. |
| S6 | **Avatar ProtoFlux drives** | `SkipFluxDrives` (true) | Prefix on `ProtoFluxNodeGroup.RunNodeChanges`. It skips only if the group's owner subject is culled **and** the group is *drive-only* (every `IExecutionChangeListener` is a `FieldDriveBase<>` or `ReferenceDrive<>`), using FrameBudget's eligibility rule. The classification is cached per group by `RebuildCount`. Groups whose first node is under a **held-object exemption** (§6.4) are never skipped. |
| S7 | **Blendshape and visual drivers** | `SkipAvatarDrivers` (true) | Per-type `OnCommonUpdate` prefixes: `AvatarExpressionDriver`, `EyeManager`, `DirectVisemeDriver`, `DynamicVisemeDriver`, `LookAtUser`, `CopyGlobalTransform`, `AxisAligner`, `PositionAtUser`. They skip while culled. Each type is listed only after confirming its update writes drives or `RawOutput` only. **[verify]** the viseme drivers before including them. |
| S8 | **Viseme analysis** | follows S7 | Skip `VisemeAnalyzer.OnCommonUpdate` (and audio processing, **[verify]** `Process`) while culled. Voice playback is unaffected. |
| S9 | **Avatar SFX** | `MuteAvatarSfx` (true) | Postfix on the `AudioOutput.ShouldBeEnabled` getter: return false when the subject is culled **and** the output isn't the voice output. The voice output is identified as the `AudioOutput` that the subject's `AvatarVoiceSourceAssigner` targets (`TargetReference.Target.FindNearestParent<AudioOutput>()`), cached per avatar. Fallback when there's no assigner: an output whose source is the user's voice `AudioStream`. |
| S10 | **Voice** | `MuteVoice` (false) | When true, also set `IsAudioLocallyBlocked = true` through the S1 mechanism. That also stops voice decoding (`AudioStream.IsActive`). |

### 6.2 Risky (off by default; disabled while authority, §7)

| # | Subsystem | Setting (default) | Implementation and hazard |
|---|---|---|---|
| R1 | **Collision** | `CullCollision` (false) | Set `IsCollisionLocallyBlocked` via S1. Removes avatar colliders and hand-bone colliders. *Hazard:* world triggers evaluated on this client may fire differently. **Confirmed in testing:** tools that depend on the culled user's colliders don't work on this client while it's on; nothing else unexpected. |
| R2 | **ProtoFlux update nodes** | `SkipFluxUpdates` (false) | Prefix on `ProtoFluxNodeGroup.RunNodeUpdates` for groups owned by a culled subject (excluding held-object exemptions). *Hazard:* update logic that writes synced fields or does work on your behalf. |
| R3 | **ProtoFlux events and non-drive changes** | `SkipFluxEvents` (false) | Prefix on `RunNodeEvents` that **drops** the events: `EventDispatcher.ClearEvents()` and reset `_eventRegistered`. A plain skip would leave the group unscheduled forever, because event groups register once and the engine removes them after each dispatch. Dropped events are not replayed on uncull. With this on, S6 also skips non-drive-only continuous groups. *Hazard:* lost reactions to synced changes and dynamic impulses. |

**Settings descriptions** for R1–R3 must say: *"Can cause your client to behave differently from others.
Always disabled in worlds you host."*

### 6.3 Placeholder (decided 2026-11-11, `Placeholder.cs`)

A setting chooses the stand-in shown where a culled user is. Everything is local:
- local slots
- procedural meshes shared per world, in one local "placeholder assets" slot
- per-user materials

The slots are assigned to the engine's private `User._proxyAvatar` list. That keeps `HasProxyAvatar` true, so
the nameplate stays visible, and lets the engine's own `CleanupProxyAvatar` remove them.

| Style | Look | Draw calls |
|---|---|---|
| **EarsAndTail** | Floating ears at the head and a tail at estimated hip height, nothing in between. Species Cat / Fox / Wolf / Bunny, or Random (stable per user). Toon shaded. | ~3–4 |
| **Crystal** (default) | Spinning fresnel-glow gem (icosahedron) at the head, small shards at the hands | 3 |
| **ProfilePicture** | The user's profile picture on a quad at the head, always facing you (`LookAtUser`). Shows the placeholder colour until the picture loads. | 1 |
| **Spheres** | The engine's avatar-block proxy, unchanged | 3 |

- **Colour modes:** PerUser (stable pastel from the user ID, the default), PerformanceTier (green Excellent →
  red Very Poor, grey while unrated), or SingleColor (the inspector colour picker in mod settings). Tier
  colours update live as ratings change.
- **Idle animation:** on by default. Ears twitch and tails wag (`Wiggler`), crystals spin (`Spinner`).
- **Cat tail:** three real capsules (`CapsuleMesh.Height` is the *total* length) chained pivot to pivot. Other
  "capsules" use a radius-0.5 / height-1 capsule, which is a sphere, scaled into leaf and bushy shapes on purpose.
- **Tail placement:** the tail root sits on the user root and is placed under the head every tick, at 0.55 ×
  head height, 0.1 m behind, following the head's yaw.
- **Rebuilds:** changing style, species or animation rebuilds the placeholders of currently culled users.
- **Never gated:** local slots are never gated (I2), so `LookAtUser` and the animators on placeholders keep
  running even though they sit under a culled user.
- **Engine avatar block:** if the user is avatar-blocked by the engine, its own proxy is used and left alone.

### 6.4 Held-object exemption (always on)

Each tick, for culled subjects, walk the subject's `Grabber`s (registered on the `UserRoot`, including
avatar hand grabbers). **Every child of each grabber's holder slot is an exempt root.**

- `Grabber.GrabbedObjects` can't be used. It's a non-synced list that is only filled on the grabbing
  user's own client (found live in M3).
- The holder is read via the synced `_holderSlot` reference, never the `HolderSlot` getter, which
  creates a holder (a synced write) when one is missing.
- There's no avatar-root filter, because avatar hand grabbers keep their holder inside the avatar.
- **Equipped tools count too:** the children of each `InteractionHandler`'s synced `ToolHolder` (the
  "Tooltip Holder" on the avatar's `Tool Anchor`), plus `ActiveTool.Slot` if it sits elsewhere.
- Held or equipped items on holders inside the avatar keep the subject's IK running (S4 exception).
- If assets were unloaded (§10), any provider inside or referenced by a newly exempt item is reloaded.

- Every `IRenderable` under it gets `RenderingLocallyUnblocked = true`. The mod records which ones it set,
  and clears only those on release or uncull.
- Its colliders are exempt from R1. Implemented in the R1 path: a postfix on `Collider.EntityShouldBeActive`
  returns true for exempt colliders. This only matters when R1 is on.
- Its ProtoFlux groups are exempt from S6, R2 and R3.
- Its `AudioOutput`s are exempt from S9.

Exempt roots are re-scanned when `GrabbedObjects` changes (compared by count and identity each tick).

### 6.5 Restoring

Uncull reverses S1–S10, R1–R3, the proxy and the exemptions:
- Flags go back to their engine values, and the subtree is marked dirty once.
- Gates read precomputed bools, so they resume the next frame.
- IK and bones resume from their frozen pose. Expect a one-frame snap.
- Flux drives re-evaluate on their next change. **[verify]** whether to force `_dispatchAllChanged` so
  stale drive outputs refresh at once.

---

## 7. Host safety (HostGuard)

- `AllowRisky(world) = !world.IsAuthority`, evaluated every manager tick for the focused world, and
  immediately on focus change.
- When `AllowRisky` turns false while R1–R3 are applied: clear `IsCollisionLocallyBlocked` (subtree marked
  dirty), and drop the R2/R3 bools. This happens in the same tick, bypassing the transition cap.
- `HostSafetyActive` is published as state (§13), and the mod logs one info line per world: *"Host safety:
  risky culling disabled in <world>"*.
- Safe gates are unaffected.

---

## 8. Performance rating (AvatarRater)

### 8.1 When it runs

- When a subject's avatar root is first resolved, or when it changes.
- When an asset referenced by the avatar finishes loading (rating marked `Provisional` until all mesh and
  texture assets referenced by the avatar's renderers are available, or `RatingAssetTimeout`, default
  30 s, elapses).
- **Time-sliced:** at most `ScanComponentsPerTick` components (default 500) per tick across all scans.
  Results are cached per avatar root.
- **Scope:** the avatar root's subtree only. Tools, menus and held items aren't rated.

### 8.2 Static metrics

| Category | Metric | Source |
|---|---|---|
| Triangles | sum of triangle count over enabled `MeshRenderer`/`SkinnedMeshRenderer` | `Mesh.Asset.Data` (`MeshX`) **[verify]** member names |
| Draw calls | sum of material slots over enabled renderers | `Materials.Count` |
| Skinned meshes | count of enabled `SkinnedMeshRenderer` | |
| Bones | max bones on any skinned mesh | `MeshBoneCount` |
| Blendshapes | total blendshapes across skinned meshes (count on mesh) | `MeshX` / `BlendShapeWeights.Count` |
| Texture memory | sum over unique `IAssetProvider<ITexture2D>` on avatar materials of w×h×bpp×1.33 | `Texture2D.Size` and format **[verify]** the format → bpp map |
| ProtoFlux | node count under the avatar root | `ProtoFluxNode` components |
| Dynamic bones | count of `DynamicBoneChain` bones (sum of chain lengths) | |
| Lights | count, with shadow-casting lights counted ×3 | `Light.ShadowType` |
| Particles | count of `ParticleSystem` | |
| Cameras | count of enabled `Camera` | |
| Audio sources | count of `AudioOutput` excluding voice | |

### 8.3 Measured metric

`CpuMeter` accumulates `Stopwatch` ticks per subject from S4, S5, S6 and S7 (and R2/R3 when on), measured
only on frames where the gate *ran* the original. Reported as a moving average of ms per frame over
`CpuWindowSeconds` (default 10 s). While a subject is culled, the last visible-time value is kept and
labelled stale. A subject never seen visible has no CPU value, and the category is ignored for them.

IkCulling may skip IK for visible subjects. That lowers measured cost, which is correct, since that cost
genuinely isn't being paid.

### 8.4 Tiers and score

Tiers are **Excellent, Good, Medium, Poor, Very Poor**. A category's tier is the first band its value fits.

Bands calibrated on 2026-11-11 against 22 real Resonite avatars across two busy sessions (the original
VRChat-derived bands rated the first 7 all Very Poor). The second pass loosened draw calls, skinned meshes,
particles and measured CPU so that a typical avatar rates Good/Medium. Result on the 22: Excellent 2,
Good 6, Medium 6, Poor 7, Very Poor 1. They're stored as config strings so they can be tuned without a rebuild, in the
format `"a,b,c,d"` = upper bounds for Excellent/Good/Medium/Poor.

| Category | Excellent ≤ | Good ≤ | Medium ≤ | Poor ≤ |
|---|---|---|---|---|
| Triangles | 50k | 100k | 175k | 300k |
| Draw calls | 16 | 32 | 48 | 80 |
| Skinned meshes | 3 | 6 | 12 | 20 |
| Bones | 100 | 200 | 300 | 500 |
| Blendshapes | 100 | 200 | 400 | 800 |
| Texture memory (MB) | 75 | 150 | 300 | 500 |
| ProtoFlux nodes *(display only)* | 500 | 1000 | 2000 | 4000 |
| Dynamic bone bones | 32 | 64 | 128 | 256 |
| Lights (weighted) | 0 | 1 | 2 | 4 |
| Particle systems | 1 | 3 | 6 | 12 |
| Cameras | 0 | 0 | 1 | 2 |
| Audio sources *(display only)* | 4 | 8 | 16 | 32 |
| Measured CPU (ms) | 0.15 | 0.30 | 0.60 | 1.20 |

**Display-only categories** are shown in the breakdown but never set the tier or score:
- Audio sources: idle outputs cost almost nothing.
- ProtoFlux node count: it double-counts what measured CPU already captures.

**Overall tier** is the worst *tiered* category. The categories responsible are recorded for display.

**Numeric score:**
- Each category maps to 0–100, higher is better, piecewise-linear within its tier's band: Excellent
  80–100, Good 60–80, Medium 40–60, Poor 20–40, Very Poor 0–20 (tapering to 0 at 2× the Poor bound).
- The overall score is the minimum category score, so tier and score always agree.

**Threshold:**
- `PerformanceThresholdTier` (default `Poor`): culls subjects whose overall tier is this or worse.
- `UseNumericThreshold` (false) with `PerformanceThresholdScore` (default 40): when on, culls if the
  overall score is below the threshold, and the tier setting is ignored.
- Unrated or provisional subjects follow §5: unrated → culled. A provisional rating counts as rated.

---

## 9. Temporary uncull triggers (all off by default)

| Setting | Condition | Parameters |
|---|---|---|
| `UncullOnReach` | either local hand within `ReachRadius` (0.5 m) of the subject's head or hips | |
| `UncullWhenCameraLive` | `InteractiveCameraControl.IsLive` | applies to all culled subjects |
| `UncullOnPhoto` | a local photo capture starts: Harmony prefix on `MediaCaptureManager.TakePhoto` (private) | All culled subjects are unculled immediately and peek for `PhotoPeekSeconds` (2 s). The original call is skipped and re-invoked 3 frames later with the same arguments, so the restored avatars are rendering when the capture's async render runs. |
| `UncullOnLook` | subject's head within `LookDistance` (3 m) and within `LookAngle` (20°) of the local view direction | |

Peeking removes the cull (§6.5) without dwell. It returns to CULLED after the trigger clears plus
`PeekLingerSeconds` (1 s). Peek transitions bypass the transition cap.

---

## 10. VRAM unload (`ExperimentalUnloadAssets`, false), listed under Risky options

It sits with the Risky options because of the reload cost and pop-in, not because of any session discrepancy:
it's local only, so host safety doesn't force it off. It's not a default feature until (a) the actual GPU
memory drop is measured and (b) reload churn in a busy session is shown not to hitch. After that, the plan is
on by default for performance-culled users and off for distance-culled ones.

- **Applies to:** subjects continuously culled (not peeking) for ≥ `UnloadAfterSeconds` (60 s).
- **Which providers:** `StaticTexture2D` and `StaticMesh` providers located **inside the subject's avatar
  root**, whose every `AssetRef` referrer is also inside the user subtree. That check is done once at
  unload time through `AssetProvider.References`.
- **Mechanism:** call the provider's own `FreeAsset()` directly, and re-check every second, freeing again if
  a load already in flight or a new reference brought the asset back. On uncull, `MarkChangeDirty` →
  `RefreshAssetState` → `UpdateAsset` reloads it from the local cache. Both directions verified live.
  A postfix on the generic `AssetProvider<A>.ForceUnload` getter was tried first. Harmony applied it without
  error, but it never took effect (a shared-generic limitation), so it was removed.
- **Churn backoff:** laser and cursor visuals (`InteractionHandler.GetLaserRoots`) are never unloaded. They
  re-bind their textures whenever the user points at something new, and caused almost all of the 1,857
  re-frees seen in one session. Any other provider that reloads twice while its user stays culled is given up
  and left loaded.
- **Re-check safety:** before freeing a reloaded provider again, its referrers are re-checked. If anything
  outside the user, or a held/equipped item, now references it, it's given up and left loaded
  (`AssetGivenUp` in diagnostics). Otherwise a world object that started using the asset mid-cull would
  lose it within a second.
- **Scanning restores first:** starting a fresh rating scan while the subject's assets are unloaded reloads
  them first, so missing meshes and textures aren't counted as zero.
- **Avatar swap while unloaded:** the old avatar's state is dropped, so the new avatar gets its own delay and
  rating rescans resume.
- **Uncull while reloading:** the avatar appears progressively (pop-in). It's labelled experimental for
  this reason.
- **Freeing is per request (verified in source):** `StaticAssetProvider.FreeAsset` calls
  `asset.RemoveRequest(this)` on the engine-wide asset, so memory is only released when nothing else
  (another avatar, the world) uses the same asset URL.
- **Held objects** (including ones on avatar hand grabbers, inside the avatar root) and any provider they
  reference are never unloaded.
- **Not combined with the rating:** a re-rating needs loaded assets, so rescans are suspended while assets
  are unloaded and the cached result is used (otherwise the avatar would be under-rated and unculled).

---

## 11. Configuration keys (RML `ModConfigurationKey`)

Enums show as dropdowns in ResoniteModSettings. Lists are comma-separated user IDs (`U-...`).

| Key | Type | Default |
|---|---|---|
| `Enabled` | bool | true |
| `Mode` | enum Off/Distance/Performance/DistanceOrPerformance | Off |
| `CullDistance` | float m | 15 |
| `UncullMargin` | float m | 2 |
| `ScaleDistanceByUserSize` | bool | false |
| `DwellTime` | float s | 1 |
| `ExemptContacts` | bool | true |
| `ExemptContactsMutualOnly` | bool | true |
| `CullAfkUsers` | bool | false |
| `AlwaysShowUsers` / `AlwaysCullUsers` | string | "" |
| `PerformanceThresholdTier` | enum | Poor |
| `UseNumericThreshold` / `PerformanceThresholdScore` | bool / int | false / 40 |
| `Bands.<Category>` | string | §8.4 values |
| `CullCameras`, `CullReflectionProbes`, `SkipIK`, `SkipDynamicBones`, `SkipFluxDrives`, `SkipAvatarDrivers`, `MuteAvatarSfx` | bool | true |
| `MuteVoice` | bool | false |
| `CullCollision`, `SkipFluxUpdates`, `SkipFluxEvents` (Risky) | bool | false |
| `UncullOnReach` / `ReachRadius` | bool / float | false / 0.5 |
| `UncullWhenCameraLive` | bool | false |
| `UncullOnPhoto` / `PhotoPeekSeconds` | bool / float | false / 2 |
| `UncullOnLook` / `LookDistance` / `LookAngle` | bool / float / float | false / 3 / 20 |
| `PeekLingerSeconds` | float | 1 |
| `ExperimentalUnloadAssets` / `UnloadAfterSeconds` | bool / float | false / 60 |
| Advanced (hidden): `MaxTransitionsPerTick`, `EvalIntervalTicks`, `ScanComponentsPerTick`, `CpuWindowSeconds`, `RatingAssetTimeout` | | 2, 10, 500, 10, 30 |

Config changes apply on the next manager tick. Turning off a gate setting restores the affected systems
for all culled subjects.

---

## 12. Compatibility

- **IkCulling:** S4 uses `Priority.First`. When our prefix returns false, Harmony still runs later
  prefixes but the original is skipped, so IkCulling can't re-enable IK for a culled subject. For
  visible subjects we return true and IkCulling's prefix decides as it always has.
- **FrameBudget.Resonite:** not supported. If it's loaded, log a warning recommending it be removed
  (double gating of the same methods).
- **Engine avatar block:** composes correctly. Our flags OR with the engine's, and the proxy is only
  cleaned up if the engine doesn't want it (§6.3).
- **Game updates:** every gate resolves its target with `AccessTools` at load. A missing method disables
  that gate with a log line and doesn't stop the mod (I4).

---

## 13. State for the future facet

The core keeps a read-only snapshot, refreshed each manager tick. Nothing publishes it in v1, but its
shape is fixed so the facet bridge is just a publisher:

`CullSnapshot { world, hostSafetyActive, mode, subjects[] { userId, userName, state (Visible/Culled/Peeking/Unrated),
reasons[] (Distance/Performance/AFK/Override), distance, tier, score, provisional, worstCategories[],
categoryValues{}, cpuMs, cpuStale, exempt (Contact/Override) } }`

Overrides are written through one API, `CullManager.SetOverride(userId, Show|Cull|None)`, which updates
the config lists. The facet will use it too.

---

## 14. Performance budget of the mod itself

- **Per tick:** O(subjects) trigger evaluation every 10 ticks, plus grabber checks for culled subjects.
- **Per gate call:** one `ActiveUser` lookup, a CWT lookup and a bool read. No allocation, no LINQ.
- **Transitions:** one subtree `MarkChangeDirty`, capped per tick.
- **Rating scan:** ≤ `ScanComponentsPerTick` components per tick.
- **Target:** < 0.05 ms per frame average in a 30-user session, excluding transitions.

---

## 15. Testing

1. **Unit (offline):** trigger evaluation, hysteresis and dwell, tier and score mapping, band parsing,
   eligibility caching. Pure C# with no engine, the way FrameBudget split `Core` from `Resonite`.
2. **Live, single client (McpLink):** a fake user can't be spawned, so join a session with at least one
   other user and check:
   - flags via `reflect_get` on `User.IsRenderingLocallyBlocked`
   - renderer allocation (`IsRenderableAllocated` false)
   - the proxy exists (local slots under the head)
   - gate counters
   - `render_view` before and after
3. **Two-client invariant test (I1):** a second account in the same session. The second client must see
   no change on either side (avatar, held items, colliders, audio) through cull, uncull, host and
   non-host, and with every Risky option on as a guest.
4. **Host test (I3):** host a world with all Risky options on. Confirm they report disabled and that the
   collision flag isn't set.
5. **Failure test (I4):** force an exception in one gate (debug key). Confirm fail-open and self-disable.
6. **Performance:** compare FPS before and after enabling culling in a crowded session, alongside the
   avatar-block baseline (RESEARCH-AND-PLAN §9 Phase 0).

---

## 16. Milestones

| M | Contents | Done when |
|---|---|---|
| M1 | Skeleton, config, CullManager, Distance mode, contacts and overrides, S1 + proxy + held-object render exemption, S9/S10, HostGuard scaffolding | Distance cull works in a live session, and the two-client test passes |
| M2 | S2–S8, CpuMeter, IkCulling coexistence | Each gate verified live, with counters |
| M3 | AvatarRater, tiers and score, Performance and OR modes, unrated policy | Ratings match manual inspection on 5+ real avatars, bands calibrated |
| M4 | R1–R3 with host safety, temporary uncull triggers | Host test and two-client test pass with Risky options on |
| M5 | Experimental VRAM unload | VRAM drop observed, reload works, no shared-asset breakage |

---

## 17. Open items

- The Phase 0 measurement (avatar-block a crowd) is still recommended before M1, to set expectations.
- All **[verify]** items above get resolved in the milestone that introduces them.
- Tier bands are calibrated in M3.
