# CrowdControl: research findings and plan

*Written 2026-11-11 from the decompiled build in `ref/` and a live look at an avatar through McpLink.
File references point into `ref/FrooxEngine/` unless noted otherwise.*

---

## 1. Summary

- **Feasible, and most of the hard part already exists in the engine.** Resonite's *avatar block* is a
  purely local render cull, gated on three per-user flags that every renderer checks. A mod can set those
  flags without touching any synced state, which gives us **the full render cull with no discrepancy risk**.
- **The render cull alone covers the largest cost.** When a renderer is disabled its renderable is
  deallocated, so Renderite stops drawing, skinning and updating blendshapes for it.
- **CPU-side culling is also feasible but needs per-system Harmony gates.** IK, dynamic bones, avatar
  ProtoFlux, cameras and reflection probes aren't covered by blocking. Each one can be gated, with
  different risk levels (table in §3).
- **Not achievable client-side:** network receive/decode of the user's sync data, and download/decode of
  their avatar assets (it happens before we can rate them). VRAM is not freed by hiding renderers. That
  would need a separate, riskier forced-unload step.
- **The performance rating is buildable.** Triangles, bones, blendshapes, material slots, texture
  dimensions, ProtoFlux node counts and component counts are all readable. A measured CPU cost per user
  (timing the gates we install) is a cheap, more honest add-on.
- **Gains are unmeasured.** There's no per-object render timing on this build. **§9 Phase 0** gives a
  15-minute experiment that measures the upper bound of the render cull before any code is written.

---

## 2. How blocking works

There are two block types (`BanManager.cs:110`, `:118`). Both are stored in `UserRestrictionsSettings`.

| | Avatar block | Mutual block |
|---|---|---|
| Rendering | hidden | hidden |
| Audio | kept | muted |
| Collision | kept | disabled |
| Network effect | **none** | writes `LocalUser.blockUsers` (a **synced** list). The other side sees it, and if they're host they kick you (`User.cs:1729-1733`). |
| Placeholder | proxy spheres on head and hands | none |

**Key code: `User.UpdateBlocking` (`User.cs:1721`)**
1. Recomputes `IsRenderingLocallyBlocked` / `IsAudioLocallyBlocked` / `IsCollisionLocallyBlocked`
   (private setters, `User.cs:749-753`).
2. If any changed: `Root.Slot.ForeachComponentInChildren(c => c.MarkChangeDirty())`, so every component
   re-evaluates.
3. Avatar block: `SetupProxyAvatar()` (`User.cs:1803`) adds **local** slots (`AddLocalSlot`) under the
   head and hands with a sphere each, and sets `RenderingLocallyUnblocked = true` on them so they survive
   the block.

**Who reads the flags.** Every check is keyed on `Slot.ActiveUser` (the user whose `UserRoot` contains the
slot) and skips local slots:
- Rendering: `MeshRenderer.ShouldBeEnabled` (`MeshRenderer.cs:95`, inherited by `SkinnedMeshRenderer`),
  `Light`, `TextRenderer`, `Canvas`, `GaussianSplatRenderer`, `PhotonDust.ParticleSystem`.
- Audio: `AudioOutput` (`AudioOutput.cs:99`) and `AudioStream.IsActive` (`AudioStream.cs:77`, which stops
  voice decoding).
- Collision: `Collider.EntityShouldBeActive` (`Collider.cs:115`) and `DynamicBoneChainManager`
  (`:509`, hand colliders for bone interaction).
- `AvatarNameplateVisibilityDriver` (`:36`) hides the nameplate of a render-blocked user **unless**
  `HasProxyAvatar` is true.

**What this means for the mod.** We copy avatar block, not mutual block. We set the flags directly
(`AccessTools.PropertySetter`), mark the subtree dirty, and add a postfix on `UpdateBlocking` that ORs our
cull state back in whenever the engine recomputes. We never call `BanManager.*`: it persists, and the
mutual variant is visible to others.

---

## 3. What a remote avatar costs on your client, and what can be culled

