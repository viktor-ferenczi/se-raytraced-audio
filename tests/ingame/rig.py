"""In-game smoke test of Raytraced Audio (Linux, or the Windows build under Proton).

Starts an isolated Pulsar client, headless on Linux (slot from testing/parallel-test-work),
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
    RIG_PROTON=1                   run Pulsar Legacy (Windows) under Proton instead of
                                   Pulsar Interim, see "Under Proton" in README.md
    RIG_PROTON_DIR, RIG_PROTON_PREFIX  Proton's folder and the prefix (STEAM_COMPAT_DATA_PATH)
    RIG_DISPLAY=:1                 the X display the game runs on under Proton
    RIG_BIN64                      the game's Bin64, for a Pulsar that doesn't know it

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
PROTON = os.environ.get("RIG_PROTON") == "1"
# Under Proton: Proton's folder, the prefix (STEAM_COMPAT_DATA_PATH) and the X display
PROTON_DIR = Path(os.environ.get("RIG_PROTON_DIR", Path.home() / ".se-test/proton"))
PROTON_PREFIX = Path(
    os.environ.get("RIG_PROTON_PREFIX", Path.home() / f".se-test/{SLOT_TASK}-compat")
)
PULSAR_WIN = PROTON_PREFIX / "pfx/drive_c/users/steamuser/AppData/Roaming/Pulsar"
CLIENT = Path(
    os.environ.get(
        "RIG_CLIENT",
        PULSAR_WIN if PROTON else Path.home() / f".se-test/{SLOT_TASK}-c0",
    )
)
DATA = Path(
    os.environ.get(
        "RIG_DATA",
        (
            Path.home() / f".se-test/{SLOT_TASK}-c0-data"
            if PROTON and "RIG_CLIENT" not in os.environ
            else f"{CLIENT}-data"
        ),
    )
)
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


def win(path) -> str:
    """A Linux path as Wine sees it."""
    return "Z:" + str(path).replace("/", "\\")


def wait_api(api: RemoteAPI, max_wait: float) -> None:
    """Waits for Remote to answer. A game starting under Proton can leave a
    request unanswered for longer than the client's timeout."""
    deadline = time.time() + max_wait
    while True:
        try:
            api.wait_for_api(max_wait=max(1, deadline - time.time()))
            return
        except Exception:
            if time.time() > deadline:
                raise
            time.sleep(2)


def launch(slot: dict, env: dict, console) -> subprocess.Popen:
    """Starts the isolated client: Pulsar Interim headless, or Pulsar Legacy
    under Proton (RIG_PROTON) on the X display in RIG_DISPLAY. Paths in the
    plugin's RAYTRACED_AUDIO_* variables are given as Linux paths."""
    common = [
        "-multiInstance",
        "-noprompt",
        "-noupdate",
        "-nosplash",
        "-sources",
        "-lazySteam",
        "--no-steam",
        "--client-id",
        str(slot["client_id"]),
    ]
    env = dict(env)
    if os.environ.get("RIG_BIN64"):
        common += ["-bin64", os.environ["RIG_BIN64"]]
    if not PROTON:
        cmd = [str(CLIENT / "Interim.bin"), *common, "-appdata", str(DATA)]
        cmd += ["--headless", "--quality", "minimal", "--resolution", "640x480"]
        memory = "6"
    else:
        for key in (
            "RAYTRACED_AUDIO_CAPTURE",
            "RAYTRACED_AUDIO_NATIVE",
            "RAYTRACED_AUDIO_POSE_TRACE",
        ):
            if env.get(key, "").startswith("/"):
                env[key] = win(env[key])
        # Media paths as Steam sets them: Proton's media converter then hands out
        # its silent placeholder for WMA, which it has no decoder for
        media = PROTON_PREFIX / "fozmediav1"
        media.mkdir(exist_ok=True)
        for name in ("transcoded_audio.foz", "transcoded_video.foz"):
            if not (media / name).exists():
                (media / name).write_bytes(b"\x81FOSSILIZEDB\x00\x00\x00\x06")
        env.update(
            STEAM_COMPAT_MEDIA_PATH=str(media),
            STEAM_COMPAT_TRANSCODED_MEDIA_PATH=str(media),
            STEAM_COMPAT_PROTON=str(PROTON_DIR),
            STEAM_COMPAT_DATA_PATH=str(PROTON_PREFIX),
            STEAM_COMPAT_CLIENT_INSTALL_PATH=str(Path.home() / ".steam/steam"),
            SteamAppId="244850",
            SteamGameId="244850",
            DISPLAY=os.environ.get("RIG_DISPLAY", ":1"),
            WINEDEBUG="-all",
            # No vsync, so the frame time is the game's, not the display's
            DXVK_CONFIG="dxgi.syncInterval = 0",
        )
        env.pop("WAYLAND_DISPLAY", None)
        if os.environ.get("RIG_BIN64") and os.environ["RIG_BIN64"].startswith("/"):
            common[-1] = win(common[-1])
        cmd = [
            str(PROTON_DIR / "proton"),
            "run",
            "C:\\users\\steamuser\\AppData\\Roaming\\Pulsar\\Legacy.exe",
            *common,
            "-appdata",
            win(DATA),
        ]
        memory = "10"
    cmd = [
        str(WORKSPACE / "testing/parallel-test-work/run-test.sh"),
        "se1",
        memory,
        "--",
        *cmd,
    ]
    return subprocess.Popen(
        cmd,
        env=env,
        stdin=subprocess.DEVNULL,
        stdout=console,
        stderr=subprocess.STDOUT,
        start_new_session=True,
    )


def stop(game: subprocess.Popen) -> None:
    """Waits for the client to exit after an exit call, kills it otherwise
    (under Proton, with every process of the rig's own prefix)."""
    try:
        game.wait(timeout=90)
    except subprocess.TimeoutExpired:
        os.killpg(game.pid, signal.SIGTERM)
        game.wait(timeout=30)
    if PROTON:
        env = dict(os.environ, WINEPREFIX=str(PROTON_PREFIX / "pfx"))
        subprocess.run(
            [str(PROTON_DIR / "files/bin/wineserver"), "-k"], env=env, check=False
        )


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
    console = open(DATA / "rig-console.log", "w")
    game = launch(slot, env, console)
    (DATA / "rig.pid").write_text(str(game.pid))
    print(f"client pid {game.pid}, remote port {slot['port']}", flush=True)

    api = RemoteAPI(base_url=f"http://127.0.0.1:{slot['port']}")
    failures = []
    try:
        wait_api(api, 600 if PROTON else 300)
        api.load(win(world) if PROTON else str(world))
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
        stop(game)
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
