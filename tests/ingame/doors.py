"""In-game check of SE-2875: a door muffles a sound by how far it is open, and
a door moving costs no geometry rebuild.

In RemoteAPITestSpace (arcade sound) the rig pastes a static large grid: a row
of closed armor rooms on a common floor, 20 m apart, each with a sound block
and a battery at its back and a door in its front wall. The first twelve rooms
hold a sliding door (MyDoor, 1x1x1) and a hangar door (MyAirtightHangarDoor,
1x3x1) each held at an open ratio of 1, 0.75, 0.5, 0.25, 0.1 and 0: their opening
comes from the blueprint and they are switched off, so they stay put. The
character stands 10 m in front of each door, the room's alert plays, and the
level of the plugin's capture over 4 s is taken.

The last two rooms have a powered sliding door and hangar door. With the
listener in front, the rig opens and closes each twice and counts the
plugin's geometry rebuilds meanwhile (each door move rebuilt it before).

Passes when, for both door types, the level falls as the door closes (no
step more than 0.5 dB louder than the one before: the measurement's noise),
the shut door is at least 10 dB under the open one, a partly open door sounds
between the two (a step at least 1.5 dB under open and 3 dB over shut), and
the moving doors rebuilt nothing, and the plugin was never disabled by an
error (the first room has a parachute hatch on its ceiling: a MyDoorBase that
is no IMyDoor, which used to throw on the first frame). The gaps open where the direct path runs
(a sliding door parts in the middle, a hangar door rises from the floor), so
the first steps of closing change the level little.

    RIG_EXPECT=before  a run of a build from before SE-2875: the partly open
                       doors as loud as the open one (within 2 dB), only the
                       shut door muffled, and rebuilds while the doors move
    RIG_LABEL=name     name of the run; results go to <appdata>/doors-<name>.json
    RIG_WORLD_DIR      the world to copy (default RemoteAPITestSpace of the
                       Remote API test saves)
    RIG_BIN64          the game's Bin64, for a Pulsar that doesn't know it

Uses the instance of rig.py (RIG_SLOT_TASK, RIG_CLIENT, RIG_DATA; setup in
README.md). Run from the workspace root:

    uv run --project ~/.claude/skills/se-remote python \\
        se1/plugins/se-raytraced-audio/tests/ingame/doors.py
"""

import json
import os
import re
import signal
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
from rig import CLIENT, DATA, WORKSPACE, slot_env  # noqa: E402
from se_remote import CallOp, RemoteAPI  # noqa: E402
from shapes import block, frames, level, stage_world  # noqa: E402

EXPECT_BEFORE = os.environ.get("RIG_EXPECT") == "before"
LABEL = os.environ.get("RIG_LABEL", "before" if EXPECT_BEFORE else "now")

RATIOS = [1.0, 0.75, 0.5, 0.25, 0.1, 0.0]
DOOR_MAX_OPEN = 1.2  # MaxOpen of the large sliding door
# (name, kind, ratio or None for a powered door)
ROOMS = [("door", "Door", r) for r in RATIOS]
ROOMS += [("hangar", "AirtightHangarDoor", r) for r in RATIOS]
ROOMS += [("door", "Door", None), ("hangar", "AirtightHangarDoor", None)]
SPACING = 8  # cells
FRONT = 4  # the front wall's z
STAND = 8  # the listener's cell z, 10 m in front of the door
EAR_UP = 0.35  # ear above the center of the cell over the floor (m)
GRID = 2.5


def door_block(kind: str, pos, ratio) -> str:
    if kind == "Door":
        state = (
            "<Enabled>true</Enabled><State>false</State><Opening>0</Opening>"
            if ratio is None
            else f"<Enabled>false</Enabled><State>{str(ratio > 0).lower()}</State>"
            f"<Opening>{ratio * DOOR_MAX_OPEN}</Opening>"
        )
        return block("", pos, kind="Door", extra=state)
    state = (
        "<Enabled>true</Enabled><Open>false</Open><CurrOpening>0</CurrOpening>"
        if ratio is None
        else f"<Enabled>false</Enabled><Open>{str(ratio > 0).lower()}</Open>"
        f"<CurrOpening>{ratio}</CurrOpening>"
    )
    return block("", pos, kind="AirtightHangarDoor", extra=state)


