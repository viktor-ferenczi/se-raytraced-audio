"""Hand tool start / loop / stop scenario of Raytraced Audio (Linux).

The hand drill and the grinder play a start, a loop and a stop (End)
sample. In first person the game plays the start and the loop 2D, but its
StopSound plays the End 3D, at the tool. This scenario holds and releases
each tool in first and in third person, records the game's own mix (Remote's
--audio-file) and the plugin's capture, and compares the level and
the left/right balance of the stop with the loop of the same tool.

Prints a table and PASS/FAIL. It fails when a stop is more than
STOP_EXCESS_DB louder than its loop, or when the plugin takes over a voice
of a tool held in first person (the game plays those 2D).

Options (environment):
    RIG_PLUGIN_OFF=1   the game's own mix: the plugin's Enabled is false
    RIG_VIEWS=first,third

Run from the workspace root (~/ws/se):

    uv run --project ~/.claude/skills/se-remote python \\
        se1/plugins/se-raytraced-audio/tests/ingame/tools.py

Expects the instance prepared as described in tests/ingame/README.md.
"""

import math
import os
import re
import signal
import statistics
import struct
import subprocess
import sys
import threading
import time
from datetime import datetime
from pathlib import Path

# Open space, 130 m from the nearest grid: no trees or blocks in reach, no hum
os.environ.setdefault("RIG_WORLD", "RemoteAPITestSpace")
sys.path.insert(0, str(Path(__file__).parent))
from rig import CLIENT, DATA, WORKSPACE, slot_env, stage_world  # noqa: E402
from se_remote import RemoteAPI  # noqa: E402

PLUGIN_OFF = os.environ.get("RIG_PLUGIN_OFF") == "1"
VIEWS = os.environ.get("RIG_VIEWS", "first,third").split(",")
TOOLS = ["HandDrillItem", "AngleGrinderItem"]
CAPTURE = DATA / "capture.wav"
GAME_WAV = DATA / "game.wav"
HOLD = 4.0
STOP_EXCESS_DB = 6.0


class Track:
    """A WAV file being written in real time: maps wall clock time to frames."""

    def __init__(self, path: Path):
        self.path = path
        self.samples: list[tuple[float, int]] = []
        self.header = None

    def parse_header(self):
        data = self.path.read_bytes()[:4096]
        pos = 12
        fmt = None
        while pos + 8 <= len(data):
            tag, size = data[pos : pos + 4], struct.unpack_from("<I", data, pos + 4)[0]
            if tag == b"fmt ":
                code, channels, rate = struct.unpack_from("<HHI", data, pos + 8)
                bits = struct.unpack_from("<H", data, pos + 22)[0]
                if code == 0xFFFE:
                    code = struct.unpack_from("<H", data, pos + 32)[0]
                fmt = (code, channels, rate, bits)
            if tag == b"data":
                self.header = (pos + 8, *fmt)
                return True
            pos += 8 + size
        return False

    def frames(self) -> int | None:
        if self.header is None and (
            not self.path.exists()
            or self.path.stat().st_size < 64
            or not self.parse_header()
        ):
            return None
        offset, _, channels, _, bits = self.header
        return (self.path.stat().st_size - offset) // (channels * bits // 8)

    def sample(self):
        n = self.frames()
        if n is not None:
            self.samples.append((time.time(), n))

    def frame_at(self, t: float) -> int:
        """Frame written at wall clock time t: the file grows in chunks, so the
        earliest offset seen around t is the one closest to real time."""
        rate = self.header[3]
        near = [(s, n) for s, n in self.samples if abs(s - t) < 6] or self.samples
        offset = min(s - n / rate for s, n in near)
        return int((t - offset) * rate)

    def read(self) -> tuple[list[float], list[float], int]:
        offset, code, channels, rate, bits = self.header
        data = self.path.read_bytes()[offset:]
        width = bits // 8
        count = len(data) // (channels * width) * channels
        if code == 3:
            s = struct.unpack_from(f"<{count}f", data)
        else:
            s = [x / 32768 for x in struct.unpack_from(f"<{count}h", data)]
        return list(s[0::channels]), list(s[1::channels]), rate