Systems are ordered roughly by expected cost. "Risk" means the risk of your client disagreeing with
the session.

| System | Runs on your client for remote users? | Mechanism to cull | Risk | Notes |
|---|---|---|---|---|
| **Skinned and static mesh rendering** (draw calls, GPU skinning, blendshapes, shadow passes) | Yes, in Renderite | Rendering flag (engine already does this) | **None** | Disabled renderers are deallocated (`SkinnedMeshRendererManager.cs`), so bone and blendshape uploads stop too. Probably the biggest single win. |
| Lights (especially shadow-casting), particles, text, UIX canvases | Yes | Rendering flag | None | Already covered by the engine. |
| **Cameras on avatars** (mirrors, render-texture effects) | Yes, full extra render passes | Harmony postfix on `CamerasManager.FillState`: force `state.enabled = false` (`CamerasManager.cs:33`) | Low | **Not covered by blocking.** Rare but very expensive when present. |
| Reflection probes on avatars | Yes | Same pattern on `ReflectionProbesManager.FillState` (`:74`) | Low | Verify that it carries an `enabled` field. |
| **VRIK** (`IK.SolveIK()` every frame) | Yes: `if (!IsEquipped \|\| !IsUnderLocalUser) IK.Target?.SolveIK();` (`FrooxEngine.FinalIK/VRIKAvatar.cs:1002`) | Prefix on `VRIKAvatar.OnCommonUpdate` (IkCulling's approach) | Low | Pose freezes. Bone transforms are drives, so this is local only. Head and hand slots still follow the user's streams, so a placeholder on them still moves. |
| **Dynamic bones** | Yes, simulated locally (threaded) | Gate `DynamicBoneChain.Prepare`/`RunSimulation`/`FinishSimulation` (FrameBudget's approach) | Low | Skip whole ticks only. Never gate a chain someone is grabbing. |
| Avatar ProtoFlux, continuous drives (`RunNodeChanges`) | Yes | Prefix on `ProtoFluxNodeGroup.RunNodeChanges`, only for groups where **every change listener is a drive** | Low | FrameBudget's "V1 eligible" rule (`ref/mods/FrameBudget.Resonite/.../ProtoFluxGroups.cs`). Drives are local. |
| Avatar ProtoFlux, update nodes (`RunNodeUpdates`) | Yes | Prefix on `RunNodeUpdates` | **Medium** | May write synced fields or do local work *for you* (e.g. head-pat detection running on your side). Off by default, opt-in "aggressive". |
| Avatar ProtoFlux, events (`RunNodeEvents`) | Yes | Prefix on `RunNodeEvents` | **Medium-high** | Reactions to synced changes and dynamic impulses. Can break host-authoritative logic **if you are host**. Opt-in, and forced off when the local user is host. |
| Expression, eye and viseme drivers (`AvatarExpressionDriver`, `EyeManager`, `VisemeAnalyzer`, viseme drivers) | Yes | Per-type `OnCommonUpdate` prefixes (FrameBudget lists the first two) | Low | They only drive blendshapes, which are invisible once culled. |
| Misc. drivers (`LookAtUser`, `CopyGlobalTransform`, ...) | Yes | Same per-type gate | Low | Small individually. Gate a curated list, not all components. |
| Avatar audio (SFX) | Yes | Audio flag, or a prefix on `AudioOutput`'s active check that spares the voice source | None (local) | Option. |
| **Voice** | Yes (Opus decode plus spatialization) | Audio flag | None (local) | Should stay on by default, since culling someone shouldn't mute them. |
| Avatar colliders | Yes (Bepu physics) | Collision flag | **Medium** | Off by default. World triggers that test avatar colliders on your client could fire differently. Cheap to leave on. |
| Network receive and decode of their sync data and streams | Yes | **Not cullable** | n/a | The host relays everything. Turning it off client-side would desync you. |
| Avatar asset download, decode and VRAM | Yes | **Not cullable by hiding.** Providers stay loaded while any `AssetRef` points at them (`AssetProvider.cs:112-133`). | High | Optional future: force-unload providers owned by a culled avatar. Brings re-load pop-in, interacts with shared assets, and it's too late anyway (already loaded by the time we can rate). |

### Rejected approach: overriding slot activation locally

Patching `Slot.IsActive` to report a culled user root as inactive would stop *everything* in one move.
It's rejected because:
- `IsActive` is one of the hottest properties in the engine.
- Deactivation fires `OnDeactivated` on every component, and some of those write synced state: grabbables
  release, ProtoFlux deactivation events run.
- That's exactly the kind of discrepancy we're avoiding. Per-system gates are more work but each one can
  be reasoned about.

---

## 4. Discrepancy hazards and mitigations

1. **Held world objects get culled with the user.** Anything under a `UserRoot`, including a world pen or
   gun they're holding, inherits `ActiveUser`. The engine accepts this for avatar block. Mitigation:
   optionally exempt grabbed objects that aren't part of the avatar by setting
   `RenderingLocallyUnblocked = true` on their renderers, and skip flux gating for them. Their tool logic
   normally runs on the holder's client, so render exemption is the main need.
2. **The user root holds more than the avatar.** It also contains context menus, tools and the photo
   camera (seen live: `Photo Capture` sits under the user root). Culling hides them locally, which is
   fine, but the rating must only score the **avatar** (`AvatarManager` / avatar object root), not
   transient tools.
3. **You are host.** See "Host safety" below.
4. **Collision-dependent world logic.** Keep collision on by default.
5. **Interacting with a culled user** (grabbing, lasering, touching their avatar) doesn't work locally
   while they're culled. Hysteresis and the interaction-radius exemption (FrameBudget's `InteractRadius`)
   reduce surprises.
6. **Photos and streams** show culled users missing. Possible option: uncull while the local camera is
   live (`User.isLive`).
7. **Transitions cost a spike.** `MarkChangeDirty` runs over thousands of components (the avatar I sampled
   had ~4,000 under the user root). Use hysteresis and a minimum dwell time, and spread transitions
   across frames.

### Host safety

When the local user hosts a world, that client is the authority (`World.IsAuthority` / `LocalUser.IsHost`).
Logic that other clients defer to the host may then run only on your machine, so skipping it on your
client skips it for everyone.

- Every gate is tagged with a risk class: **Safe** (purely local output: rendering flag, cameras/probes,
  IK, dynamic bones, drive-only ProtoFlux, blendshape drivers) or **Risky** (ProtoFlux updates/events,
  collision, anything else that can write synced state or feed world logic).
- A `HostGuard` evaluates per world, since you can host one world and be a guest in another. While the
  local user is the authority for a world, Risky gates are hard-disabled in that world, whatever the
  config says. Safe gates keep working.
- It re-checks on world focus change and on each manager tick (cheap). If a risky gate is turned off while
  a user is culled, the affected systems are restored right away (collision flag cleared and the subtree
  marked dirty; ProtoFlux simply resumes).
- The UI shows when host safety is overriding the user's settings.

---

## 5. Cull triggers

- **Mode:** `Off` / `Distance` / `Performance` / `Distance + Performance` (performance threshold applies
  only beyond some distance, or both conditions independently; to be decided in the spec).
- **Distance:** `User.DistanceToLocalUserHead` already exists (`User.cs:247`). Optionally scale by the
  user's root scale, as IkCulling does. Use hysteresis (cull at D, uncull at D minus a margin) plus a
  dwell timer.
- **Contacts exempt:** `Engine.Cloud.Contacts.IsContact(userId, mutuallyAccepted)`
  (`ref/SkyFrost.Base/SkyFrost.Base/ContactManager.cs:170`).
- **Always exempt:** the local user, headless users, users in unfocused worlds (they don't render anyway).
- **Optional:** cull away (AFK) users (`IsPresentInWorld`), and a manual per-user override list (always
  show / always cull).

---

## 6. Performance rating design

**Inputs** come from a time-sliced scan of the avatar subtree. They're re-scanned when the avatar changes
or its assets finish loading. Everything listed is readable today; McpLink's `renderer_info`/`mesh_info`
pull the same data.

| Category | Metrics |
|---|---|
| Meshes | total triangles, skinned vertex count, **material slots (draw calls)**, skinned renderer count, bones per skin, blendshape count and *active* blendshapes |
| Textures | unique textures on avatar materials, estimated VRAM (w × h × bpp × 1.33 for mips) |
| Materials | count, transparent/alpha-blend share (overdraw), expensive shaders |
| ProtoFlux | node count, groups registered for continuous updates and changes, update-node count |
| Other | dynamic bone chains and bones, lights (shadowed weighted heavily), particle systems, **cameras**, reflection probes, audio sources, colliders |

**Scoring.**
- Each metric maps to a per-category tier, using bands like VRChat's ranks: Excellent / Good / Medium /
  Poor / Very Poor.
- The overall rating is the worst category, with a weighted score as tiebreaker.
- The user's threshold is a tier ("cull Poor and worse"), optionally with an advanced numeric score.
- Reuse the cost model in `../ResoniteRendererMetricsCounter/src/Scanner.cs` for render weight, so the two
  mods agree.

**Measured component (recommended add-on).** The gates we install already sit on IK, dynamic bones and
ProtoFlux. Timing them per user (`Stopwatch` in prefix and postfix, as FrameBudget does) gives a real
"CPU ms per user" number. Static counts stay the primary signal because measured cost disappears once a
user is culled.

**Timing problem.** A newly joined user renders before they're rated. Option: treat "unrated" as culled
when in performance mode, and reveal once scored. Either way it's a user setting.

---

## 7. Placeholder (baseline, details for later)

The baseline is the engine's own proxy: local spheres on head and hands, `RenderingLocallyUnblocked`. Two
reasons to set the private `User._proxyAvatar` list (reflection) instead of keeping our own:
- `HasProxyAvatar` becomes true, so **nameplates stay visible**.
- Cleanup interplays with the engine.

Later options: a capsule or silhouette scaled to user height, a tint by rating tier, a "tap to reveal"
interaction, a rating label.

---

## 8. Overlap with installed mods

> **Decided (§10):** ignore FrameBudget. Coexist with IkCulling, with our cull taking priority.

- **IkCulling** already distance-culls VRIK. Two prefixes on `VRIKAvatar.OnCommonUpdate` coexist (either
  returning false skips the update), but the configuration gets confusing. Options: document "disable
  IkCulling's distance mode", or let our gate defer when it's present.
- **FrameBudget.Resonite** gates dynamic bones, avatar ProtoFlux drives and six component types by an
  avatar LOD. Our gates on the same methods would stack, which is fine since both skip, but its per-tick
  stats would be skewed. Decide whether this mod *replaces* FrameBudget's avatar features or treats
  "culled" as an extra LOD level alongside it.

---

## 9. Plan

### Phase 0: measure before building (no code)
1. In a busy session, note FPS (and FrameBudget/MetricsCounter readings if available).
2. **Avatar-block** 5–10 users from the user list, which is exactly the planned render cull, and note
   FPS again. Unblock afterwards.
3. Optionally, with IkCulling's distance set very low, compare again to get the IK share.

This gives an upper bound for Phases 1–2 within minutes. If blocking a crowd gives little, the mod isn't
worth it. If it gives a lot, it is.

### Phase 1: core local cull (MVP)
- RML mod skeleton, mirroring the sibling csproj, with config via ResoniteModSettings.
- `CullManager`: per focused world, per remote user state machine (Visible ⇄ Culled) with hysteresis,
  dwell and frame-spread transitions.
- Distance trigger, contacts exemption, global off switch.
- Apply via the rendering flag and the `UpdateBlocking` postfix. Optional audio flag that keeps voice.
  Collision stays off by default.
- Engine proxy placeholder through `_proxyAvatar` (nameplate kept).
- Camera and reflection-probe `FillState` gates.

### Phase 2: CPU gates
- VRIK, dynamic bones, drive-only ProtoFlux, the curated driver list. Port FrameBudget's proven
  eligibility logic.
- Held-object exemption.
- Coexistence handling for IkCulling and FrameBudget.

### Phase 3: performance rating
- Time-sliced avatar scanner, tiers, threshold, "unrated" policy, per-user measured CPU ms.
- An in-world panel listing users, rating breakdown, cull state and manual overrides.

### Phase 4: optional or aggressive
- Opt-in ProtoFlux update and event gating and collision culling (never as host).
- Experimental forced asset unload for long-culled avatars (VRAM), off by default.
- Temporary uncull triggers (reach, live camera, photo, look up close).

### Later
- Facet UI and the state bridge it needs.
- Placeholder design.

### Verification approach
- Use McpLink to read the flags (`reflect_get` on `User.IsRenderingLocallyBlocked`), renderer allocation
  state and gate counters.
- Run `render_view` from another viewpoint to confirm the proxy appears.
- **Two-client test** (a second account or alt in the same session) to confirm nothing changes on the
  other side. This is the only real proof of "client-side only".

---

## 10. Decisions (interview, 2026-11-11)

These override anything earlier in this document that disagrees.

**Platform and config**
- **Loader:** RML. Works under plain RML and MonkeyLoader's RML layer.
- **Settings:** all of them live in mod settings (ResoniteModSettings). A user-friendly **facet** comes
  later. Design the core so per-user state and ratings are easy to publish (e.g. local dynamic variables in
  userspace), but don't build that bridge in v1.
- **Per-user overrides:** two user-ID lists in mod settings ("always show", "always cull"). The facet will
  drive them later.

**Other mods**
- **FrameBudget.Resonite:** ignore it. It's the user's prototype and will be retired once this mod works.
  No compatibility work.
- **IkCulling:** must coexist, and our decision takes priority *for users we cull*. Our
  `VRIKAvatar.OnCommonUpdate` prefix runs first (high Harmony priority) and always skips IK for culled
  users. For users we show, we don't interfere, so IkCulling's own view/distance rules still apply.

**Cull triggers**
- **Combining distance and performance:** OR. Culled if beyond the distance *or* over the performance
  threshold.
- **Distance scaling by user size:** option, off by default (plain meters).
- **AFK users:** cull option, off by default.
- **Unrated users in performance mode:** start culled, and are revealed once rated under the threshold.
- **Temporary uncull triggers:** all optional and off by default:
  - your hand reaching within a radius of the user
  - the interactive camera or stream being live
  - taking a photo (brief uncull)
  - looking at them up close (within a distance and view cone)

**What culling does**
- **Audio:** keep voice, mute avatar and held-item SFX by default. Both are configurable.
- **Held world objects:** stay visible. Grabbed objects that aren't part of the avatar get
  `RenderingLocallyUnblocked`, and our ProtoFlux gates skip them.
- **Risky options** (collision culling, ProtoFlux update/event skipping): included, off by default, with
  warnings in their descriptions, and hard-disabled in worlds you host (Host safety, §4).
- **VRAM unload:** part of the main plan as an **experimental** feature, off by default. Assets of avatars
  culled for longer than a set time are force-unloaded and reloaded on uncull.
- **Placeholder:** the engine's proxy spheres (head and hands, nameplate kept) for v1. A real design
  comes later.

**Performance rating**
- **Overall tier:** the worst category, like VRChat ranks.
- **Measured CPU time per user:** one rating input. It's only measurable while the user is visible, so
  the last measured value is kept while they're culled.
- **Threshold:** both a tier dropdown (default) and an advanced numeric override. Proposed numeric score:
  0–100 per category, overall = the worst category's score, so tier and number never disagree.

**Defaults I'll propose in the spec** (easy to change):
- cull distance 15 m, uncull margin 2 m
- minimum 1 s in a state before switching
- reach radius 0.5 m
- "look up close" 3 m within a 20° cone
- photo uncull lasts 2 s

### Still open
- **Phase 0 measurement:** avatar-block a crowd and compare FPS to decide whether the mod is worth a full
  spec.
- Exact tier bands for each rating category. They'll be proposed in the spec, ideally calibrated against
  a few real avatars.
