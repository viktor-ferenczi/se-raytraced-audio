"""In-game check of SE-2867: the ear in the cube cell of a half block, slope,
window or armor panel must hear a sound as well as next to no block at all.

In RemoteAPITestSpace (arcade sound) the rig pastes a static large grid of
five columns 20 m apart. Each column has an armor pillar along its back, a
sound block with a battery 10 m up, and in the cell at its foot one block
under test: a half armor block, an armor slope, a flat window and a sloped
armor panel, each turned so its free part holds a standing character. The
fifth column has no block there and is the reference.

For each column it teleports the character so its ear is in the free part of
the cell, plays the column's sound block (a looping alert) and takes the level
of the plugin's capture over 4 s. It prints each block's level against the
reference and the plugin's count of frames the listener was inside the
geometry, then PASS or FAIL. The plugin logs the convex pieces it got from each
model's collision shapes.

    RIG_EXPECT=cut    expect the bug (a run of a build from before the fix):
                      every block more than 10 dB under the reference and the
                      listener inside the geometry
    RIG_LABEL=name    name of the run; results go to <appdata>/shapes-<name>.json
    RIG_WORLD_DIR     the world to copy (default RemoteAPITestSpace of the
                      Remote API test saves)
    RIG_BIN64         the game's Bin64, for a Pulsar that doesn't know it

Uses the instance of rig.py (RIG_SLOT_TASK, RIG_CLIENT, RIG_DATA; setup in
README.md). Run from the workspace root:

    uv run --project ~/.claude/skills/se-remote python \\
        se1/plugins/se-raytraced-audio/tests/ingame/shapes.py
"""

import json
import math
import os
import re
import shutil
import signal
import struct
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
from rig import CLIENT, DATA, WORKSPACE, slot_env  # noqa: E402
from se_remote import CallOp, RemoteAPI  # noqa: E402

WORLD_DIR = Path(
    os.environ.get(
        "RIG_WORLD_DIR",
        Path.home() / ".config/SpaceEngineers/Saves/1234567892/RemoteAPITestSpace",
    )
)
EXPECT_CUT = os.environ.get("RIG_EXPECT") == "cut"
LABEL = os.environ.get("RIG_LABEL", "cut" if EXPECT_CUT else "now")

# The cell at a column's foot is (x, 0, 0), its pillar runs along z = -1. Each
# block is turned so that it leaves x > 0, z > 0 of the cell free from top to
# bottom (the game's cube tables for the armor, the collision shapes the plugin
# logs for the others).
COLUMNS = [
    ("half block", "LargeHalfArmorBlock", "Left", "Up"),
    ("slope", "LargeBlockArmorSlope", "Forward", "Right"),
    ("window", "Window1x1Flat", "Backward", "Up"),
    ("armor panel", "LargeArmorSlopedPanelLight", "Backward", "Right"),
    ("reference", None, None, None),
]
SPACING = 8  # cells
EAR = (0.8, 0.3, 0.75)  # meters from the cell's center, in grid axes
HEAD = 1.6  # ear above the feet
GRID = 2.5


def block(subtype, pos, forward="Forward", up="Up", kind="CubeBlock", extra=""):
    x, y, z = pos
    return (
        f'<MyObjectBuilder_CubeBlock xsi:type="MyObjectBuilder_{kind}">'
        f"<SubtypeName>{subtype}</SubtypeName>"
        f'<Min x="{x}" y="{y}" z="{z}" />'
        f'<BlockOrientation Forward="{forward}" Up="{up}" />{extra}'
        "</MyObjectBuilder_CubeBlock>"
    )


def blueprint() -> str:
    blocks = []
    last = SPACING * (len(COLUMNS) - 1)
    for i, (_, subtype, forward, up) in enumerate(COLUMNS):
        x = i * SPACING
        blocks += [block("LargeBlockArmorBlock", (x, y, -1)) for y in range(-1, 6)]
        if subtype:
            blocks.append(block(subtype, (x, 0, 0), forward, up))
        blocks.append(
            block(
                "LargeBlockSoundBlock",
                (x, 4, 0),
                kind="SoundBlock",
                extra="<Enabled>true</Enabled><Range>60</Range><Volume>1</Volume>"
                "<CueName>SoundBlockAlert2</CueName><LoopPeriod>1800</LoopPeriod>"
                "<IsLoopableSound>true</IsLoopableSound>",
            )
        )
        blocks.append(
            block(
                "LargeBlockBatteryBlock",
                (x, 5, 0),
                kind="BatteryBlock",
                extra="<Enabled>true</Enabled><CurrentStoredPower>3</CurrentStoredPower>"
                "<MaxStoredPower>3</MaxStoredPower>",
            )
        )
    blocks += [block("LargeBlockArmorBlock", (x, 6, -1)) for x in range(last + 1)]
    return (
        '<?xml version="1.0"?>\n<Definitions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        'xmlns:xsd="http://www.w3.org/2001/XMLSchema"><ShipBlueprints>'
        '<ShipBlueprint xsi:type="MyObjectBuilder_ShipBlueprintDefinition">'
        '<Id Type="MyObjectBuilder_ShipBlueprintDefinition" Subtype="SE2867" />'
        "<CubeGrids><CubeGrid><SubtypeName /><EntityId>0</EntityId>"
        "<PersistentFlags>InScene</PersistentFlags><GridSizeEnum>Large</GridSizeEnum>"
        f"<CubeBlocks>{''.join(blocks)}</CubeBlocks><IsStatic>true</IsStatic>"
        "<DisplayName>SE2867</DisplayName></CubeGrid></CubeGrids>"
        "</ShipBlueprint></ShipBlueprints></Definitions>\n"
    )