def window_power(track, t0: float, t1: float, step: float = 0.05):
    """(left, right) mean square of 50 ms windows from t0 to t1."""
    left, right, rate, _ = track
    out = []
    t = t0
    while t + step <= t1:
        a = track_frame(track, t)
        b = a + int(step * rate)
        if a < 0 or b > len(left):
            out.append((0.0, 0.0))
        else:
            out.append(
                (
                    sum(x * x for x in left[a:b]) / (b - a),
                    sum(x * x for x in right[a:b]) / (b - a),
                )
            )
        t += step
    return out


def track_frame(track, t):
    return track[3].frame_at(t)


def db(power: float) -> float:
    return 10 * math.log10(max(power, 1e-12))


def measure(tracks, press: float, release: float) -> dict:
    """Loop and stop levels of the whole mix (both tracks' power summed)."""

    def mix(t0, t1):
        parts = [window_power(t, t0, t1) for t in tracks]
        return [
            (sum(p[i][0] for p in parts), sum(p[i][1] for p in parts))
            for i in range(len(parts[0]))
        ]

    def per_track(t0, t1):
        return [
            statistics.median(db(l + r) for l, r in window_power(t, t0, t1))
            for t in tracks
        ]

    ambient = mix(press - 1.5, press - 0.2)
    loop = mix(press + 2.0, release - 0.2)
    stop = mix(release, release + 1.5)
    loudest = max(stop, key=lambda p: p[0] + p[1])
    loop_db = statistics.median(db(l + r) for l, r in loop)
    loop_balance = db(sum(l for l, _ in loop)) - db(sum(r for _, r in loop))
    return {
        "ambient": statistics.median(db(l + r) for l, r in ambient),
        "loop": loop_db,
        "stop": db(sum(loudest)),
        "excess": db(sum(loudest)) - loop_db,
        "loop_lr": loop_balance,
        "stop_lr": db(loudest[0]) - db(loudest[1]),
        "loop_tracks": per_track(press + 2.0, release - 0.2),
        "stop_tracks": [
            max(db(l + r) for l, r in window_power(t, release, release + 1.5))
            for t in tracks
        ],
    }


def write_config():
    """The plugin on or off, and no music in the game's mix."""
    cfg = DATA / "SpaceEngineers.cfg"
    text = cfg.read_text(encoding="utf-8-sig")
    text = re.sub(
        r"\s*<item>\s*<Key>Music_Volume</Key>.*?</item>", "", text, flags=re.S
    )
    text = text.replace(
        "<dictionary>",
        "<dictionary>\n      <item>\n        <Key>Music_Volume</Key>\n        <Value>\n"
        '          <Value xsi:type="xsd:string">0</Value>\n        </Value>\n      </item>',
        1,
    )
    cfg.write_text(text, encoding="utf-8")
    storage = DATA / "Storage"
    storage.mkdir(parents=True, exist_ok=True)
    (storage / "RaytracedAudio.cfg").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n'
        f"<Config><Enabled>{'false' if PLUGIN_OFF else 'true'}</Enabled></Config>\n"
    )


def first_person(api: RemoteAPI, want: bool):
    for _ in range(4):
        if api.get_view().get("firstPerson") == want:
            return
        api.key("V")
        time.sleep(1)
    raise RuntimeError(f"could not switch first person to {want}")


def look_up(api: RemoteAPI):
    """Aim at the sky: no block, voxel or tree in reach of the tool."""
    c = api.get_character()
    p, up, f = c["position"], c["up"], c["forward"]
    api.character_look_at(
        *[p[i] + up[i] * 40 + f[i] * 20 for i in range(3)], tolerance=5
    )


def log_time(line: str) -> float:
    """Epoch seconds of a game log line (local time)."""
    return datetime.strptime(line[:23], "%Y-%m-%d %H:%M:%S.%f").timestamp()


