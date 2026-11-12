# CrowdControl

*Formerly FullLocalCulling (renamed 2026-11-11). The project folder keeps its old name. `CrowdControl.dll` is installed,
the old DLL has been removed from `rml_mods`, and settings were copied to `rml_config/CrowdControl.json` (the old
`FullLocalCulling.json` is left in place). Not yet seen loading in-game.*

*Auto-loaded project guide for Claude sessions in this folder. Keep it short and current.*

A Resonite mod (RML, loaded through MonkeyLoader's RML compatibility layer like the user's other mods)
that **culls other users' avatars on the local client only**, to save frame time in crowded sessions.

**Status:** M1 and M2 verified live (cull/uncull, proxy, IK/bones/flux/driver/SFX gates skipping). M3
(performance rating in `src/Rating/`, held-object exemption via grabber holder slots, `Diagnostics.Report()`) is
installed and verified rating one avatar live. Held-object release fix installed, not yet re-verified. Tier bands calibrated against 7 real avatars
(audio sources and ProtoFlux node count are display-only); installed. M4 (Risky collision/flux-update/flux-event gates under host safety, temporary uncull triggers incl.
photo) installed, not yet verified live. Held-item IK fix, equipped-tool exemption and M5 (experimental VRAM unload via direct `FreeAsset()`, `AssetUnloader.cs`)
verified live (unload after 60 s, every referenced provider reloads on uncull; equipped ProtoFlux Tool stays
rendered with IK kept). VRAM unload now lives under Risky options (local only, not host-gated); re-unload referrer check and avatar-swap reset
installed. **Two-client test done by the user:** nothing unexpected; with Risky collision on, tools that need the culled
user's colliders don't work locally (expected). Busy-session A/B: median engine FPS 35 → 67 with 18 users culled
(`perf/`). VRAM churn fixed (laser visuals excluded, reload backoff). Placeholder styles (Crystal default, EarsAndTail, ProfilePicture, Spheres) with colour modes installed, not yet
seen in-game. Not yet verified: photo trigger, reach/look/camera triggers, host-safety turning Risky options
off in a hosted world. On-change (non-continuous) ProtoFlux drive groups are never gated, by design.

**Live readout:** `python -I tools/mcp.py call_method '{"target":"type:CrowdControl.Diagnostics","method":"Report"}'`
lists each user's cull state, reasons, distance, CPU, held objects, rating breakdown and gate skip counts.

**Threading rule (learned from a crash):** never mutate the world at `RefreshStage.RefreshBegin`. The tick is
queued with `World.RunSynchronously` (see `Patches/WorldRefreshPatch.cs`), the same path the engine uses for blocking.

**Installing:** Resonite locks `rml_mods/CrowdControl.dll` while running. The user must fully exit, and
`Renderite.Host.exe` (which hosts the engine) can linger, so check with `tasklist` before copying. **[SPEC.md](SPEC.md) is the source of truth for
implementation.** Background, evidence and the interview decisions are in
[RESEARCH-AND-PLAN.md](RESEARCH-AND-PLAN.md).
Not a git repo yet. Commit only when asked.

## Goals

1. **Client-side only.** Culling must never write synced state, so other users see no change. Never write
   synced fields (`Enabled`, `Slot.ActiveSelf`, `blockUsers`, ...) and never call `BanManager.*Block*`,
   which persists to settings and, for mutual blocks, tells the host.
2. **Disable as much of a culled user as is safe:** rendering, IK, dynamic bones, avatar ProtoFlux,
   cameras/probes, and optionally audio and collision. Do it without making this client disagree with the
   session (see "Discrepancy rules" below).
3. **Cull modes:** Off / Distance / Performance (maybe Distance + Performance). Contacts can be exempt.
4. **Performance rating:** score each remote avatar from its meshes, textures, materials, ProtoFlux and
   other heavy components. The user sets a threshold, and avatars above it are culled.