def stage_world(client_id: int) -> Path:
    world = DATA / "Saves" / str(client_id) / "SE2867"
    shutil.rmtree(world, ignore_errors=True)
    shutil.copytree(WORLD_DIR, world)
    return world


def frames(capture: Path) -> int:
    return max(0, (capture.stat().st_size - 44) // 8) if capture.exists() else 0


def level(capture: Path, a: int, b: int) -> float:
    """RMS of both channels in dBFS between two stereo frame indexes."""
    data = capture.read_bytes()
    b = min(b, (len(data) - 44) // 8)
    samples = struct.unpack_from(f"<{2 * (b - a)}f", data, 44 + 8 * a)
    energy = sum(s * s for s in samples) / max(1, len(samples))
    return 10 * math.log10(max(energy, 1e-20))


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
    results = {}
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
        at = [p[i] + f[i] * 20 for i in range(3)]
        grid = api.paste_blueprint(xml=blueprint(), position=at, forward=f, up=u)[0][
            "entityId"
        ]
        print(f"pasted grid {grid}", flush=True)
        time.sleep(3)

        def cell(pos):
            return api.batch(calls=[CallOp.grid_to_world(grid, pos)]).call(0)["world"]

        for i, (name, *_rest) in enumerate(COLUMNS):
            x = i * SPACING
            o = cell((x, 0, 0))
            axes = [
                [(a - b) / GRID for a, b in zip(cell(d), o)]
                for d in ((x + 1, 0, 0), (x, 1, 0), (x, 0, 1))
            ]
            ear = [o[k] + sum(EAR[j] * axes[j][k] for j in range(3)) for k in range(3)]
            feet = [ear[k] - axes[1][k] * HEAD for k in range(3)]
            api.character_teleport(*feet)
            time.sleep(2)
            api.apply_action(grid, (x, 4, 0), "PlaySound")
            time.sleep(1.5)
            a = frames(capture)
            time.sleep(4)
            b = frames(capture)
            api.apply_action(grid, (x, 4, 0), "StopSound")
            got = api.get_character()["position"]
            moved = math.dist(got, feet)
            results[name] = {"level": level(capture, a, b), "drift": moved}
            print(
                f"  {name:12} {results[name]['level']:7.1f} dBFS, character {moved:.2f} m off",
                flush=True,
            )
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
        console.close()

    logs = [
        p for p in DATA.glob("SpaceEngineers_*.log") if p.stat().st_mtime >= started
    ]
    text = (
        max(logs, key=lambda p: p.stat().st_mtime).read_text(errors="replace")
        if logs
        else ""
    )
    for line in text.splitlines():
        if "RaytracedAudio: collision shapes" in line or "geometry rebuilt" in line:
            print("  log:", line.split("RaytracedAudio:", 1)[1].strip()[:400])
    inside = [
        int(m) for m in re.findall(r"listener inside geometry (\d+) frames", text)
    ]
    inside = max(inside, default=-1)

    failures = []
    reference = results.get("reference", {}).get("level")
    if reference is None or reference < -60:
        failures.append(f"reference not heard ({reference})")
    print(f"listener inside the geometry: {inside} frames")
    print("level against the reference (dB):")
    for name, *_ in COLUMNS[:-1]:
        r = results.get(name)
        if r is None:
            failures.append(f"{name}: not measured")
            continue
        r["against_reference"] = r["level"] - (reference or 0)
        print(f"  {name:12} {r['against_reference']:6.1f}")
        if r["drift"] > 0.5:
            failures.append(f"{name}: the character did not stay where it was put")
        if EXPECT_CUT and r["against_reference"] > -10:
            failures.append(f"{name}: expected a cut of more than 10 dB")
        if not EXPECT_CUT and r["against_reference"] < -3:
            failures.append(f"{name}: more than 3 dB under the reference")
    if EXPECT_CUT and inside <= 0:
        failures.append("the listener was never inside the geometry")
    if not EXPECT_CUT and inside != 0:
        failures.append(f"the listener was inside the geometry for {inside} frames")
    (DATA / f"shapes-{LABEL}.json").write_text(
        json.dumps({"inside_frames": inside, "columns": results}, indent=2)
    )
    print("FAIL: " + "; ".join(failures) if failures else "PASS")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