def blueprint() -> str:
    blocks = []
    for i, (_, kind, ratio) in enumerate(ROOMS):
        x0 = i * SPACING
        door = {(x0 + 2, 1, FRONT)}
        if kind == "AirtightHangarDoor":
            door |= {(x0 + 2, 2, FRONT), (x0 + 2, 3, FRONT)}
        for x in range(x0, x0 + 5):
            for y in range(0, 5):
                for z in range(0, 5):
                    shell = x in (x0, x0 + 4) or y in (0, 4) or z in (0, 4)
                    if shell and (x, y, z) not in door:
                        blocks.append(block("LargeBlockArmorBlock", (x, y, z)))
        blocks.append(door_block(kind, (x0 + 2, 1, FRONT), ratio))
        if i == 0:
            blocks.append(block("LgParachute", (x0 + 2, 3, 2), kind="Parachute"))
        blocks.append(
            block(
                "LargeBlockSoundBlock",
                (x0 + 1, 1, 1),
                kind="SoundBlock",
                extra="<Enabled>true</Enabled><Range>60</Range><Volume>1</Volume>"
                "<CueName>SoundBlockAlert2</CueName><LoopPeriod>1800</LoopPeriod>"
                "<IsLoopableSound>true</IsLoopableSound>",
            )
        )
        blocks.append(
            block(
                "LargeBlockBatteryBlock",
                (x0 + 3, 1, 1),
                kind="BatteryBlock",
                extra="<Enabled>true</Enabled><CurrentStoredPower>3</CurrentStoredPower>"
                "<MaxStoredPower>3</MaxStoredPower>",
            )
        )
    # The floor the listeners stand on, in front of every room
    last = SPACING * (len(ROOMS) - 1) + 4
    blocks += [
        block("LargeBlockArmorBlock", (x, 0, z))
        for x in range(last + 1)
        for z in range(FRONT + 1, STAND + 2)
    ]
    return (
        '<?xml version="1.0"?>\n<Definitions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        'xmlns:xsd="http://www.w3.org/2001/XMLSchema"><ShipBlueprints>'
        '<ShipBlueprint xsi:type="MyObjectBuilder_ShipBlueprintDefinition">'
        '<Id Type="MyObjectBuilder_ShipBlueprintDefinition" Subtype="SE2875" />'
        "<CubeGrids><CubeGrid><SubtypeName /><EntityId>0</EntityId>"
        "<PersistentFlags>InScene</PersistentFlags><GridSizeEnum>Large</GridSizeEnum>"
        f"<CubeBlocks>{''.join(blocks)}</CubeBlocks><IsStatic>true</IsStatic>"
        "<DisplayName>SE2875</DisplayName></CubeGrid></CubeGrids>"
        "</ShipBlueprint></ShipBlueprints></Definitions>\n"
    )


def log_text(started: float) -> str:
    logs = [
        p for p in DATA.glob("SpaceEngineers_*.log") if p.stat().st_mtime >= started
    ]
    if not logs:
        return ""
    return max(logs, key=lambda p: p.stat().st_mtime).read_text(errors="replace")


def rebuilds(started: float) -> int:
    return log_text(started).count("RaytracedAudio: geometry rebuilt")


