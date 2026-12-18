"""Volume sliders of Raytraced Audio (Linux).

In open space in RemoteAPITestSpace, in third person, the character's
jetpack (the Characters slider) runs the whole time. The rig holds two
things up into the sky in turn and switches them on and off: a grinder (the
Tools slider) and a rapid-fire rifle (the Weapons slider). For each slider
setting it records the plugin's capture with the jetpack alone, then with
the grinder and with the rifle. The jetpack's level is its segment's power,
the grinder's and the rifle's are their segment's power minus that.

The sliders are moved while the world runs, through the plugin's settings
screen (Escape, Plugins, Raytraced Audio, Settings). Halving a slider has to
drop its source by 6 dB and leave the others within the tolerance. The
grinder and the rifle are also set to 0 %, where they have to be gone (more
than 25 dB down). Sliders not named here are set to 0 %. Prints a table and
PASS/FAIL.

The engine's ear adapts to loud scenes: above about 80 dB SPL it plays a
level change at half its size, and its limiter caps the peaks. Held this
close, the sources are far above that at 100 %, so the rig sets the plugin's
Loudness to its lowest (0.05) and starts the grinder and the jetpack at 50 %
and the rifle at 2 %. The rifle is still above the band at 1 %, the lowest
step, so its halving may measure anywhere from 3 to 6 dB.

Options (environment):
    RIG_TOLERANCE=1.5   dB (2.5 with footsteps)
    RIG_SCENE=footsteps walk on Earth instead: Your footsteps against
                        Characters, and the Interface slider's multiplier

Run from the workspace root (~/ws/se):

    uv run --project ~/.claude/skills/se-remote python \\
        se1/plugins/se-raytraced-audio/tests/ingame/volumes.py

Expects the instance prepared as described in tests/ingame/README.md.
"""

import math
import re
import os
import signal
import subprocess
import sys
import threading
import time
from datetime import datetime
from pathlib import Path

# held: in open space, 130 m from the nearest grid, only the character's own
# sources. footsteps: walking on Earth.
SCENE = os.environ.get("RIG_SCENE", "held")
os.environ.setdefault(
    "RIG_WORLD",
    "RemoteAPITestSpace" if SCENE == "held" else "RemoteAPITestEarthPlanet",
)
sys.path.insert(0, str(Path(__file__).parent))
from rig import CLIENT, DATA, WORKSPACE, slot_env, stage_world  # noqa: E402
from se_remote import RemoteAPI  # noqa: E402
from tools import Track, first_person, look_up, write_config  # noqa: E402