def main() -> int:
    slot = slot_env()
    world = stage_world(slot["client_id"])
    write_config()
    CAPTURE.unlink(missing_ok=True)
    GAME_WAV.unlink(missing_ok=True)
    started = time.time()
    env = dict(os.environ)
    env.update(
        RAYTRACED_AUDIO_NULL_OUTPUT="1",
        RAYTRACED_AUDIO_CAPTURE=str(CAPTURE),
        RAYTRACED_AUDIO_LOG_STATS="1",
        RAYTRACED_AUDIO_LOG_CUE="ToolPlay",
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
        "--audio-file",
        str(GAME_WAV),
    ]
    console = open(DATA / "tools-console.log", "w")
    game = subprocess.Popen(
        cmd, env=env, stdout=console, stderr=subprocess.STDOUT, start_new_session=True
    )
    (DATA / "rig.pid").write_text(str(game.pid))
    print(f"client pid {game.pid}, remote port {slot['port']}", flush=True)

    tracks = [Track(GAME_WAV)] + ([] if PLUGIN_OFF else [Track(CAPTURE)])
    done = threading.Event()

    def sampler():
        while not done.wait(0.05):
            for t in tracks:
                t.sample()

    threading.Thread(target=sampler, daemon=True).start()

    api = RemoteAPI(base_url=f"http://127.0.0.1:{slot['port']}", timeout=60)
    runs = []
    try:
        api.wait_for_api(max_wait=300)
        api.load(str(world))
        api.wait_for_state(ready=True, max_wait=300)
        time.sleep(5)
        have = {i["subtypeId"] for i in api.get_character_inventory()["items"]}
        for tool in TOOLS:
            if tool not in have:
                api.add_inventory_item("MyObjectBuilder_PhysicalGunObject", tool)
        for view in VIEWS:
            for tool in TOOLS:
                api.character_equip(tool)
                time.sleep(1)
                first_person(api, view == "first")
                look_up(api)
                time.sleep(2)
                press = time.time()
                api.character_primary_action(True)
                time.sleep(HOLD)
                release = time.time()
                api.character_primary_action(False)
                time.sleep(3)
                runs.append((view, tool, press, release))
                print(f"{view} {tool}: held {release - press:.1f} s", flush=True)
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
    takes = [l for l in lines if ": take " in l]
    for l in takes + [l for l in lines if "cues (" in l][-1:]:
        print("  log:", l.split("RaytracedAudio:", 1)[1].strip()[:300])

    failures = []
    if not runs:
        failures.append("no tool was used")
    for view, tool, press, release in runs:
        taken = [l for l in takes if press <= log_time(l) <= release + 3]
        if view == "first" and taken:
            failures.append(f"{view} {tool}: {len(taken)} voices taken over")
    data = [(*t.read(), t) for t in tracks if t.header]
    names = ["game"] + ([] if PLUGIN_OFF else ["plugin"])
    print(
        f"{'view':6} {'tool':17} {'ambient':>8} {'loop':>7} {'stop':>7} {'excess':>7}"
        f" {'loop L-R':>9} {'stop L-R':>9}  per track loop / stop ({', '.join(names)})"
    )
    for view, tool, press, release in runs:
        m = measure(data, press, release)
        per = ", ".join(
            f"{a:.1f}/{b:.1f}" for a, b in zip(m["loop_tracks"], m["stop_tracks"])
        )
        print(
            f"{view:6} {tool:17} {m['ambient']:8.1f} {m['loop']:7.1f} {m['stop']:7.1f}"
            f" {m['excess']:+7.1f} {m['loop_lr']:+9.1f} {m['stop_lr']:+9.1f}  {per}",
            flush=True,
        )
        if m["excess"] > STOP_EXCESS_DB:
            failures.append(f"{view} {tool}: stop {m['excess']:+.1f} dB over the loop")

    print("FAIL: " + "; ".join(failures) if failures else "PASS")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
