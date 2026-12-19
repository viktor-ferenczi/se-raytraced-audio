"""In-game check of what a player hears from Raytraced Audio, and what it
costs in frame time. Written for the Windows build under Proton (SE-2889),
runs on Pulsar Interim as well.

The rig pastes a static large grid 30 m in front of the character, a row of
stations 20 m apart, each with a battery:

    shut   closed armor room, the sliding door shut, alert sound block inside
    open   the same room with the door open
    free   the sound block and battery on a bare floor slab, no walls
    xwma   open room whose sound block plays SoundBlockEnemyDetected, an
           xWMA wave the plugin decodes itself on Windows
    adpcm  a ship grinder on a floor slab, its idle loop an MS-ADPCM wave

It measures the plugin's capture:

    occlusion  10 m in front of the shut and the open door: shut at least
               10 dB under open
    echoes     the ear 7 m from the alert inside the open room and at the same
               spot on the free slab: the room at least 3 dB louder, and its
               tail after the sound stops at least 0.1 s longer (the time
               until the level is 30 dB under what it was while playing)
    decoding   the xWMA alert heard (over -60 dBFS), the grinder at least
               10 dB louder on than off, and no "not decoded" line. Under
               Proton only the grinder counts: Proton has no WMA decoder and
               gives every xWMA wave, the game's own included, as silence or
               nothing (its media converter's placeholder)
    frame time the game's update time (Remote's perf_data) and the time between
               updates (perf_health) over 30 s inside the open room with the
               alert playing

and fails if the plugin was disabled by an error or the game went away.

    RIG_PLUGIN_OFF=1  the plugin's Enabled is false: only the frame time is
                      measured, as the baseline (label "off"), and the game's
                      own mix if RIG_GAME_MONITOR is set
    RIG_GAME_MONITOR  a PulseAudio source with the game's output, such as
                      auto_null.monitor: the plugin-off run records the game's
                      own level of the PCM alert, the xWMA alert and the grinder
    RIG_LABEL=name    results go to <appdata>/acoustics-<name>.json (default
                      "on", or "off"); a run with the plugin on prints the
                      frame time against acoustics-off.json when there is one
    RIG_WORLD_DIR     the world to copy (default RemoteAPITestSpace)

Uses the instance of rig.py (RIG_SLOT_TASK, RIG_CLIENT, RIG_DATA, RIG_PROTON
and the rest; setup in README.md). Run from the workspace root:

    uv run --project ~/.claude/skills/se-remote python \\
        se1/plugins/se-raytraced-audio/tests/ingame/acoustics.py
"""

import json
import math
import os
import re
import statistics
import struct
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
from rig import DATA, PROTON, launch, slot_env, stop, wait_api, win  # noqa: E402
from se_remote import CallOp, RemoteAPI  # noqa: E402
from shapes import block, frames, level, stage_world  # noqa: E402

PLUGIN_OFF = os.environ.get("RIG_PLUGIN_OFF") == "1"
LABEL = os.environ.get("RIG_LABEL", "off" if PLUGIN_OFF else "on")
GAME_MONITOR = os.environ.get("RIG_GAME_MONITOR")
STATIONS = ["shut", "open", "free", "xwma", "adpcm"]
SPACING = 8  # cells
FRONT = 4  # the rooms' front wall z
STAND = 8  # the listener's cell z in front of a room, 10 m from the door
EAR_UP = 0.35
GRID = 2.5
SOUND = (1, 1, 1)  # sound block, or the grinder (1x1x2 cells), from the station's x0
BATTERY = (3, 1, 1)
INSIDE = (3, 1, 3)  # the ear's cell in the room or on the slab, 7 m from SOUND
TAIL_DB = 30
FRAME_SECONDS = 30