# The median step moves up to 2 dB between settings as the walk's speed and
# footing vary
TOLERANCE = float(os.environ.get("RIG_TOLERANCE", "1.5" if SCENE == "held" else "2.5"))
CAPTURE = DATA / "capture.wav"
SLIDERS = {
    "Thrusters": "ThrusterVolume",
    "Weapons": "WeaponVolume",
    "Tools": "ToolVolume",
    "Blocks": "BlockVolume",
    "Sound blocks": "SoundBlockVolume",
    "Characters": "CharacterVolume",
    "Your footsteps": "YourFootstepVolume",
    "Impacts": "ImpactVolume",
    "Interface": "InterfaceVolume",
}
# The jetpack plays throughout; these are held and switched on in turn
HELD = {"Tools": "AngleGrinderItem", "Weapons": "RapidFireAutomaticRifleItem"}
SOURCES = ["Tools", "Weapons", "Characters"]
# Slider values before halving, low enough for the ear to hold still (the
# rifle's shots are the loudest by far)
BASES = {"Tools": 50, "Weapons": 2, "Characters": 50}
# Louder than the ear's comfortable band (80 dB SPL) at the lowest slider step
ABOVE_BAND = {"Weapons"}
# (label, slider values in %)
SETTINGS = (
    [("base", BASES)]
    + [(f"{s} halved", {**BASES, s: BASES[s] // 2}) for s in SOURCES]
    + [(f"{s} 0 %", {**BASES, s: 0}) for s in ("Tools", "Weapons")]
    + [("base again", BASES)]
)
if SCENE == "footsteps":
    # Other characters' slider must leave your own steps alone. Interface
    # sounds (the settings screen's clicks) are the game's: the plugin logs
    # the multiplier it gives them.
    SOURCES = ["Your footsteps"]
    BASES = {"Your footsteps": 50, "Characters": 50, "Interface": 25}
    SETTINGS = [
        ("base", BASES),
        ("Your footsteps halved", {**BASES, "Your footsteps": 25}),
        ("Characters 0 %", {**BASES, "Characters": 0}),
        ("Your footsteps 0 %", {**BASES, "Your footsteps": 0}),
        ("base again", BASES),
    ]
SETTLE = 2.0
MEASURE = 4.0
# The jetpack's own wobble limits how far down a muted source can be measured
SILENT_DB = 25.0


def mean_power(track: Track, samples, t0: float, t1: float) -> float:
    left, right, rate = samples
    a, b = track.frame_at(t0), track.frame_at(t1)
    if a < 0 or b > len(left) or b <= a:
        raise RuntimeError(f"capture does not cover {t0:.1f}..{t1:.1f}")
    return sum(x * x + y * y for x, y in zip(left[a:b], right[a:b])) / (b - a)


def log_time(line: str) -> float:
    return datetime.strptime(line[:23], "%Y-%m-%d %H:%M:%S.%f").timestamp()


def db(power: float) -> float:
    return 10 * math.log10(max(power, 1e-12))


def open_settings(api: RemoteAPI):
    """Escape, Plugins, the plugin's details, Settings: the plugin's own screen on top."""
    api.key("Escape")
    api.wait_for_screen("MyGuiScreenMainMenu", max_wait=10)
    api.control_click(text="Plugins")
    api.wait_for_screen("MainPluginMenu", max_wait=10)
    api.control_click(text="Raytraced Audio", double_click=True)
    api.wait_for_screen("PluginDetailMenu", max_wait=10)
    api.control_click(text="Settings")
    api.wait_for_screen("SettingsScreen", max_wait=10)


def close_menus(api: RemoteAPI):
    """Close every screen above the game's HUD, top first, so the game runs again.
    A screen closed this way does not undo the pause the game menu set."""
    for _ in range(10):
        screens = api.list_screens()
        top = len(screens) - 1
        if top < 0 or screens[top].get("type") in (
            "MyGuiScreenGamePlay",
            "MyGuiScreenHudSpace",
        ):
            if api.get_state().get("paused"):
                api.unpause()
            return
        api.close_screen(top)
        time.sleep(0.3)
    raise RuntimeError(
        f"menus left open: {[s.get('type') for s in api.list_screens()]}"
    )


def set_sliders(api: RemoteAPI, values: dict[str, int]):
    open_settings(api)
    for group, name in SLIDERS.items():
        api.control_set(name, values.get(group, 0))
    close_menus(api)


def jetpack(api: RemoteAPI, on: bool):
    for _ in range(5):
        if api.get_character().get("jetpack") == on:
            return
        api.key("X", hold_frames=2)
        time.sleep(0.5)
    raise RuntimeError(f"could not switch the jetpack to {on}")


def segment(start, stop) -> tuple[float, float]:
    """Switch a source on, measure after it settled, switch it off and let it ring out."""
    start()
    time.sleep(SETTLE)
    t0 = time.time()
    time.sleep(MEASURE)
    t1 = time.time()
    stop()
    time.sleep(SETTLE)
    return t0, t1


def scene(api: RemoteAPI, windows: dict):
    api.add_inventory_item("MyObjectBuilder_PhysicalGunObject", HELD["Tools"])
    api.add_inventory_item("MyObjectBuilder_PhysicalGunObject", HELD["Weapons"])
    api.add_inventory_item(
        "MyObjectBuilder_AmmoMagazine", "RapidFireAutomaticRifleGun_Mag_50rd", 30
    )
    api.character_equip(HELD["Tools"])
    time.sleep(1)
    first_person(api, False)
    look_up(api)
    jetpack(api, True)
    for label, values in SETTINGS:
        set_sliders(api, values)
        api.character_equip(HELD["Tools"])
        time.sleep(SETTLE)
        t0 = time.time()
        time.sleep(MEASURE)
        windows[label, "Characters"] = (t0, time.time())
        for source, item in HELD.items():
            api.character_equip(item)
            look_up(api)
            windows[label, source] = segment(
                lambda: api.character_primary_action(True),
                lambda: api.character_primary_action(False),
            )
        print(f"{label}: measured", flush=True)


def walk_scene(api: RemoteAPI, windows: dict):
    """Walk 4 m back and forth for each setting."""
    if api.get_view().get("controlledEntityId") != api.get_view().get(
        "localCharacterId"
    ):
        api.key("F")  # out of the cockpit the world starts in
        time.sleep(2)
    first_person(api, True)
    c = api.get_character()
    p, f = c["position"], c["forward"]
    ends = [[p[i] + s * 2 * f[i] for i in range(3)] for s in (1, -1)]
    for label, values in SETTINGS:
        set_sliders(api, values)
        api.character_move_to(*ends[1], speed="walk", timeout=20, reach=0.5)
        t0 = time.time()
        for end in ends * 3:
            api.character_move_to(*end, speed="walk", timeout=20, reach=0.5)
        windows[label, "Your footsteps"] = (t0, time.time())
        print(f"{label}: measured", flush=True)


def check(failures: list, label: str, source: str, change: float, ratio: float):
    """A level change against the slider's ratio (0: the source must be gone)."""
    if ratio == 0:
        if change > -SILENT_DB:
            failures.append(f"{label}: {source} only {change:+.1f} dB")
        return
    expected = 20 * math.log10(ratio)
    # The ear plays a change above its band at half its size
    low = expected / 2 if source in ABOVE_BAND and ratio < 1 else expected
    if not expected - TOLERANCE <= change <= low + TOLERANCE:
        failures.append(
            f"{label}: {source} {change:+.1f} dB, expected {expected:+.1f} dB"
        )


def capture_levels(power: dict) -> dict:
    """The jetpack's level, and the others' over it."""
    return {
        (label, source): db(
            p if source == "Characters" else p - power[label, "Characters"]
        )
        for (label, source), p in power.items()
    }


def step_levels(windows: dict, lines: list[str]) -> dict:
    """
    The median peak of your footsteps in each window, as each voice's meter
    gave it: ahead of the engine's ear, which follows a scene of footsteps
    alone too much for a level of the capture to hold still.
    """
    steps = []
    for l in lines:
        m = re.search(r"voice \w*Steps\w*: .* peak (-?[\d.]+) dBFS", l)
        if m:
            steps.append((log_time(l), float(m.group(1))))
    out = {}
    for key, (t0, t1) in windows.items():
        # Logged 90 frames (1.5 s) after the step started
        peaks = sorted(p for t, p in steps if t0 + 1.5 <= t <= t1 + 1.5)
        out[key] = peaks[len(peaks) // 2] if peaks else -180.0
        print(f"{key[0]}: {len(peaks)} steps", flush=True)
    return out


def table(levels: dict, failures: list):
    def level(label: str, source: str) -> float:
        return levels[label, source]

    first, base_values = SETTINGS[0]
    base = {s: level(first, s) for s in SOURCES}
    print(
        f"{'setting':18}"
        + "".join(f" {s:>10} {'dBFS':>6} {'change':>6}" for s in SOURCES)
    )
    for label, values in SETTINGS:
        row = f"{label:18}"
        for source in SOURCES:
            value = level(label, source)
            change = value - base[source]
            row += f" {values[source]:8} % {value:6.1f} {change:+6.1f}"
            check(failures, label, source, change, values[source] / base_values[source])
        print(row, flush=True)


def main() -> int:
    slot = slot_env()
    world = stage_world(slot["client_id"])
    write_config()
    # The rifle's shots drive the output stage into its limiter even at 1 %:
    # the lowest loudness (-14 dB on every source) keeps the held sources
    # below it
    cfg = DATA / "Storage" / "RaytracedAudio.cfg"
    cfg.write_text(
        cfg.read_text().replace("</Config>", "<Loudness>0.05</Loudness></Config>")
    )
    CAPTURE.unlink(missing_ok=True)
    started = time.time()
    env = dict(os.environ)
    env.update(
        RAYTRACED_AUDIO_NULL_OUTPUT="1",
        RAYTRACED_AUDIO_CAPTURE=str(CAPTURE),
        RAYTRACED_AUDIO_LOG_STATS="1",
        RAYTRACED_AUDIO_LOG_CUE="Hud,Steps",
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
    console = open(DATA / "volumes-console.log", "w")
    game = subprocess.Popen(
        cmd, env=env, stdout=console, stderr=subprocess.STDOUT, start_new_session=True
    )
    (DATA / "rig.pid").write_text(str(game.pid))
    print(f"client pid {game.pid}, remote port {slot['port']}", flush=True)

    track = Track(CAPTURE)
    done = threading.Event()

    def sampler():
        while not done.wait(0.05):
            track.sample()

    threading.Thread(target=sampler, daemon=True).start()

    windows = {}
    api = RemoteAPI(base_url=f"http://127.0.0.1:{slot['port']}", timeout=60)
    try:
        api.wait_for_api(max_wait=300)
        api.load(str(world))
        api.wait_for_state(ready=True, max_wait=300)
        time.sleep(5)
        (scene if SCENE == "held" else walk_scene)(api, windows)
        time.sleep(2)  # the capture is appended every 500 ms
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
        # The sliders and the loudness are saved: later rigs start from the defaults
        (DATA / "Storage" / "RaytracedAudio.cfg").unlink(missing_ok=True)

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
    for l in [l for l in lines if "groups (taken)" in l][-1:]:
        print("  log:", l.split("RaytracedAudio:", 1)[1].strip()[:600])

    failures = []
    labels = {label for label, _ in windows}
    if len(labels) < len(SETTINGS):
        failures.append(f"only {len(labels)} of {len(SETTINGS)} settings ran")
        print("FAIL: " + "; ".join(failures))
        return 1
    if SCENE == "held":
        samples = track.read()
        power = {k: mean_power(track, samples, *w) for k, w in windows.items()}
        table(capture_levels(power), failures)
    else:
        table(step_levels(windows, lines), failures)
    if "Interface" in BASES:
        clicks = [l for l in lines if "interface sound" in l]
        want = f"at {BASES['Interface'] / 100:.2f}"
        print(f"interface sounds: {len(clicks)}, last: {clicks[-1:]}")
        if not any(want in l for l in clicks):
            failures.append(f"no interface sound played {want}")

    print("FAIL: " + "; ".join(failures) if failures else "PASS")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
