"""In-game smoke test of Raytraced Audio on Linux.

Starts an isolated headless Pulsar client (slot from testing/parallel-test-work),
loads a world whose station hums with block sounds, lets the plugin render into
the void with a WAV capture, then checks the game log and the capture. Prints PASS/FAIL.

Options (environment):
    RIG_WORLD=RemoteAPITestSpace   world from ~/.config/SpaceEngineers/Saves/1234567892
    RIG_REALISTIC=1                switch the copy to realistic sound
    RIG_EXPECT_NO_VOICES=1         pass only if no voice was taken over (realistic in vacuum)
    RIG_TELEPORT=x,y,z             move the character there once the world is loaded
    RIG_SLOT_TASK=raytraced-audio  slot task name; the instance is ~/.se-test/<task>-c0 and its -data
    RIG_CLIENT, RIG_DATA           other Pulsar and appdata folders
    RIG_EXPECT_NATIVE=text         the native library path logged must contain this
    RIG_EXPECT_REFUSED=1           pass only if Pulsar refused the native asset's hash
                                   and the plugin never started
    RIG_SE_REMOTE=folder           the se-remote client to use instead of ~/.claude/skills/se-remote

Run from the workspace root (~/ws/se):

    uv run --project ~/.claude/skills/se-remote python \
        se1/plugins/se-raytraced-audio/tests/ingame/rig.py

Expects the instance prepared as described in tests/ingame/README.md.
"""

import os
import re
import shutil
import signal
import struct
import subprocess
import sys
import time
from pathlib import Path

# RIG_SE_REMOTE: another se-remote client folder, for a host whose skill copy is older
sys.path.insert(
    0, os.environ.get("RIG_SE_REMOTE", str(Path.home() / ".claude/skills/se-remote"))
)
from se_remote import RemoteAPI  # noqa: E402

WORKSPACE = Path.home() / "ws/se"
REPO = WORKSPACE / "se1/plugins/se-raytraced-audio"
SLOT_TASK = os.environ.get("RIG_SLOT_TASK", "raytraced-audio")
CLIENT = Path(os.environ.get("RIG_CLIENT", Path.home() / f".se-test/{SLOT_TASK}-c0"))
DATA = Path(os.environ.get("RIG_DATA", f"{CLIENT}-data"))
WORLD_NAME = os.environ.get("RIG_WORLD", "RemoteAPITestEarthPlanet")
WORLDS = Path.home() / ".config/SpaceEngineers/Saves/1234567892"
REALISTIC = os.environ.get("RIG_REALISTIC") == "1"
EXPECT_NO_VOICES = os.environ.get("RIG_EXPECT_NO_VOICES") == "1"
SOUND_SECONDS = float(os.environ.get("RIG_SOUND_SECONDS", "20"))
TELEPORT = os.environ.get("RIG_TELEPORT")
EXPECT_NATIVE = os.environ.get("RIG_EXPECT_NATIVE")
EXPECT_REFUSED = os.environ.get("RIG_EXPECT_REFUSED") == "1"


def slot_env() -> dict:
    out = subprocess.run(
        [str(WORKSPACE / "testing/parallel-test-work/slot.sh"), "claim", SLOT_TASK],
        capture_output=True,
        text=True,
        check=True,
    ).stdout.strip()
    slot = int(out.split()[-1])
    env = subprocess.run(
        [str(WORKSPACE / "testing/parallel-test-work/slot.sh"), "env", str(slot)],
        capture_output=True,
        text=True,
        check=True,
    ).stdout
    values = dict(re.findall(r"^(\w+)=(\S+)", env, re.M))
    return {
        "port": int(values["REMOTE_PORT_BASE"]),
        "client_id": int(values["CLIENT_ID_BASE"]),
    }


def stage_world(client_id: int) -> Path:
    """A fresh copy of the world, with the sound mode the run asks for."""
    world = DATA / "Saves" / str(client_id) / WORLD_NAME
    shutil.rmtree(world, ignore_errors=True)
    shutil.copytree(WORLDS / WORLD_NAME, world)
    for name in ("Sandbox_config.sbc", "Sandbox.sbc"):
        f = world / name
        text = f.read_text()
        text = re.sub(
            r"<RealisticSound>\w+</RealisticSound>",
            f"<RealisticSound>{str(REALISTIC).lower()}</RealisticSound>",
            text,
        )
        f.write_text(text)
    return world


