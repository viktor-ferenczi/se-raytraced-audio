"""Moving against standing still in Octahedron Design (SE-2897, Linux).

In the isolated client of rig.py, in a copy of the offline Octahedron Design
world (as lounge.py), the character stands in Alpha Station's lounge with the
jukebox playing, then walks laps around it, stands again and walks again.
The native library records the session (RAYTRACED_AUDIO_RECORD): every call
of the plugin, every tick's statistics and the game process's CPU time.

While it runs, the script samples the GPU's busy share (amdgpu's
gpu_busy_percent, or nvidia-smi), the game's video memory (its DRM fdinfo, or
nvidia-smi) and the game's frame interval (Remote's perf_health), each for
the standing and the walking phases. It then prints the recording's summary
from native/raytraced-audio's replay example (--analyze): ticks, their
parts, the CPU, and how far the capture's level strays from the 200 ms
around it.

    RIG_GPU=1        walk the early rays on the GPU (RAYTRACED_AUDIO_GPU)
    RIG_LABEL=name   the files are <appdata>/motion-<name>.{rec,wav,json}
    RIG_REPLAY=path  the replay example binary (default: the release build)
    RIG_LAPS=3       laps of each walking phase
    RIG_BIN64        the game's Bin64, for a Pulsar that doesn't know it

Run from the workspace root (~/ws/se), with lounge.py's setup:

    uv run --project ~/.claude/skills/se-remote python \\
        se1/plugins/se-raytraced-audio/tests/ingame/motion.py
"""

import json
import os
import re
import signal
import subprocess
import sys
import threading
import time
from pathlib import Path

import httpx

sys.path.insert(0, str(Path(__file__).parent))
from lounge import JUKEBOX, LOOP, SPOT, Station, stage  # noqa: E402
from rig import CLIENT, DATA, REPO, WORKSPACE, slot_env  # noqa: E402
from se_remote import RemoteAPI, SetOp  # noqa: E402

GPU = os.environ.get("RIG_GPU") == "1"
LABEL = os.environ.get("RIG_LABEL", "gpu" if GPU else "cpu")
LAPS = int(os.environ.get("RIG_LAPS", "3"))
REPLAY = Path(
    os.environ.get(
        "RIG_REPLAY", REPO / "native/raytraced-audio/target/release/examples/replay"
    )
)


def game_pid() -> int | None:
    """The client's own process: the one whose command line has its appdata folder."""
    for p in Path("/proc").iterdir():
        if not p.name.isdigit():
            continue
        try:
            cmd = (p / "cmdline").read_bytes().split(b"\0")
        except OSError:
            continue
        if cmd and cmd[0].endswith(b"Interim.bin") and str(DATA).encode() in cmd:
            return int(p.name)
    return None


def gpu_busy() -> float | None:
    for f in Path("/sys/class/drm").glob("card*/device/gpu_busy_percent"):
        return float(f.read_text())
    try:
        out = subprocess.run(
            [
                "nvidia-smi",
                "--query-gpu=utilization.gpu",
                "--format=csv,noheader,nounits",
            ],
            capture_output=True,
            text=True,
        ).stdout.split()
        return max(float(v) for v in out) if out else None
    except FileNotFoundError:
        return None


def vram_mib(pid: int) -> float | None:
    """The process's video memory: amdgpu's fdinfo, or nvidia-smi's compute apps."""
    total, seen = 0, set()
    for fd in Path(f"/proc/{pid}/fdinfo").glob("*"):
        try:
            text = fd.read_text()
        except OSError:
            continue
        client = re.search(r"drm-client-id:\s+(\d+)", text)
        vram = re.search(r"drm-memory-vram:\s+(\d+) KiB", text)
        if client and vram and client.group(1) not in seen:
            seen.add(client.group(1))
            total += int(vram.group(1))
    if seen:
        return total / 1024
    try:
        out = subprocess.run(
            [
                "nvidia-smi",
                "--query-compute-apps=pid,used_memory",
                "--format=csv,noheader,nounits",
            ],
            capture_output=True,
            text=True,
        ).stdout
    except FileNotFoundError:
        return None
    for line in out.splitlines():
        p, mem = (v.strip() for v in line.split(","))
        if int(p) == pid:
            return float(mem)
    return None


