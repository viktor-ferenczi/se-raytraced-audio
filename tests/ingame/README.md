# In-game tests

`rig.py` starts an isolated headless client, loads `RemoteAPITestEarthPlanet`,
stays next to the station (its blocks hum) and lets the plugin render for 20 s. The native output
goes to no device (`RAYTRACED_AUDIO_NULL_OUTPUT=1`), so nothing plays on the
speakers, and the whole mix is captured to a WAV (`RAYTRACED_AUDIO_CAPTURE`). The
rig passes when the engine started, took over at least one voice, the
simulation ticked and the capture is neither silent nor mono.

It follows `testing/parallel-test-work/README.md` of the workspace: a slot of its
own (`slot.sh claim raytraced-audio`), the RAM guard (`run-test.sh se1 6`), and
its own Pulsar and appdata folders.

## Sound mode matrix

Run from the workspace root, one case at a time:

| Case | Environment | Expected |
|------|-------------|----------|
| Earth, arcade | (defaults) | voices taken over, stereo capture |
| Earth, realistic | `RIG_REALISTIC=1` | voices taken over (atmosphere) |
| Space, arcade | `RIG_WORLD=RemoteAPITestSpace RIG_TELEPORT=76,53,108` | voices taken over |
| Space, realistic | the Space line plus `RIG_REALISTIC=1 RIG_EXPECT_NO_VOICES=1` | no voice taken over, the game keeps vacuum sound |

The Space world spawns the character about 130 m from the nearest grid, so the
teleport puts it 15 m from the "Visitor" ship.

## Dropout scenario in Octahedron Design

