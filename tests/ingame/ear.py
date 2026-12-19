"""Ear adaptation levels of Raytraced Audio (Linux), SE-2862.

On Earth in RemoteAPITestEarthPlanet the character gets out of the cockpit,
stands still for 30 s, walks 4 m back and forth in first person for 20 s,
then stands in third person for 30 s and runs a grinder held up to the sky
for 4 s. The game's own mix (Remote's --audio-file) and the plugin's capture
are recorded; their power is summed, so the numbers are the whole mix the
player hears.

Prints, in dBFS:
- steps: the median of the loudest 50 ms of each 0.5 s while walking, in
  the first 3 s and in the last 10 s of the walk;
- grinder: the level of its first 0.5 s and of 2.5 to 3.5 s.
and writes them to <appdata>/ear-<case>.json.

Options (environment):
    RIG_CASE=name          a label for the run (default: default)
    RIG_PLUGIN_OFF=1       the plugin's Enabled is false: the game alone
    RIG_EAR=on,cut,boost   the ear settings written to the plugin's config,
                           for example 0,0,0 (off) or 1,12,0; unset: the
                           plugin's defaults

Run from the workspace root (~/ws/se):

    uv run --project ~/.claude/skills/se-remote python \\
        se1/plugins/se-raytraced-audio/tests/ingame/ear.py

Expects the instance prepared as described in tests/ingame/README.md.
"""

import json
import os
import signal
import statistics
import subprocess
import sys
import threading
import time
from pathlib import Path

os.environ.setdefault("RIG_WORLD", "RemoteAPITestEarthPlanet")
sys.path.insert(0, str(Path(__file__).parent))
from rig import CLIENT, DATA, WORKSPACE, slot_env, stage_world  # noqa: E402
from se_remote import RemoteAPI  # noqa: E402
from tools import (  # noqa: E402
    PLUGIN_OFF,
    Track,
    db,
    first_person,
    look_up,
    window_power,
    write_config,
)

CASE = os.environ.get("RIG_CASE", "default")
EAR = os.environ.get("RIG_EAR")
CAPTURE = DATA / "capture.wav"
GAME_WAV = DATA / "game.wav"
QUIET_S = 30


def configure():
    write_config()
    if EAR and not PLUGIN_OFF:
        on, cut, boost = EAR.split(",")
        (DATA / "Storage" / "RaytracedAudio.cfg").write_text(
            '<?xml version="1.0" encoding="utf-8"?>\n<Config><Enabled>true</Enabled>'
            f"<EarAdaptation>{'true' if on == '1' else 'false'}</EarAdaptation>"
            f"<EarMaxCut>{cut}</EarMaxCut><EarMaxBoost>{boost}</EarMaxBoost></Config>\n"
        )