def room(x0: int, door_open: bool) -> list:
    blocks = []
    for x in range(x0, x0 + 5):
        for y in range(5):
            for z in range(5):
                shell = x in (x0, x0 + 4) or y in (0, 4) or z in (0, 4)
                if shell and (x, y, z) != (x0 + 2, 1, FRONT):
                    blocks.append(block("LargeBlockArmorBlock", (x, y, z)))
    state = (
        f"<Enabled>false</Enabled><State>{str(door_open).lower()}</State>"
        f"<Opening>{1.2 if door_open else 0}</Opening>"
    )
    blocks.append(block("", (x0 + 2, 1, FRONT), kind="Door", extra=state))
    return blocks


def slab(x0: int) -> list:
    return [
        block("LargeBlockArmorBlock", (x, 0, z))
        for x in range(x0, x0 + 5)
        for z in range(FRONT + 1)
    ]


def sound_block(x0: int, cue: str) -> str:
    return block(
        "LargeBlockSoundBlock",
        (x0 + SOUND[0], SOUND[1], SOUND[2]),
        kind="SoundBlock",
        extra="<Enabled>true</Enabled><Range>60</Range><Volume>1</Volume>"
        f"<CueName>{cue}</CueName><LoopPeriod>1800</LoopPeriod>"
        "<IsLoopableSound>true</IsLoopableSound>",
    )


def blueprint() -> str:
    blocks = []
    for i, name in enumerate(STATIONS):
        x0 = i * SPACING
        if name in ("shut", "open", "xwma"):
            blocks += room(x0, name != "shut")
        else:
            blocks += slab(x0)
        if name == "adpcm":
            blocks.append(
                block(
                    "LargeShipGrinder",
                    (x0 + SOUND[0], SOUND[1], SOUND[2]),
                    kind="ShipGrinder",
                    extra="<Enabled>false</Enabled>",
                )
            )
        else:
            cue = "SoundBlockEnemyDetected" if name == "xwma" else "SoundBlockAlert2"
            blocks.append(sound_block(x0, cue))
        blocks.append(
            block(
                "LargeBlockBatteryBlock",
                (x0 + BATTERY[0], BATTERY[1], BATTERY[2]),
                kind="BatteryBlock",
                extra="<Enabled>true</Enabled><CurrentStoredPower>3</CurrentStoredPower>"
                "<MaxStoredPower>3</MaxStoredPower>",
            )
        )
    last = SPACING * (len(STATIONS) - 1) + 4
    blocks += [
        block("LargeBlockArmorBlock", (x, 0, z))
        for x in range(last + 1)
        for z in range(FRONT + 1, STAND + 2)
    ]
    return (
        '<?xml version="1.0"?>\n<Definitions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        'xmlns:xsd="http://www.w3.org/2001/XMLSchema"><ShipBlueprints>'
        '<ShipBlueprint xsi:type="MyObjectBuilder_ShipBlueprintDefinition">'
        '<Id Type="MyObjectBuilder_ShipBlueprintDefinition" Subtype="SE2889" />'
        "<CubeGrids><CubeGrid><SubtypeName /><EntityId>0</EntityId>"
        "<PersistentFlags>InScene</PersistentFlags><GridSizeEnum>Large</GridSizeEnum>"
        f"<CubeBlocks>{''.join(blocks)}</CubeBlocks><IsStatic>true</IsStatic>"
        "<DisplayName>SE2889</DisplayName></CubeGrid></CubeGrids>"
        "</ShipBlueprint></ShipBlueprints></Definitions>\n"
    )