def wav_stats(path: Path) -> dict:
    data = path.read_bytes()
    rate = struct.unpack_from("<I", data, 24)[0]
    count = (len(data) - 44) // 8 * 2  # whole stereo frames, whatever the header says
    samples = struct.unpack_from(f"<{count}f", data, 44)
    left, right = samples[0::2], samples[1::2]
    n = len(left)
    peak = max((abs(s) for s in samples), default=0.0)
    rms = (sum(s * s for s in samples) / max(1, len(samples))) ** 0.5
    side = (sum((l - r) ** 2 for l, r in zip(left, right)) / max(1, n)) ** 0.5
    return {
        "seconds": n / rate,
        "peak": peak,
        "rms": rms,
        "side_rms": side,
        "rate": rate,
    }


def main() -> int:
    slot = slot_env()
    world = stage_world(slot["client_id"])
    print(f"world {WORLD_NAME}, realistic sound {REALISTIC}", flush=True)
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
    console = open(DATA / "rig-console.log", "w")
    game = subprocess.Popen(
        cmd, env=env, stdout=console, stderr=subprocess.STDOUT, start_new_session=True
    )
    (DATA / "rig.pid").write_text(str(game.pid))
    print(f"client pid {game.pid}, remote port {slot['port']}", flush=True)

    api = RemoteAPI(base_url=f"http://127.0.0.1:{slot['port']}")
    failures = []
    try:
        api.wait_for_api(max_wait=300)
        api.load(str(world))
        api.wait_for_state(ready=True, max_wait=300)
        time.sleep(5)
        if TELEPORT:
            print("teleport:", api.character_teleport(*map(float, TELEPORT.split(","))))
        time.sleep(SOUND_SECONDS)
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
    lines = [l for l in text.splitlines() if "RaytracedAudio:" in l]
    for l in lines:
        print("  log:", l.split("RaytracedAudio:", 1)[1].strip()[:200])

    if EXPECT_REFUSED:
        pulsar_log = CLIENT / "Legacy/info.log"
        refused = [
            l
            for l in pulsar_log.read_text(errors="replace").splitlines()
            if "did not match its Sha256" in l
        ]
        for l in refused[:3]:
            print("  pulsar:", l.strip()[:300])
        if not refused:
            failures.append("Pulsar did not refuse the asset")
        if lines:
            failures.append("the plugin ran although its asset was refused")
        print("FAIL: " + "; ".join(failures) if failures else "PASS")
        return 1 if failures else 0

    loaded = [l for l in lines if "native library loaded from" in l]
    if EXPECT_NATIVE and not any(EXPECT_NATIVE in l for l in loaded):
        failures.append(f"native library not loaded from a path with {EXPECT_NATIVE}")
    if not any("engine started" in l for l in lines):
        failures.append("engine did not start")
    voices = [int(m) for m in re.findall(r"Raytraced Audio: (\d+) voices", text)]
    print(f"voices over time: {voices}")
    if EXPECT_NO_VOICES:
        if any(voices):
            failures.append("voices were taken over, expected none")
    elif not voices or max(voices) == 0:
        failures.append("no voice was taken over")
    audible = [int(m) for m in re.findall(r"\((\d+) audible in XAudio2\)", text)]
    if any(audible):
        failures.append(f"voices we render still audible in XAudio2: {audible}")
    ticks = [float(m) for m in re.findall(r"\((\d+) ticks\)", text)]
    if not ticks or max(ticks) == 0:
        failures.append("simulation never ticked")
    if (
        "Exception" in text
        and "RaytracedAudio" in text
        and "disabled after an error" in text
    ):
        failures.append("plugin disabled itself after an error")

    if capture.exists():
        stats = wav_stats(capture)
        print("capture:", {k: round(v, 5) for k, v in stats.items()})
        if not EXPECT_NO_VOICES and stats["peak"] < 1e-3:
            failures.append("capture is silent")
        if not EXPECT_NO_VOICES and stats["side_rms"] < 1e-5:
            failures.append("capture has no stereo difference")
    else:
        failures.append("no capture written")

    print("FAIL: " + "; ".join(failures) if failures else "PASS")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