`lounge.py` stands next to the jukebox in Alpha Station's lounge of a copy of
the offline Octahedron Design world, starts a track and checks the three
dropouts of [SE-2824](https://tasks.cometworks.se/tasks/SE-2824):

- a hop out of the station's box and back (two acoustic frame changes) must not
  end the track;
- every footstep of three laps around the jukebox must be heard, at most 10% of
  them late (over 100 ms), with at most two geometry rebuilds;
- four turns in place must not dip the capture more than 10 dB.

It reuses the instance of `rig.py`, takes the world from
`~/.config/SpaceEngineers/Saves/*/Octahedron Design` (or `RIG_OCT_WORLD`) and
links its mods from the Steam Workshop folder (or `RIG_WORKSHOP`). It prints the
numbers and PASS or FAIL.

`RIG_SLOT_TASK` names another slot task, whose instance is
`~/.se-test/<task>-c0`; `RIG_CLIENT` and `RIG_DATA` point at any other Pulsar
and appdata folders. Both scripts take them.

## Hand tool stop scenario

`tools.py` covers [SE-2838](https://tasks.cometworks.se/tasks/SE-2838). In open
space in `RemoteAPITestSpace` it equips the hand drill and the grinder, first in
first person, then in third person. It aims each at the sky, holds it for 4 s,
releases it and listens for 3 s more. The game's own mix is recorded with the
Remote plugin's `--audio-file` and the plugin's output with its capture. For
each tool it prints the level of the loop, the level of the loudest 50 ms of
the stop (the shut-down sample) and the left/right balance of both, then PASS
or FAIL:

- no stop may be more than 6 dB louder than its loop (the game alone gives
  up to +3 dB, the plugin before the fix +16 to +22 dB);
- in first person no voice of the tool may be taken over: the game plays its
  start and loop 2D, so the stop has to be 2D as well.

`RIG_PLUGIN_OFF=1` records the game alone (the plugin's `Enabled` is set to
false) as the baseline. The script turns the game's music off in the
instance's `SpaceEngineers.cfg`, because it would be measured with the tools.

## Volume sliders

`volumes.py` covers [SE-2841](https://tasks.cometworks.se/tasks/SE-2841). In
open space in `RemoteAPITestSpace`, in third person, the character's jetpack
(Characters) runs the whole time. The script holds a grinder (Tools) and then
a rapid-fire rifle (Weapons) up into the sky and switches each on for 6 s.
The jetpack's level is a 4 s segment of it alone, the grinder's and the
rifle's are their segment minus that.

It moves the sliders while the world runs, through the plugin's settings
screen (Escape, Plugins, Raytraced Audio, Settings), and measures 2 s after
each change. Halving a slider has to drop its source by 6 dB, within 1.5 dB,
and leave the others where they were. The grinder and the rifle are also set
to 0 %, where they have to fall more than 25 dB, which is as far as the
jetpack's own wobble lets it be measured. Sliders the script doesn't name are
set to 0 %.

With `RIG_SCENE=footsteps` the script walks 4 m back and forth on Earth in
first person instead, and halves Your footsteps from 50 % and sets it to 0 %.
Setting Characters to 0 % has to leave your own steps where they were. A
setting's level is the median peak of its steps (about 120) from the plugin's
voice meter, which reads ahead of the ear adaptation: with footsteps alone the
ear moves the capture's level by several dB from one setting to the next.
The walk's speed and footing still move the median by up to 2 dB, so the
tolerance here is 2.5 dB. Interface is
at 25 % throughout, and the clicks of the settings screen have to be logged
with that multiplier: the game plays them itself, so the capture doesn't
hear them.

Each rifle shot is a new voice of a few hundred milliseconds. It shows that a
voice starts at its slider's level: before the fix the plugin started every
clip at full level and lowered it through the source's fader, which glides
over about 20 ms, so a shot's crack played at full level whatever the slider
said.

The ear adaptation lowers loud scenes: above its comfortable band (about
80 dB SPL) it plays a level change at half its size, and its limiter caps
the peaks. The held sources at 100 % are far louder than that, so the script
sets the plugin's Loudness to its lowest, 0.05, and starts the grinder and the
jetpack at 50 % and the rifle at 2 %. The rifle is still above the band at
1 %, the lowest step, so its halving may measure anywhere from 3 to 6 dB.

## Ear adaptation

`ear.py` covers [SE-2862](https://tasks.cometworks.se/tasks/SE-2862). On Earth
the character gets out of the cockpit, stands still for 30 s, walks 4 m back
and forth in first person for 20 s, then stands for another 30 s in third
person and runs a grinder held up to the sky for 4 s. The game's own mix
(Remote's `--audio-file`) and the plugin's capture are summed, so the numbers
are the whole mix the player hears, in dBFS: the footsteps (the median of
the loudest 50 ms of each half second) in the first 3 s and the last 10 s of
the walk, the level before the walk, and the grinder in its first 0.5 s and
from 2.5 to 3.5 s. It writes them, with the events' frames in each WAV, to
`ear-<case>.json` in the appdata folder.

`RIG_CASE` names the run, `RIG_PLUGIN_OFF=1` records the game alone and
`RIG_EAR=on,cut,boost` (like `0,12,0`) writes the ear settings into the
plugin's config. The small ship by the station sometimes runs its reactors:
their hum, about -30 dBFS in the plugin's capture, then sits under the
footsteps. Compare runs with the same level before the walk.

The native library's `ear_levels` test measures the same two things without
the game, in a box room, against the ear off:

```bash
cargo test --release ear_levels -- --ignored --nocapture
```

## Block shapes

`shapes.py` covers [SE-2867](https://tasks.cometworks.se/tasks/SE-2867): the
sound cut out with the ear in the cube of a half block, slope, window or
armor panel, because the plugin filled the whole cube with a box. In
`RemoteAPITestSpace` it pastes a static grid of five columns 20 m apart, each
with a sound block 10 m up and a pillar behind it. Four columns have a block
under test at their foot (a half armor block, an armor slope, a flat window, a
sloped armor panel), turned so its free part holds a standing character; the
fifth has none. The character is put with its ear in that free part, the
column's alert plays, and the capture's level over 4 s is compared with the
reference column. The plugin's count of frames with the listener inside the
geometry has to stay 0, and each block within 3 dB of the reference.
`RIG_EXPECT=cut` checks a build from before the fix the other way round: more
than 10 dB under the reference, and the listener inside the geometry.
`RIG_WORLD_DIR` takes the world from another folder, `RIG_BIN64` passes the
game's Bin64 to a Pulsar that has no game path yet, and `RIG_SE_REMOTE` (which
`rig.py` and so every script here reads) points at a newer se-remote client
than the host's skill copy.

The offline part needs no game client, only the game's assemblies and the
native library's release build:

```bash
dotnet run -c Release --project tests/geometry
```

It checks every cube topology's pieces (closed, facing out, the right volume),
that the free part of half blocks, slopes, half slopes and corners is outside
them in all 24 orientations, and renders a source to an ear there with the
native engine: within a few dB of no block at all, while the whole-cube box
of before takes 20 dB off.

## Doors

`doors.py` covers [SE-2875](https://tasks.cometworks.se/tasks/SE-2875): a door
muffled only when shut, and every door move rebuilt the geometry. In
`RemoteAPITestSpace` it pastes a row of armor rooms on a common floor, each
with a looping alert at its back and a door in its front wall: a sliding door
and a hangar door each held at open 1, 0.75, 0.5, 0.25, 0.1 and 0 (the opening
set in the blueprint, the door switched off so it stays put), and a powered one
of each. With the ear 10 m in front of each held door, it takes the capture's
level over 4 s. The level must not rise as the door closes (0.5 dB of noise
allowed), the shut door must be at least 10 dB under the open one, and a partly
open door must sound between the two. The gaps open where the direct path runs
(the sliding door parts in the middle, the hangar door rises from the floor),
so the first steps of closing change little. In front of the powered doors it
opens and closes each twice and checks that no geometry rebuild happened.
`RIG_EXPECT=before` checks a build from before the change the other way round:
partly open doors as loud as an open one, and rebuilds while the doors move.
`RIG_WORLD_DIR` and `RIG_BIN64` work as for `shapes.py`.

The offline part (`dotnet run -c Release --project tests/geometry`) checks the
door's boxes in all 24 orientations and renders a source through a door object
between two rooms at each open ratio. `cargo test --release
door_closes_in_steps` in `native/raytraced-audio` checks the same with the
engine alone.

## Moving and standing still, CPU or GPU trace

`motion.py` loads Octahedron Design offline, stands still in the Alpha Station
lounge for 15 seconds, walks laps around it, stands still and walks again. The
native library records every call and tick (`RAYTRACED_AUDIO_RECORD`) while a
sampler reads the GPU's busy percentage and the game's VRAM, then
`examples/replay.rs --analyze` splits the recording into moving and still
phases and prints, for each: ticks a second, the tick's time, the gaps between
ticks, the GPU walk's time, the exact frames, the game process's CPU use, the
output callback's load and how much the captured level jumps between 10 ms
windows.

```bash
RIG_LABEL=cpu RIG_GPU=0 uv run tests/ingame/motion.py
RIG_LABEL=gpu RIG_GPU=1 uv run tests/ingame/motion.py
```

`RIG_LAPS` sets the laps per walk (3). `RIG_BIN64` passes `-bin64` to Pulsar
when the game is not where Pulsar looks for it. Results go to
`motion-<label>.json` and `.rec` in the instance's data folder.

The recording plays back without the game: `cargo run --release --example
replay -- motion-cpu.rec` replays it in real time through the C ABI with noise
in place of each clip, by default only the looped voices
(`REPLAY_LOOPS_ONLY=0` plays every voice). `COMPUTE=gpu` walks on the GPU,
`QUALITY` and `TICK_HZ` override the recorded ones. Played noise has no music
in it, so the level-jump numbers of a replay show the engine's own steps.

## Under Proton

The Windows build runs in Pulsar Legacy under Proton. `acoustics.py` is the
check for it ([SE-2889](https://tasks.cometworks.se/tasks/SE-2889)). In
`RemoteAPITestSpace` it pastes a row of stations and measures the plugin's
capture:

- occlusion: 10 m in front of a shut door against an open one (at least 10 dB
  under);
- echoes: 7 m from the alert inside a metal room against the same spot on a
  bare slab (at least 3 dB louder, and the spread of the level over time, 95th
  minus 20th percentile of 10 ms windows, at least 3 dB narrower: the
  reflections fill in the fading tail of the alert);
- decoding: an xWMA alert and a ship grinder, whose idle loop is MS-ADPCM;
- frame time: the game's update time (Remote's `perf_data`, `Game.UpdateInternal`)
  and the time between updates (`perf_health`) over 30 s inside the room with
  the alert playing. The game updates 60 times a second, so the time between
  updates stays at 16.7 ms as long as an update fits.

With `RIG_PLUGIN_OFF=1` it only takes the frame time, as the baseline that the
next plugin-on run compares against (`acoustics-off.json`). With
`RIG_GAME_MONITOR=<PulseAudio monitor source>` the plugin-off run also records
the game's own output for a PCM alert, the xWMA alert and the grinder.

Valve's Proton has no WMA decoder. Steam points its media converter at a
transcoded database, which has nothing for Space Engineers, so every xWMA wave
comes out as silence or nothing. That goes for the game's own XAudio2 too.
`launch()` sets the same media paths as Steam, so the rig gets what a player
gets: the plugin logs `wave format 161 not decoded` for the empty ones (the
game keeps those voices) and plays the silent ones. Under Proton the xWMA
alert is reported but doesn't count. ADPCM is decoded by the plugin itself and
does count. On Windows, Media Foundation decodes xWMA.

Setup, on a host where a game client may run (never sirius):

1. Proton (Experimental or 11) in a folder, `RIG_PROTON_DIR`, and an empty
   prefix folder, `RIG_PROTON_PREFIX`. Run `proton run wineboot -u` once with
   `STEAM_COMPAT_DATA_PATH` set to the prefix.
2. Unzip the win-x64 Pulsar release into
   `<prefix>/pfx/drive_c/users/steamuser/AppData/Roaming/Pulsar`. Set it up like
   the Linux instance above, with `Z:\...` paths for the `<LocalPlugin>`
   folders. There is no git in the prefix, so Pulsar compiles every `.cs` file
   it finds: register `git archive` copies, not working trees.
3. The appdata folder `RIG_DATA` as above. Set `VerticalSync` to 0 in its
   `SpaceEngineers.cfg`.
4. DXVK needs an X display on the GPU. On a host without a monitor, run a
   headless Weston (`weston --backend=headless --renderer=gl --width=1280
   --height=720 --socket=<name>`, no `--xwayland`) and a rootful Xwayland in it
   (`WAYLAND_DISPLAY=<name> Xwayland :2 -geometry 1280x720 -noreset`), then
   `RIG_DISPLAY=:2`. Weston 13's own Xwayland window manager aborts
   (`weston_wm_handle_map_request: Assertion window->frame_id != XCB_WINDOW_NONE`)
   on the game's window.

```bash
RIG_PROTON=1 RIG_PROTON_DIR=<proton> RIG_PROTON_PREFIX=<prefix> RIG_DISPLAY=:2 \
RIG_DATA=<appdata> RIG_WORLD_DIR=<RemoteAPITestSpace> RIG_BIN64=<game>/Bin64 \
RAYTRACED_AUDIO_NATIVE=<raytraced_audio.dll> \
  <se-remote venv>/bin/python tests/ingame/acoustics.py    # also RIG_PLUGIN_OFF=1
```

Start it from the se-remote venv's Python and not through `uv run`, which left
Wine with "wine client error: write: Bad file descriptor" before. `launch()` and
`stop()` in `rig.py` take care of the rest: Windows paths in the plugin's
environment variables, the Steam variables Proton needs, no vsync
(`DXVK_CONFIG`), and `wineserver -k` at the end. `rig.py` runs under Proton the
same way.

## One-time setup

1. `dotnet build -c Release`, which patches omg-audio and builds the native library.
2. Make a Pulsar instance: `testing/pulsar-dev-instances/new-pulsar-instance.sh ~/.se-test/raytraced-audio-c0`.
3. Register this repository in `Legacy/sources.xml` (`Legacy/Sources/sources.xml`
   before Pulsar 2.5) as a
   `<LocalPlugin>` (`<File>RaytracedAudio.xml</File>`). Its
   `Legacy/Profiles/Current.xml` enables only these three plugins:
   `linux-compat`, `remote` and `83CF9B36-38B2-467F-92AB-527F74AB61D3`.
4. Make the appdata folder `~/.se-test/raytraced-audio-c0-data` with a test
   client's `SpaceEngineers.cfg`, a `Remote.cfg` whose `ListenPort` is the slot's
   Remote port, and the world copied into `Saves/<slot client id>/`.

## Hub manifest with the released library

This shows that players get a working library from the release, with no cargo
build. Make a second instance, `~/.se-test/raytraced-audio-c1` with its
`-data` folder, set up as above but without the repository as a `<LocalPlugin>`.
Instead, register a local hub folder in the same active sources file
(`<LocalHubSources><LocalHub>` with a `<Folder>` holding
`Plugins/RaytracedAudio.xml`) and enable the plugin by ID in the profile. Pulsar 2.5 uses
`<Plugin Id="83CF9B36-38B2-467F-92AB-527F74AB61D3" />` under `<Plugins>`.
Earlier versions use `<GitHubPluginConfig>` under `<GitHub>`. The manifest is `hub/RaytracedAudio.xml` with `<Commit>` set to a
pushed commit.

```bash
RIG_CLIENT=~/.se-test/raytraced-audio-c1 RIG_EXPECT_NATIVE=/Bin/libraytraced_audio.so uv run ...
RIG_CLIENT=~/.se-test/raytraced-audio-c1 RIG_EXPECT_REFUSED=1 uv run ...   # with a wrong Sha256
```

For the DevFolder instance, `RIG_EXPECT_NATIVE=native/raytraced-audio/target/release`
checks that the locally built library was loaded.

## Environment variables the plugin reads

| Variable | Effect |
|---|---|
| `RAYTRACED_AUDIO_NATIVE` | file or folder of `libraytraced_audio.so` (`raytraced_audio.dll` on Windows), searched first |
| `RAYTRACED_AUDIO_NULL_OUTPUT=1` | render in real time into no device |
| `RAYTRACED_AUDIO_CAPTURE` | append the whole output to this WAV every 500 ms |
| `RAYTRACED_AUDIO_POSE_TRACE` | write the listener position sent each frame, with the time it was sent, to this file: the input of `native/raytraced-audio/examples/doppler.rs` |
| `RAYTRACED_AUDIO_LOG_STATS=1` | log the statistics line every 300 frames, per-cue counters (started, taken over, heard, silent, inside the geometry), frame changes, rebuilds (with their boxes and convex shapes), the longest simulation tick, and the convex pieces read from each window or panel model's collision shapes |
| `RAYTRACED_AUDIO_LOG_CUE` | with `LOG_STATS`, log every voice of the cues whose name contains this (or one of its comma-separated parts): where it started, its peak and how late it was first heard. Interface sounds that match are logged with the volume multiplier they got |
| `RAYTRACED_AUDIO_GPU=1` or `0` | walk the early rays on the GPU or the CPU, whatever the "Trace on the GPU" option says |
| `RAYTRACED_AUDIO_RECORD` | write every call into the native library and every simulation tick's timings to this file, for `examples/replay.rs` |