def tail_seconds(capture: Path, stop_frame: int) -> float:
    """Time from stop_frame until the level stays TAIL_DB under its mean over
    the 0.5 s before, in 10 ms windows."""
    data = capture.read_bytes()
    rate = struct.unpack_from("<I", data, 24)[0]
    total = (len(data) - 44) // 8
    win_frames = rate // 100

    def energy(a: int, b: int) -> float:
        b = min(b, total)
        s = struct.unpack_from(f"<{2 * (b - a)}f", data, 44 + 8 * a)
        return sum(v * v for v in s) / max(1, len(s))

    ref = energy(stop_frame - rate // 2, stop_frame)
    floor = ref * 10 ** (-TAIL_DB / 10)
    last = stop_frame
    for a in range(stop_frame, total - win_frames, win_frames):
        if energy(a, a + win_frames) > floor:
            last = a + win_frames
    return (last - stop_frame) / rate


def wav_level(path: Path, skip_s: float = 0.5) -> float:
    """RMS in dBFS of a float32 stereo WAV after its first skip_s seconds."""
    data = path.read_bytes() if path.exists() else b""
    if len(data) <= 44:
        return -200.0
    rate = struct.unpack_from("<I", data, 24)[0]
    start = 44 + int(skip_s * rate) * 8
    count = max(0, (len(data) - start) // 4)
    samples = struct.unpack_from(f"<{count}f", data, start)
    energy = sum(v * v for v in samples) / max(1, len(samples))
    return 10 * math.log10(max(energy, 1e-20))


def record_game(path: Path) -> subprocess.Popen:
    """Records the game's own output from RIG_GAME_MONITOR."""
    return subprocess.Popen(
        ["parecord", "-d", GAME_MONITOR, "--format=float32le", "--rate=48000"]
        + ["--channels=2", "--file-format=wav", str(path)],
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )


def write_config() -> None:
    storage = DATA / "Storage"
    storage.mkdir(parents=True, exist_ok=True)
    (storage / "RaytracedAudio.cfg").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n'
        f"<Config><Enabled>{'false' if PLUGIN_OFF else 'true'}</Enabled></Config>\n"
    )


def log_text(started: float) -> str:
    logs = [
        p for p in DATA.glob("SpaceEngineers_*.log") if p.stat().st_mtime >= started
    ]
    if not logs:
        return ""
    return max(logs, key=lambda p: p.stat().st_mtime).read_text(errors="replace")


def main() -> int:
    slot = slot_env()
    write_config()
    world = stage_world(slot["client_id"])
    capture = DATA / "capture.wav"
    capture.unlink(missing_ok=True)
    started = time.time()
    env = dict(os.environ)
    env.update(
        RAYTRACED_AUDIO_NULL_OUTPUT="1",
        RAYTRACED_AUDIO_CAPTURE=str(capture),
        RAYTRACED_AUDIO_LOG_STATS="1",
        RAYTRACED_AUDIO_LOG_CUE="Alert2,EnemyDetected,LrgGrind",
    )
    console = open(DATA / "rig-console.log", "w")
    game = launch(slot, env, console)
    (DATA / "rig.pid").write_text(str(game.pid))
    print(f"client pid {game.pid}, remote port {slot['port']}", flush=True)

    api = RemoteAPI(base_url=f"http://127.0.0.1:{slot['port']}")
    result = {"label": LABEL, "plugin": not PLUGIN_OFF, "proton": PROTON}
    failures = []
    alive = False
    try:
        wait_api(api, 900)
        api.load(win(world) if PROTON else str(world))
        api.wait_for_state(ready=True, max_wait=600)
        time.sleep(5)
        view = api.get_view()
        if view.get("controlledEntityId") != view.get("localCharacterId"):
            api.key("F")
            time.sleep(2)
        for _ in range(4):
            if api.get_view().get("firstPerson"):
                break
            api.key("V")
            time.sleep(1)
        c = api.get_character()
        p, f, u = c["position"], c["forward"], c["up"]
        at = [p[i] + f[i] * 30 for i in range(3)]
        grid = api.paste_blueprint(xml=blueprint(), position=at, forward=f, up=u)[0][
            "entityId"
        ]
        print(f"pasted grid {grid}", flush=True)
        time.sleep(5)

        def cell(pos):
            return api.batch(calls=[CallOp.grid_to_world(grid, pos)]).call(0)["world"]

        def ear_at(pos):
            o = cell(pos)
            up = [(a - b) / GRID for a, b in zip(cell((pos[0], pos[1] + 1, pos[2])), o)]
            api.character_teleport(
                *[o[k] + up[k] * EAR_UP - up[k] * 1.6 for k in range(3)]
            )
            time.sleep(3)

        def at(name, offset):
            x0 = STATIONS.index(name) * SPACING
            return (x0 + offset[0], offset[1], offset[2])

        def play_level(name, seconds=4.0):
            api.apply_action(grid, at(name, SOUND), "PlaySound")
            time.sleep(2)
            a = frames(capture)
            time.sleep(seconds)
            b = frames(capture)
            api.apply_action(grid, at(name, SOUND), "StopSound")
            time.sleep(1)
            return level(capture, a, b)

        if not PLUGIN_OFF:
            occlusion = {}
            for name in ("open", "shut"):
                ear_at(at(name, (2, 1, STAND)))
                occlusion[name] = play_level(name)
                print(
                    f"  in front of the {name} door: {occlusion[name]:7.1f} dBFS",
                    flush=True,
                )
            occlusion["shut_against_open"] = occlusion["shut"] - occlusion["open"]
            result["occlusion"] = occlusion

            echoes = {}
            for name in ("open", "free"):
                ear_at(at(name, INSIDE))
                api.apply_action(grid, at(name, SOUND), "PlaySound")
                time.sleep(2)
                a = frames(capture)
                time.sleep(4)
                b = frames(capture)
                api.apply_action(grid, at(name, SOUND), "StopSound")
                time.sleep(3)
                echoes[name] = {
                    "level": level(capture, a, b),
                    "tail_s": tail_seconds(capture, b),
                }
                print(
                    f"  7 m from the alert, {'in the room' if name == 'open' else 'in the open'}: "
                    f"{echoes[name]['level']:7.1f} dBFS, tail {echoes[name]['tail_s']:.2f} s",
                    flush=True,
                )
            echoes["room_against_free_db"] = (
                echoes["open"]["level"] - echoes["free"]["level"]
            )
            echoes["tail_longer_s"] = (
                echoes["open"]["tail_s"] - echoes["free"]["tail_s"]
            )
            result["echoes"] = echoes

            ear_at(at("xwma", (2, 1, STAND)))
            decoding = {"xwma": play_level("xwma")}
            print(
                f"  xWMA alert: {decoding['xwma']:7.1f} dBFS"
                + (" (Proton: WMA not decodable, see above)" if PROTON else ""),
                flush=True,
            )
            ear_at(at("adpcm", INSIDE))
            a = frames(capture)
            time.sleep(3)
            decoding["adpcm_off"] = level(capture, a, frames(capture))
            api.set_enabled(grid, at("adpcm", SOUND), True)
            time.sleep(3)
            a = frames(capture)
            time.sleep(4)
            decoding["adpcm_on"] = level(capture, a, frames(capture))
            api.set_enabled(grid, at("adpcm", SOUND), False)
            time.sleep(2)
            print(
                f"  ship grinder (ADPCM): off {decoding['adpcm_off']:7.1f}, "
                f"on {decoding['adpcm_on']:7.1f} dBFS",
                flush=True,
            )
            result["decoding"] = decoding

        if PLUGIN_OFF and GAME_MONITOR:
            game_mix = {}
            stations = [("xwma", "quiet"), ("open", "pcm"), ("xwma", "xwma")]
            for name, label in stations + [("adpcm", "adpcm")]:
                ear_at(at(name, INSIDE if name == "adpcm" else (2, 1, STAND)))
                wav = DATA / f"game-{label}.wav"
                wav.unlink(missing_ok=True)
                rec = record_game(wav)
                if name == "adpcm":
                    api.set_enabled(grid, at(name, SOUND), True)
                elif label != "quiet":
                    api.apply_action(grid, at(name, SOUND), "PlaySound")
                time.sleep(5)
                rec.terminate()
                rec.wait(timeout=10)
                if name == "adpcm":
                    api.set_enabled(grid, at(name, SOUND), False)
                elif label != "quiet":
                    api.apply_action(grid, at(name, SOUND), "StopSound")
                time.sleep(2)
                game_mix[label] = wav_level(wav, skip_s=1.5)
                print(
                    f"  the game's own {label}: {game_mix[label]:7.1f} dBFS", flush=True
                )
            result["game_mix"] = game_mix

        ear_at(at("open", INSIDE))
        api.apply_action(grid, at("open", SOUND), "PlaySound")
        api.perf_enable()
        time.sleep(3)
        # perf_data: the game's update time (Game.UpdateInternal) over its last
        # 300 frames; perf_health: the time between updates (60 per second)
        updates, intervals = [], []
        end = time.time() + FRAME_SECONDS
        while time.time() < end:
            time.sleep(5)
            data = api.perf_data()
            frame = data.get("frame") or data.get("Frame") or {}
            updates.append({k[0].lower() + k[1:]: v for k, v in frame.items()})
            intervals.append(api.perf_health().get("frameAvgMs"))
        api.perf_disable()
        api.apply_action(grid, at("open", SOUND), "StopSound")
        avg = [u["avgMs"] for u in updates if u.get("avgMs") is not None]
        result["frame"] = {
            "samples": len(avg),
            "avg_ms": statistics.mean(avg) if avg else None,
            "max_ms": max((u.get("maxMs") or 0) for u in updates) if avg else None,
            "interval_ms": statistics.mean(i for i in intervals if i) if avg else None,
        }
        print(f"  frame time: {result['frame']}", flush=True)
        alive = api.get_view() is not None
    finally:
        try:
            api.exit_game(force=True)
        except Exception:
            pass
        stop(game)
        console.close()

    text = log_text(started)
    for line in text.splitlines():
        if "RaytracedAudio:" in line and (
            "voice " in line or "native library" in line or "not decoded" in line
        ):
            print("  log:", line.split("RaytracedAudio:", 1)[1].strip()[:200])
    if not alive:
        failures.append("the game did not get through the run")
    if "RaytracedAudio: disabled after an error" in text:
        failures.append("the plugin was disabled by an error (see the game log)")
    if not PLUGIN_OFF:
        if "engine started" not in text:
            failures.append("the engine did not start")
        # Under Proton xWMA (format 161) can't be decoded, see the docstring
        undecoded = re.findall(r"wave format (\w+) not decoded", text)
        if any(not (PROTON and f == "161") for f in undecoded):
            failures.append("a wave was not decoded (see the log lines)")
        o, e, d = result.get("occlusion"), result.get("echoes"), result.get("decoding")
        if not o or o["shut_against_open"] > -10:
            failures.append(
                f"occlusion: shut against open {o and round(o['shut_against_open'], 1)} dB"
            )
        if not e or e["room_against_free_db"] < 3:
            failures.append(
                f"echoes: room against free {e and round(e['room_against_free_db'], 1)} dB"
            )
        if not e or e["tail_longer_s"] < 0.1:
            failures.append(
                f"echoes: the room's tail only {e and round(e['tail_longer_s'], 2)} s longer"
            )
        if not d or (d["xwma"] < -60 and not PROTON):
            failures.append(f"xWMA alert not heard ({d and round(d['xwma'], 1)} dBFS)")
        if not d or d["adpcm_on"] < d["adpcm_off"] + 10:
            failures.append("the ship grinder (ADPCM) not heard")
    if not result.get("frame", {}).get("samples"):
        failures.append("no frame time samples")
    off = DATA / "acoustics-off.json"
    if not PLUGIN_OFF and off.exists() and result.get("frame", {}).get("avg_ms"):
        base = json.loads(off.read_text())["frame"]
        result["frame_against_off_ms"] = result["frame"]["avg_ms"] - base["avg_ms"]
        print(
            f"update time: on {result['frame']['avg_ms']:.2f} ms, off {base['avg_ms']:.2f} ms "
            f"(max {result['frame']['max_ms']:.1f} / {base['max_ms']:.1f}, "
            f"between updates {result['frame']['interval_ms']:.2f} / {base['interval_ms']:.2f})"
        )
    result["failures"] = failures
    (DATA / f"acoustics-{LABEL}.json").write_text(json.dumps(result, indent=2))
    print("FAIL: " + "; ".join(failures) if failures else "PASS")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