5. **Placeholder:** a local-only stand-in where a culled user stands (details still open; the engine's
   avatar-block proxy is the baseline).
6. **Worth it?** After the research is reviewed, decide whether the expected gain justifies a full spec.

## Core mechanism (verified in decompiled source)

- Resonite's **avatar block** is already a local cull: `User.IsRenderingLocallyBlocked`, `IsAudioLocallyBlocked`
  and `IsCollisionLocallyBlocked` (private setters) are read by `MeshRenderer`/`SkinnedMeshRenderer`, `Light`,
  `TextRenderer`, `Canvas`, `GaussianSplatRenderer`, `ParticleSystem`, `AudioOutput`, `AudioStream`, `Collider`
  and `DynamicBoneChainManager`, all keyed on `Slot.ActiveUser`. `User.UpdateBlocking` sets the flags, then
  calls `MarkChangeDirty()` on every component under the user root. `SetupProxyAvatar` adds local spheres
  with `RenderingLocallyUnblocked = true`.
- The mod sets those flags itself (reflection on the setter) and post-patches `UpdateBlocking` so the
  engine's recompute doesn't clear them. Everything else (VRIK, dynamic bones, ProtoFlux, cameras,
  probes) needs its own Harmony gates. See the plan.

## Discrepancy rules

- Gate only work whose output is **local**: drives, renderer state, `RawOutput`, IK and bone transforms.
- ProtoFlux: skipping `RunNodeChanges` on groups whose listeners are all drives is safe. Skipping
  `RunNodeUpdates` or `RunNodeEvents` is "aggressive" and off by default, and disabled when the local user is host.
- **Host safety:** every gate is classed Safe or Risky. While the local user is the authority for a world
  (`World.IsAuthority`), Risky gates are hard-disabled in that world regardless of config.
- Anything under a user root is culled together, **including world objects they are holding**.
  Handle that explicitly.
- Never cull: the local user, headless users, local slots (`Slot.IsLocalElement`), userspace.

## Layout and build (planned; mirror ../ResoniteRendererMetricsCounter)

- `src/` mod project (`src/CrowdControl.csproj`): net10.0 plain csproj referencing the install's DLLs. `ResonitePath` defaults to
  `E:\Program Files (x86)\Steam\steamapps\common\Resonite`. Build with `dotnet build src -c Release`, and add
  `-p:InstallMod=true` to copy into `rml_mods`.
- `ref/` decompiled reference (from `ilspycmd`, regenerable, not source): `FrooxEngine/`, `SkyFrost.Base/`,
  and `mods/` (prior art: `IkCulling`, `FrameBudget.Resonite`, `ResoniteMetricsCounter`,
  `ResoniteRendererMetricsCounter`). Search it with grep; regenerate after game updates:
  `ilspycmd -p -o ref/FrooxEngine "<Resonite>/FrooxEngine.dll" -r "<Resonite>"` (PowerShell; the global tool is
  a `.cmd` shim, so it isn't on Git Bash's PATH).
- `tools/mcp.py`: direct McpLink HTTP client. Run `python -I tools/mcp.py <tool> '<json>'`, or `@file.json` for args.

## Environment notes

- McpLink's `eval` is **not installed** (no `McpLink_libs`). Use the structured tools (`find_components`,
  `renderer_info`, `call_method`, `reflect_get`, ...).
- **IkCulling** (widely used) must coexist. Our VRIK prefix runs first and skips IK for users we cull.
  Users we show are left to IkCulling. **FrameBudget.Resonite** is the user's retired prototype: ignore
  it (its decompile in `ref/mods/` is only prior art).
- Implementation decisions from the interview are in RESEARCH-AND-PLAN.md §10 and take precedence.
- `Engine.PerfStats.RenderTime` is `-1` on this build (see the sibling project), so there is no
  per-object render timing. Render costs are model estimates.
- Don't restart the game without asking.

# Resonite / McpLink
@CLAUDE-MCPLINK.md
