"""Record a performance trace through McpLink for culling A/B comparisons.

Usage: python -I tools/perf_record.py <label> [seconds=90] [interval=1.0]
Writes perf/<label>-<timestamp>.csv plus a .json summary (users, distances, cull state, averages).
Each sample is one run_batch call so the probe itself costs one update-thread hop per second.
"""
import sys, os, json, time, statistics, datetime

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from mcp import call  # noqa: E402

E = "type:FrooxEngine.Engine"
W = "Current.WorldManager.FocusedWorld."
FIELDS = [
    ("fps", E, "Current.PerfStats.FPS"),
    ("immediate_fps", E, "Current.PerfStats.ImmediateFPS"),
    ("frame_begin_to_submit_ms", E, "Current.PerfStats.FrameBeginToSubmitTime"),
    ("frame_update_handle_ms", E, "Current.PerfStats.FrameUpdateHandleTime"),
    ("external_update_ms", E, "Current.PerfStats.ExternalUpdateTime"),
    ("rendered_frames_since_tick", E, "Current.PerfStats.RenderedFramesSinceLastTick"),
    ("common_updates", E, W + "LastCommonUpdates"),
    ("changes", E, W + "LastChanges"),
    ("updated_nodes", E, W + "LastUpdatedNodes"),
    ("changed_nodes", E, W + "LastChangedNodes"),
    ("continuous_change_groups", E, W + "LastContinuousChangeNodeGroups"),
    ("node_events", E, W + "LastNodeEvents"),
    ("updated_drive_nodes", E, W + "LastUpdatedDriveNodes"),
    ("physics_active_bodies", E, W + "LastPhysicsActiveBodies"),
    ("collider_updates", E, W + "LastColliderUpdates"),
    ("moved_slots", E, W + "LastMovedSlots"),
]


def sample():
    ops = [{"tool": "reflect_get", "args": {"target": t, "path": p}} for _, t, p in FIELDS]
    raw = json.loads(call("run_batch", {"ops": ops}))
    results = raw.get("results") or raw.get("ops") or raw
    row = {}
    for (name, _, _), res in zip(FIELDS, results):
        r = res.get("result", res) if isinstance(res, dict) else res
        if isinstance(r, str):
            try:
                r = json.loads(r)
            except Exception:
                pass
        row[name] = r.get("value") if isinstance(r, dict) else None
    p = json.loads(call("perf", {}))  # separate call: inside run_batch it waits on other worlds and times out
    focused = next((w for w in p.get("worlds", []) if w.get("focus") == "Focused"), {})
    row["world_frame_ms"] = focused.get("frameDeltaMs")
    row["world_ups"] = focused.get("updatesPerSecond")
    row["world_users"] = focused.get("userCount")
    return row


def users_snapshot():
    u = json.loads(call("users", {}))
    local = next(x for x in u["users"] if x["isLocal"])
    lp = local["headPosition"]
    out = []
    for x in u["users"]:
        if x["isLocal"] or "headPosition" not in x:
            continue  # headless host has no head
        hp = x["headPosition"]
        d = ((hp["x"] - lp["x"]) ** 2 + (hp["y"] - lp["y"]) ** 2 + (hp["z"] - lp["z"]) ** 2) ** 0.5
        out.append({"name": x["name"], "present": x["present"], "distance_m": round(d, 1)})
    return sorted(out, key=lambda r: r["distance_m"])


def main():
    label = sys.argv[1] if len(sys.argv) > 1 else "run"
    seconds = float(sys.argv[2]) if len(sys.argv) > 2 else 90
    interval = float(sys.argv[3]) if len(sys.argv) > 3 else 1.0
    root = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "perf")
    os.makedirs(root, exist_ok=True)
    stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
    base = os.path.join(root, f"{label}-{stamp}")

    meta = {"label": label, "started": stamp, "users_start": users_snapshot()}
    try:
        meta["diagnostics_start"] = json.loads(call("call_method", {"target": "type:CrowdControl.Diagnostics", "method": "Report"})).get("returned")
    except Exception as e:
        meta["diagnostics_start"] = f"unavailable: {e}"

    rows, t0 = [], time.time()
    while time.time() - t0 < seconds:
        t = time.time()
        try:
            r = sample()
            r["t"] = round(t - t0, 2)
            rows.append(r)
        except Exception as e:
            print("sample failed:", e, file=sys.stderr)
        time.sleep(max(0.0, interval - (time.time() - t)))

    meta["users_end"] = users_snapshot()
    try:
        meta["diagnostics_end"] = json.loads(call("call_method", {"target": "type:CrowdControl.Diagnostics", "method": "Report"})).get("returned")
    except Exception as e:
        meta["diagnostics_end"] = f"unavailable: {e}"

    cols = ["t"] + [f[0] for f in FIELDS] + ["world_frame_ms", "world_ups", "world_users"]
    with open(base + ".csv", "w", encoding="utf-8") as f:
        f.write(",".join(cols) + "\n")
        for r in rows:
            f.write(",".join("" if r.get(c) is None else str(r.get(c)) for c in cols) + "\n")

    summary = {}
    for c in cols[1:]:
        vals = [r[c] for r in rows if isinstance(r.get(c), (int, float))]
        if vals:
            vs = sorted(vals)
            summary[c] = {
                "mean": round(statistics.mean(vals), 3),
                "median": round(statistics.median(vals), 3),
                "p5": round(vs[int(0.05 * (len(vs) - 1))], 3),
                "p95": round(vs[int(0.95 * (len(vs) - 1))], 3),
                "n": len(vals),
            }
    meta["samples"] = len(rows)
    meta["summary"] = summary
    with open(base + ".json", "w", encoding="utf-8") as f:
        json.dump(meta, f, indent=2)
    print(base)
    print(json.dumps({k: summary[k] for k in ("fps", "world_frame_ms", "world_users") if k in summary}, indent=1))


if __name__ == "__main__":
    main()
