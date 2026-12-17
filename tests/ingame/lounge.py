"""Dropout scenario of Raytraced Audio in Octahedron Design (Linux).

Loads a copy of the offline Octahedron Design world in the isolated client
of rig.py, stands in Alpha Station's lounge, starts the jukebox and then:

1. hops out of the station's bounding box into open space and back (two
   acoustic frame changes) and compares the level next to the jukebox
   before and after: the track must still play;
2. walks three laps around the jukebox: every footstep the plugin takes
   over must be heard (its source's peak over -60 dBFS), at most a few
   late (first output more than 100 ms after the game started it), and the
   geometry must not be rebuilt more than twice;
3. turns in place four times: no 20 ms window of the capture may fall more
   than 10 dB under the median of the second around it.

Prints the numbers and PASS/FAIL. The plugin's counters need
RAYTRACED_AUDIO_LOG_STATS=1, which the script sets.

Options (environment):
    RIG_OCT_WORLD=<folder>   the world (default: the first
                             ~/.config/SpaceEngineers/Saves/*/Octahedron Design)
    RIG_WORKSHOP=<folder>    Steam Workshop content of SE
                             (default ~/.steam/steam/steamapps/workshop/content/244850)

Run from the workspace root (~/ws/se):

    uv run --project ~/.claude/skills/se-remote python \\
        se1/plugins/se-raytraced-audio/tests/ingame/lounge.py

Expects the instance prepared as described in tests/ingame/README.md.
"""

import math
import os
import re
import shutil
import signal
import statistics
import struct
import subprocess
import sys
import time
from datetime import datetime
from pathlib import Path

import httpx

sys.path.insert(0, str(Path(__file__).parent))
from rig import CLIENT, DATA, WORKSPACE, slot_env  # noqa: E402
from se_remote import CallOp, RemoteAPI, SetOp  # noqa: E402

HOME = Path.home()
WORKSHOP = Path(
    os.environ.get(
        "RIG_WORKSHOP", HOME / ".steam/steam/steamapps/workshop/content/244850"
    )
)
STATION = "Alpha Station"
# Cells of Alpha Station's grid: the jukebox, where to stand, a loop around it
JUKEBOX = (3, 7, 8)
SPOT = (3, 7, 6)
LOOP = [(5, 7, 6), (5, 7, 10), (2, 7, 10), (2, 7, 6)]
CAPTURE = DATA / "capture.wav"
FOOTSTEPS = "ArcPlayStepsMetal"


def find_world() -> Path:
    if "RIG_OCT_WORLD" in os.environ:
        return Path(os.environ["RIG_OCT_WORLD"])
    found = sorted((HOME / ".config/SpaceEngineers/Saves").glob("*/Octahedron Design"))
    if not found:
        sys.exit("Octahedron Design not found, set RIG_OCT_WORLD")
    return found[0]


def stage(client_id: int) -> Path:
    """A fresh copy of the world, and its Workshop mods linked where the offline client looks for them."""
    source = find_world()
    world = DATA / "Saves" / str(client_id) / "OctDesign"
    shutil.rmtree(world, ignore_errors=True)
    shutil.copytree(source, world, ignore=shutil.ignore_patterns("Backup"))
    mods = DATA / "Mods"
    mods.mkdir(exist_ok=True)
    ids = set(
        re.findall(r"<PublishedFileId>(\d+)<", (world / "Sandbox.sbc").read_text())
    )
    for mod in ids:
        link = mods / f"{mod}.sbm"
        if not link.exists():
            link.symlink_to(WORKSHOP / mod)
    return world


def frames() -> int:
    return (CAPTURE.stat().st_size - 44) // 8