def main() -> int:
    slot = slot_env()
    world = stage_world(slot["client_id"])
    configure()
    CAPTURE.unlink(missing_ok=True)
    GAME_WAV.unlink(missing_ok=True)
    env = dict(os.environ)
    env.update(RAYTRACED_AUDIO_NULL_OUTPUT="1", RAYTRACED_AUDIO_CAPTURE=str(CAPTURE))
    cmd = [
        str(WORKSPACE / "testing/parallel-test-work/run-test.sh"),
        "se1",
        "6",
        "--",
        str(CLIENT / "Interim.bin"),
        "-multiInstance",
        "-noprompt",
        "-noupdate",
        "-nosplash",
        "-sources",
        "-lazySteam",
        "--no-steam",
        "-appdata",
        str(DATA),
        "--client-id",
        str(slot["client_id"]),
        "--headless",
        "--quality",
        "minimal",
        "--resolution",
        "640x480",
        "--audio-file",
        str(GAME_WAV),
    ]
    console = open(DATA / "ear-console.log", "w")
    game = subprocess.Popen(
        cmd, env=env, stdout=console, stderr=subprocess.STDOUT, start_new_session=True
    )
    (DATA / "rig.pid").write_text(str(game.pid))
    print(f"{CASE}: client pid {game.pid}, remote port {slot['port']}", flush=True)

    tracks = [Track(GAME_WAV)] + ([] if PLUGIN_OFF else [Track(CAPTURE)])
    done = threading.Event()

    def sampler():
        while not done.wait(0.05):
            for t in tracks:
                t.sample()

    threading.Thread(target=sampler, daemon=True).start()
    api = RemoteAPI(base_url=f"http://127.0.0.1:{slot['port']}", timeout=60)
    try:
        api.wait_for_api(max_wait=300)
        api.load(str(world))
        api.wait_for_state(ready=True, max_wait=300)
        time.sleep(5)
        view = api.get_view()
        if view.get("controlledEntityId") != view.get("localCharacterId"):
            api.key("F")  # out of the cockpit the world starts in
            time.sleep(2)
        view = api.get_view()
        print(
            "on foot:",
            view.get("controlledEntityId") == view.get("localCharacterId"),
            flush=True,
        )
        api.add_inventory_item("MyObjectBuilder_PhysicalGunObject", "AngleGrinderItem")
        first_person(api, True)
        c = api.get_character()
        p, f = c["position"], c["forward"]
        ends = [[p[i] + s * 2 * f[i] for i in range(3)] for s in (1, -1)]
        api.character_move_to(*ends[1], speed="walk", timeout=20, reach=0.5)
        time.sleep(QUIET_S)
        walk0 = time.time()
        while time.time() - walk0 < 20:
            for end in ends:
                api.character_move_to(*end, speed="walk", timeout=20, reach=0.5)
        walk1 = time.time()
        print("equip:", api.character_equip("AngleGrinderItem"), flush=True)
        first_person(api, False)
        look_up(api)
        time.sleep(QUIET_S)
        press = time.time()
        print("grind:", api.character_primary_action(True), flush=True)
        time.sleep(4)
        api.character_primary_action(False)
        time.sleep(1)
    finally:
        try:
            api.exit_game(force=True)
        except Exception:
            pass
        try:
            game.wait(timeout=90)
        except subprocess.TimeoutExpired:
            os.killpg(game.pid, signal.SIGTERM)
            game.wait(timeout=30)
        done.set()
        console.close()

    data = [(*t.read(), t) for t in tracks if t.header]

    def mix(t0, t1):
        parts = [window_power(t, t0, t1) for t in data]
        return [sum(p[i][0] + p[i][1] for p in parts) for i in range(len(parts[0]))]

    def steps(t0, t1):
        w = mix(t0, t1)
        return statistics.median(
            db(max(w[i : i + 10])) for i in range(0, len(w) - 9, 10)
        )

    def track_steps(track, t0, t1):
        w = [l + r for l, r in window_power(track, t0, t1)]
        return statistics.median(
            db(max(w[i : i + 10])) for i in range(0, len(w) - 9, 10)
        )

    names = ["game", "plugin"]
    result = {
        "case": CASE,
        **{
            f"{names[i]}_{k}": v
            for i, t in enumerate(data)
            for k, v in {
                "steps": track_steps(t, walk1 - 10, walk1),
                "quiet": statistics.median(
                    db(l + r) for l, r in window_power(t, walk0 - 10, walk0)
                ),
                "grinder": db(
                    statistics.mean(
                        l + r for l, r in window_power(t, press + 2.5, press + 3.5)
                    )
                ),
            }.items()
        },
        "events": {
            names[i]: {
                k: t[3].frame_at(v)
                for k, v in {"walk0": walk0, "walk1": walk1, "press": press}.items()
            }
            for i, t in enumerate(data)
        },
        "steps_first_3s": steps(walk0, walk0 + 3),
        "steps_last_10s": steps(walk1 - 10, walk1),
        "quiet_before_walk": statistics.median(db(x) for x in mix(walk0 - 10, walk0)),
        "grinder_first_0.5s": db(statistics.mean(mix(press, press + 0.5))),
        "grinder_2.5_3.5s": db(statistics.mean(mix(press + 2.5, press + 3.5))),
    }
    (DATA / f"ear-{CASE}.json").write_text(json.dumps(result, indent=1))
    print(" ".join(f"{k}={v:.1f}" for k, v in result.items() if isinstance(v, float)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