def main() -> int:
    slot = slot_env()
    world = stage_world(slot["client_id"])
    capture = DATA / "capture.wav"
    capture.unlink(missing_ok=True)
    started = time.time()
    env = dict(os.environ)
    env.update(
        RAYTRACED_AUDIO_NULL_OUTPUT="1",
        RAYTRACED_AUDIO_CAPTURE=str(capture),
        RAYTRACED_AUDIO_LOG_STATS="1",
    )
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
    ]
    if os.environ.get("RIG_BIN64"):
        cmd[5:5] = ["-bin64", os.environ["RIG_BIN64"]]
    console = open(DATA / "rig-console.log", "w")
    game = subprocess.Popen(
        cmd, env=env, stdout=console, stderr=subprocess.STDOUT, start_new_session=True
    )
    (DATA / "rig.pid").write_text(str(game.pid))
    print(f"client pid {game.pid}, remote port {slot['port']}", flush=True)

    api = RemoteAPI(base_url=f"http://127.0.0.1:{slot['port']}")
    levels = {"door": {}, "hangar": {}}
    motion = {}
    try:
        api.wait_for_api(max_wait=300)
        api.load(str(world))
        api.wait_for_state(ready=True, max_wait=300)
        time.sleep(5)
        if api.get_view().get("controlledEntityId") != api.get_view().get(
            "localCharacterId"
        ):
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

        def stand(x0):
            o = cell((x0 + 2, 1, STAND))
            up = [(a - b) / GRID for a, b in zip(cell((x0 + 2, 2, STAND)), o)]
            ear = [o[k] + up[k] * EAR_UP for k in range(3)]
            api.character_teleport(*[ear[k] - up[k] * 1.6 for k in range(3)])
            time.sleep(3)

        def door_state(x0):
            b = api.get_block(grid, (x0 + 2, 1, FRONT))
            xml = api.batch(
                calls=[CallOp.fat_block_method(b["entityId"], "GetObjectBuilder")]
            ).call(0)["xml"]
            m = re.search(r"<(Opening|CurrOpening)>([^<]+)<", xml)
            if not m:
                return None
            value = float(m.group(2))
            return value / DOOR_MAX_OPEN if m.group(1) == "Opening" else value

        for i, (name, kind, ratio) in enumerate(ROOMS):
            if ratio is None:
                continue
            x0 = i * SPACING
            stand(x0)
            got = door_state(x0)
            api.apply_action(grid, (x0 + 1, 1, 1), "PlaySound")
            time.sleep(2)
            a = frames(capture)
            time.sleep(4)
            b = frames(capture)
            api.apply_action(grid, (x0 + 1, 1, 1), "StopSound")
            levels[name][ratio] = {"level": level(capture, a, b), "read": got}
            print(
                f"  {name:6} open {ratio:4.2f} (reads {got if got is None else round(got, 3)}): "
                f"{levels[name][ratio]['level']:7.1f} dBFS",
                flush=True,
            )
            time.sleep(1)

        for i, (name, kind, ratio) in enumerate(ROOMS):
            if ratio is not None:
                continue
            x0 = i * SPACING
            stand(x0)
            api.apply_action(grid, (x0 + 1, 1, 1), "PlaySound")
            time.sleep(2)
            before = rebuilds(started)
            travel = 2 if kind == "Door" else 12
            for _ in range(2):
                api.apply_action(grid, (x0 + 2, 1, FRONT), "Open_On")
                time.sleep(travel)
                api.apply_action(grid, (x0 + 2, 1, FRONT), "Open_Off")
                time.sleep(travel)
            time.sleep(2)
            moved = rebuilds(started) - before
            api.apply_action(grid, (x0 + 1, 1, 1), "StopSound")
            motion[name] = {"rebuilds": moved}
            print(
                f"  {name:6} opened and closed twice: {moved} geometry rebuilds",
                flush=True,
            )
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
        console.close()

    failures = []
    for name, steps in levels.items():
        if len(steps) != len(RATIOS):
            failures.append(f"{name}: {len(steps)} of {len(RATIOS)} steps measured")
            continue
        open_level = steps[1.0]["level"]
        print(f"{name} against the open door (dB):")
        for r in RATIOS:
            steps[r]["against_open"] = steps[r]["level"] - open_level
            print(f"  open {r:4.2f} {steps[r]['against_open']:6.1f}")
            read = steps[r]["read"]
            if read is None or abs(read - r) > 0.02:
                failures.append(f"{name} {r}: the door reads open {read}")
        if open_level < -60:
            failures.append(f"{name}: the open door's room not heard ({open_level})")
        shut = steps[0.0]["against_open"]
        if EXPECT_BEFORE:
            for r in RATIOS[1:-1]:
                if abs(steps[r]["against_open"]) > 2:
                    failures.append(f"{name} {r}: expected as loud as the open door")
            if shut > -6:
                failures.append(f"{name}: expected the shut door to muffle")
        else:
            for a, b in zip(RATIOS, RATIOS[1:]):
                if steps[b]["level"] > steps[a]["level"] + 0.5:
                    failures.append(f"{name}: open {b} louder than open {a}")
            between = [
                r for r in RATIOS[1:-1] if -1.5 >= steps[r]["against_open"] >= shut + 3
            ]
            if not between:
                failures.append(f"{name}: no partly open step between open and shut")
            if shut > -10:
                failures.append(f"{name}: the shut door muffles only {shut:.1f} dB")
    for name, m in motion.items():
        if EXPECT_BEFORE and m["rebuilds"] == 0:
            failures.append(f"{name}: expected rebuilds while the door moves")
        if not EXPECT_BEFORE and m["rebuilds"] != 0:
            failures.append(f"{name}: {m['rebuilds']} rebuilds while the door moved")
    if len(motion) != 2:
        failures.append("the moving doors were not measured")
    if "RaytracedAudio: disabled after an error" in log_text(started):
        failures.append("the plugin was disabled by an error (see the game log)")
    (DATA / f"doors-{LABEL}.json").write_text(
        json.dumps(
            {
                "levels": {
                    n: {str(r): v for r, v in s.items()} for n, s in levels.items()
                },
                "motion": motion,
            },
            indent=2,
        )
    )
    print("FAIL: " + "; ".join(failures) if failures else "PASS")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