class Sampler(threading.Thread):
    """GPU busy share and the game's VRAM every half second, by phase."""

    def __init__(self, pid: int):
        super().__init__(daemon=True)
        self.pid, self.phase, self.stop = pid, "load", False
        self.busy: dict[str, list[float]] = {}
        self.vram: dict[str, list[float]] = {}

    def run(self):
        while not self.stop:
            b, v = gpu_busy(), vram_mib(self.pid)
            if b is not None:
                self.busy.setdefault(self.phase, []).append(b)
            if v is not None:
                self.vram.setdefault(self.phase, []).append(v)
            time.sleep(0.5)


def mean(v):
    return round(sum(v) / len(v), 1) if v else None


def main() -> int:
    slot = slot_env()
    world = stage(slot["client_id"])
    rec = DATA / f"motion-{LABEL}.rec"
    capture = DATA / f"motion-{LABEL}.wav"
    capture.unlink(missing_ok=True)
    env = dict(os.environ)
    env.update(
        RAYTRACED_AUDIO_NULL_OUTPUT="1",
        RAYTRACED_AUDIO_CAPTURE=str(capture),
        RAYTRACED_AUDIO_LOG_STATS="1",
        RAYTRACED_AUDIO_RECORD=str(rec),
        RAYTRACED_AUDIO_GPU="1" if GPU else "0",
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
    if os.environ.get("RIG_BIN64"):
        cmd += ["-bin64", os.environ["RIG_BIN64"]]
    console = open(DATA / f"motion-{LABEL}-console.log", "w")
    game = subprocess.Popen(
        cmd, env=env, stdout=console, stderr=subprocess.STDOUT, start_new_session=True
    )
    (DATA / "rig.pid").write_text(str(game.pid))
    print(f"client pid {game.pid}, remote port {slot['port']}, GPU {GPU}", flush=True)
    api = RemoteAPI(base_url=f"http://127.0.0.1:{slot['port']}", timeout=90)
    frames: dict[str, list[float]] = {}
    sampler = None
    try:
        api.wait_for_api(max_wait=900)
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
                    api.key("Enter")
            except httpx.HTTPStatusError:
                pass
            time.sleep(2)
        pid = game_pid()
        sampler = Sampler(pid)
        sampler.start()
        time.sleep(5)
        station = Station(api)
        spot = station.world(SPOT)[0]
        api.character_teleport(spot[0], spot[1] + 0.3, spot[2])
        time.sleep(2)
        if api.get_character()["jetpack"]:
            api.key("X")
        api.batch(sets=[SetOp.action(station.id, JUKEBOX, "PlaySound")])
        time.sleep(8)
        loop = station.world(*LOOP)

        def phase(name: str, walk: bool):
            sampler.phase = name
            api.perf_health()  # starts its window
            if walk:
                for _ in range(LAPS):
                    for p in loop:
                        api.character_move_to(*p, speed="walk", timeout=20, reach=0.8)
            else:
                time.sleep(15)
            frames.setdefault(name.rstrip("12"), []).append(
                api.perf_health().get("frameAvgMs")
            )

        phase("still1", False)
        phase("walking1", True)
        phase("still2", False)
        phase("walking2", True)
        sampler.phase = "end"
    finally:
        if sampler:
            sampler.stop = True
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

    def by(d, name):
        return [v for k, vs in d.items() if k.rstrip("12") == name for v in vs]

    result = {"label": LABEL, "gpu": GPU}
    for name in ("still", "walking"):
        result[name] = {
            "gpu_busy_pct": mean(by(sampler.busy, name)),
            "game_vram_mib": mean(by(sampler.vram, name)),
            "frame_interval_ms": mean([v for v in frames.get(name, []) if v]),
        }
    print(json.dumps(result), flush=True)
    analysis = subprocess.run(
        [str(REPLAY), "--analyze", str(rec), str(capture)],
        capture_output=True,
        text=True,
    )
    print(analysis.stdout + analysis.stderr, flush=True)
    result["analysis"] = analysis.stdout
    (DATA / f"motion-{LABEL}.json").write_text(json.dumps(result, indent=1))
    ok = "moving:" in analysis.stdout and "still:" in analysis.stdout
    print("PASS" if ok else "FAIL: no moving and standing numbers", flush=True)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