def levels(start: int, end: int) -> list[float]:
    """Capture level (dB) of 20 ms windows."""
    data = CAPTURE.read_bytes()
    w = 960
    out = []
    for s in range(start, min(end, (len(data) - 44) // 8) - w, w):
        chunk = struct.unpack_from(f"<{2 * w}f", data, 44 + s * 8)
        out.append(10 * math.log10(max(sum(x * x for x in chunk) / len(chunk), 1e-20)))
    return out


def dips(db: list[float], depth: float = 10) -> int:
    return sum(
        1
        for i, v in enumerate(db)
        if v < statistics.median(db[max(0, i - 25) : i + 25]) - depth
    )


class Station:
    def __init__(self, api: RemoteAPI):
        self.api = api
        self.id = next(g["entityId"] for g in api.list_grids() if g["name"] == STATION)

    def world(self, *cells):
        r = self.api.batch(calls=[CallOp.grid_to_world(self.id, c) for c in cells])
        return [r.call(i)["world"] for i in range(len(cells))]


def turn(api: RemoteAPI, revolutions: float, step: float = 15):
    c = api.get_character()
    p, up, f = c["position"], c["up"], c["forward"]
    dot = lambda a, b: sum(x * y for x, y in zip(a, b))  # noqa: E731
    fh = [f[i] - up[i] * dot(f, up) for i in range(3)]
    n = math.sqrt(dot(fh, fh))
    fh = [x / n for x in fh]
    right = [
        fh[1] * up[2] - fh[2] * up[1],
        fh[2] * up[0] - fh[0] * up[2],
        fh[0] * up[1] - fh[1] * up[0],
    ]
    eye = [p[i] + up[i] * 1.6 for i in range(3)]
    for k in range(1, int(revolutions * 360 / step) + 1):
        a = math.radians(k * step)
        d = [fh[i] * math.cos(a) + right[i] * math.sin(a) for i in range(3)]
        api.character_look_at(*[eye[i] + 5 * d[i] for i in range(3)], tolerance=3)


def log_time(line: str) -> float:
    return time.mktime(datetime.strptime(line[:23], "%Y-%m-%d %H:%M:%S.%f").timetuple())


def main() -> int:
    slot = slot_env()
    world = stage(slot["client_id"])
    CAPTURE.unlink(missing_ok=True)
    started = time.time()
    env = dict(os.environ)
    env.update(
        RAYTRACED_AUDIO_NULL_OUTPUT="1",
        RAYTRACED_AUDIO_CAPTURE=str(CAPTURE),
        RAYTRACED_AUDIO_LOG_STATS="1",
        RAYTRACED_AUDIO_LOG_CUE=FOOTSTEPS,
    )
    cmd = [
        str(WORKSPACE / "testing/parallel-test-work/run-test.sh"),
        "se1",
        "10",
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
    console = open(DATA / "lounge-console.log", "w")
    game = subprocess.Popen(
        cmd, env=env, stdout=console, stderr=subprocess.STDOUT, start_new_session=True
    )
    (DATA / "rig.pid").write_text(str(game.pid))
    print(f"client pid {game.pid}, remote port {slot['port']}", flush=True)

    api = RemoteAPI(base_url=f"http://127.0.0.1:{slot['port']}", timeout=90)
    marks = {}
    try:
        api.wait_for_api(max_wait=300)
        api.load(str(world), online_mode="OFFLINE")
        deadline = time.time() + 600
        while True:
            if time.time() > deadline:
                raise TimeoutError("world did not load")
            try:  # the API answers 500 while the world loads
                if api.get_state().get("ready"):
                    break
                screens = api.list_screens()
                if screens and screens[-1]["type"] == "MyGuiScreenMessageBox":
                    api.key("Enter")  # the outdated format notice
            except httpx.HTTPStatusError:
                pass
            time.sleep(2)
        time.sleep(5)
        station = Station(api)
        spot = station.world(SPOT)[0]
        api.character_teleport(spot[0], spot[1] + 0.3, spot[2])
        time.sleep(2)
        if api.get_character()["jetpack"]:
            api.key("X")
        time.sleep(3)
        api.batch(sets=[SetOp.action(station.id, JUKEBOX, "PlaySound")])
        time.sleep(8)

        # 1. hop out of the station's box and back
        home = api.get_character()["position"]
        corners = station.world(
            *[(x, y, z) for x in (-25, 25) for y in (-15, 21) for z in (-25, 25)]
        )
        out = [max(c[0] for c in corners) + 25, home[1], home[2]]
        marks["before"] = frames()
        time.sleep(6)
        marks["out"] = frames()
        api.character_teleport(*out)
        time.sleep(6)
        api.character_teleport(*home)
        time.sleep(2)
        if api.get_character()["jetpack"]:
            api.key("X")  # open space turned it on
        time.sleep(2)
        marks["back"] = frames()
        time.sleep(6)
        marks["end"] = frames()

        # 2. walk around the jukebox
        marks["walk"] = time.time()
        loop = station.world(*LOOP)
        for _ in range(3):
            for p in loop:
                api.character_move_to(*p, speed="walk", timeout=20, reach=0.8)
        marks["walked"] = time.time()
        time.sleep(2)

        # 3. turn in place
        marks["turn"] = frames()
        turn(api, 4)
        time.sleep(1)
        marks["turned"] = frames()
        time.sleep(3)  # the last footsteps' peaks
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
    logs = [
        p for p in DATA.glob("SpaceEngineers_*.log") if p.stat().st_mtime >= started
    ]
    lines = [
        l
        for l in (
            max(logs, key=lambda p: p.stat().st_mtime)
            .read_text(errors="replace")
            .splitlines()
            if logs
            else []
        )
        if "RaytracedAudio:" in l
    ]
    if any("disabled after an error" in l for l in lines):
        failures.append("plugin disabled itself after an error")

    hop = statistics.median(levels(marks["back"], marks["end"])) - statistics.median(
        levels(marks["before"], marks["out"])
    )
    print(f"hop: level next to the jukebox {hop:+.1f} dB after two frame changes")
    if hop < -6:
        failures.append(
            f"the jukebox went quiet after the frame changes ({hop:+.1f} dB)"
        )

    steps = [
        (float(m.group(1)), float(m.group(2)))
        for l in lines
        for m in [
            re.search(
                rf"voice {FOOTSTEPS}: .* peak (-?[\d.]+) dBFS, onset (-?\d+) ms", l
            )
        ]
        if m
    ]
    heard = sum(1 for peak, _ in steps if peak >= -60)
    late = sum(1 for _, onset in steps if onset < 0 or onset > 100)
    print(f"footsteps: {len(steps)} taken over, {heard} heard, {late} late or never")
    if not steps:
        failures.append("no footstep was metered")
    elif heard < len(steps) or late > len(steps) // 10:
        failures.append(f"footsteps lost ({len(steps) - heard}) or late ({late})")

    rebuilds = sum(
        1
        for l in lines
        if "geometry rebuilt" in l and marks["walk"] <= log_time(l) <= marks["walked"]
    )
    print(f"geometry rebuilds while walking: {rebuilds}")
    if rebuilds > 2:
        failures.append(f"{rebuilds} geometry rebuilds while walking in one room")

    turned = dips(levels(marks["turn"], marks["turned"]))
    print(f"turning: {turned} windows more than 10 dB under their surroundings")
    if turned:
        failures.append(f"{turned} dropouts while turning")

    print("FAIL: " + "; ".join(failures) if failures else "PASS")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
