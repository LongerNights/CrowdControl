# CrowdControl

A [Resonite](https://resonite.com) mod that culls other users' avatars **on your client only**, to save frame time
in crowded sessions. Nothing is written to synced state, so other users see no change.

Avatars can be culled by distance, by a performance rating (triangles, draw calls, bones, textures, ProtoFlux and
more, with a tier or numeric threshold), or both. Culled users are replaced by a local placeholder (crystal, ears and
tail, profile picture, or spheres), and their IK, dynamic bones, ProtoFlux, cameras, probes and optionally audio and
collision are skipped too. Held and equipped items stay visible. Optional Risky features (collision, ProtoFlux
update/event skipping, VRAM unload) are switched off automatically when you are the session host.

In one busy-session test, culling 18 users raised median engine FPS from 35 to 67.

Runs through [ResoniteModLoader](https://github.com/resonite-modding-group/ResoniteModLoader) (or MonkeyLoader's
RML compatibility layer) and coexists with IkCulling.

## Build

```
git clone https://github.com/LongerNights/CrowdControl
```

```
dotnet build src -c Release                      # builds src/bin/Release/net10.0/CrowdControl.dll
dotnet build src -c Release -p:InstallMod=true   # also copies it into rml_mods
```

`ResonitePath` defaults to `E:\Program Files (x86)\Steam\steamapps\common\Resonite`; override it with
`-p:ResonitePath=<your install>`. Resonite must be closed to install (it locks the DLL).

## Docs

- [SPEC.md](SPEC.md): implementation spec (source of truth)
- [RESEARCH-AND-PLAN.md](RESEARCH-AND-PLAN.md): background, evidence and design decisions
- [CLAUDE.md](CLAUDE.md): project guide for AI-assisted development

Status: experimental. Some triggers (photo, reach, look, camera) and host-safety behaviour in hosted worlds are not
yet verified live.

## License

[MIT](LICENSE)
