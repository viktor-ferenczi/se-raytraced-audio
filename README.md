# Raytraced Audio

[![Raytraced Audio in Space Engineers (video)](https://img.youtube.com/vi/pjFWMrI_g3E/maxresdefault.jpg)](https://www.youtube.com/watch?v=pjFWMrI_g3E)

A Space Engineers client plugin that renders the game's 3D sounds with
[omg-audio](https://github.com/JustGoscha/omg-audio), a real-time path-traced
sound engine. Rays leave the listener, find how each sound gets to your ears
(straight, bounced off the hull, around a corner, through a wall or a closed
door) and the result is rendered binaurally. Use headphones.

Runs on Linux (Pulsar Interim, .NET 10) and on Windows (Pulsar Legacy, .NET
Framework 4.8, or Pulsar Interim). Under Proton, Pulsar Legacy loads the Windows
library.

## How it works

- The game still decides which sounds play. Its 3D voices keep running in
  XAudio2, muted, so looping, stopping and callbacks behave as before. The plugin
  reads each voice's PCM samples and plays them on a source of the native engine
  at the emitter's position.
- The acoustic geometry is rebuilt from the grids within the geometry radius
  (armor, airtight blocks, windows as glass), plus a heightfield of
  the terrain under the listener in natural gravity. Blocks that fill their cube
  are merged into boxes. Slopes, corners and half blocks keep their shape (the
  game's cube tables, which its grid physics uses too), and windows and panels
  the shape of their collision model, so standing in the free part of such a
  block's cube is not standing inside a wall. It is
  anchored to the grid you are on, so a flying ship's interior stays still in it.
- Doors are not part of that geometry: each leaf of a door near you is a box
  in the doorway that moves without a rebuild (an omg-audio object with its
  part of the doorway as its aperture). The leaves cover as much of the
  doorway as the door is closed, a sliding door's two leaves parting in the
  middle and a hangar door rising from the bottom, so a door muffles by how
  far it is open, every tick as it moves. A door on a grid turned off the
  axes of the grid you are on (the engine's boxes are axis-aligned) stays in
  the geometry as before: a box while closed, nothing otherwise. Up to 64
  leaves of the nearest doors are tracked.
- The native library (`native/raytraced-audio`, Rust) wraps omg-audio behind a C
  ABI, runs its simulation thread and plays the binaural mix on an output stream
  of its own (cpal: ALSA on Linux, WASAPI on Windows). The game volume, mute and
  pause apply to it.
- On Linux linux-compat hands every sound to XAudio2 as PCM. On Windows the
  game keeps its `.xwm` sounds compressed, MS ADPCM (the tool, reactor and rotor
  loops among them) or xWMA (impacts, missiles, small doors). The native library
  decodes them: ADPCM itself, xWMA with the WMA decoder of Media Foundation.
  Valve's Proton has no WMA decoder and gives xWMA sounds as silence, to the
  game and the plugin alike; a wave that decodes to nothing stays with the game.
- The engine uses omg-audio's parametric late reverb (its v6 to v6.3 flags)
  instead of the default averaged one, so the sound settles in a few hundredths
  of a second after you step into another room, not in half a second.

## Sound modes

The world's sound mode is honored because the game keeps making those choices:

- **Arcade:** every 3D sound is traced.
- **Realistic:** the game picks the realistic cue variants and drops sounds that
  can't reach you in vacuum. Sounds it deliberately plays unspatialized, the ones
  carried through the structure you touch in vacuum, stay with the game. Only
  sound carried by air is traced.

2D sounds, HUD, music and voice chat are never touched. That includes the
tool in your hands in first person: the game plays a hand drill's or a grinder's
start and loop 2D. Its shut-down sample is kept 2D too, although the game
itself would switch it to 3D at the tool.

## Volume of each kind of sound

The settings screen has a volume slider, from 0 to 100 %, for each kind of
sound the plugin renders, and one for the interface sounds. They start at 100 % and multiply the game's master
and game volume, so they set how loud one kind is next to the others. A moved
slider is heard at once. The plugin tells the kinds apart by what plays the
sound:

| Slider | What it covers |
|---|---|
| Thrusters | thruster blocks and a ship's own sounds: engine, wind, jump drive |
| Weapons | guns, turrets, missile launchers, hand weapons, missiles and shots in flight |
| Tools | drills, grinders and welders, in hand or on a ship |
| Blocks | every other block: machinery, air vents, doors, rotors, pistons, timers |
| Sound blocks | sound blocks and jukeboxes |
| Characters | footsteps, jetpacks, suits and voices of other characters, and your own jetpack and suit in third person |
| Your footsteps | your own footsteps and magnetic boots |
| Impacts | collisions, explosions, meteors and anything not listed above |
| Interface | clicks, screens and dialogs (terminal, inventory, ATM), HUD beeps and voice warnings |

Apart from Interface, the sliders change only what the plugin renders. The
interface sounds stay with the game, which plays them 2D, and the Interface
slider scales them there. Other sounds the game keeps (music, voice chat, the
tool in your hands in first person, vacuum sounds in realistic mode) follow
the game's own volume sliders alone.

With Ear adaptation on, a lowered slider in a very loud place is heard as a
smaller drop than it says after a second or so, the way a loud room sounds
less loud once you are in it. Against the other sounds playing at the time,
the kind keeps its new level.

## Loudness

A sound's loudness is the Loudness setting (0.25 by default) times the
distance the game hears it to, so louder sounds carry farther. Closer than
that distance a sound plays no louder than its recording. Without that cap
your own footsteps, which the game hears to 35 m, played about 20 dB louder
than with the plugin off.

## Ear adaptation

The plugin can play the scene the way the ear adapts to it: a loud place
is lowered after a second or so, and comes back over about 8 seconds after
you leave it. A single shot doesn't move it; the engine's limiter takes the
peaks. Ordinary scenes, from about 50 to 80 dB SPL in the engine's
calibration, play at their own level.

| Setting | Default | What it does |
|---|---|---|
| Ear adaptation | on | off: every scene plays at its own level |
| Largest cut | 12 dB | how far a very loud place is lowered; above 80 dB SPL it hears a level change at half its size |
| Largest boost | 0 dB | how far a very quiet place (below 50 dB SPL) is raised |

With a boost above 0 the first sounds after a silence play louder, until
the ear catches up within a few seconds. Up to version 0.2.0 the engine's own
ear did that with up to 24 dB, played ordinary scenes 5 dB up, and took ten
seconds or more to catch up after a long silence, so the plugin was much too
loud at times. The defaults never raise the volume.

## Tracing on the GPU

"Trace on the GPU" in the plugin's settings (on by default) walks the early
rays on the graphics card, eight times as many as the CPU would, and the CPU
does the rest. It takes effect on the next world load. The quality defaults to
High and the tick rate to 30 Hz. The library finds the GPU
through wgpu: Vulkan on Linux, Direct3D 12 or Vulkan on Windows. Both come
with the graphics driver or with Windows 10 and 11, so nothing extra has to be
installed. Shaders are compiled with the FXC compiler Windows ships
(`d3dcompiler_47.dll`) when the DXC one isn't there. Without a hardware GPU
(only a software renderer, or more than 64 sources or door leaves at once)
the trace stays on the CPU. The GPU's part is set up in the background after
each world load or geometry rebuild (on a cold shader cache that can take
seconds), and the CPU traces until it is ready.

On the test laptop (Ryzen AI 9 HX 370 with Radeon 890M, Linux) in the Alpha
Station lounge of Octahedron Design, at Medium quality and 20 Hz, the
simulation tick went from 32 ms to 5 ms, the game used about one CPU core
less, and the GPU was about 15 % busier. The reflections the GPU finds are
heard one tick later than the CPU's (33 ms at 30 Hz).

On the CPU and on the GPU alike the full trace runs on a thread of its own, so
it never holds up the direct sound: between two traces the engine re-solves
the direct paths, the bends around edges and the strongest echoes for where
you are, at an even pace (on the test laptop every 16-18 ms while walking).
A sound that teleports waits for the next full trace to move.

## Known limitations

- Pitch changes after a sound started (ship sounds based on speed) are not
  followed yet; a voice keeps the pitch it started with.
- The helmet and cockpit low-pass effects of realistic mode are not applied to
  the traced sound. On Linux the game doesn't apply them either.
- Asteroids and voxel caves are not part of the geometry yet, only the terrain
  under the listener on planets.
- The game's Doppler toggle is not followed: the engine's Doppler comes from
  motion, scaled by the Doppler effect slider (35 % by default; 100 % is the
  real shift).
- A moving subgrid, a door on a grid off your grid's axes opening or closing,
  or walking half the geometry radius rebuilds the geometry. The first trace after a rebuild takes
  about half a second, and sounds that start meanwhile are heard late.

## Building

Prerequisites: the [Rust toolchain](https://rustup.rs), the .NET 10 SDK, Python
3.12, on Linux the ALSA headers (`libasound2-dev`) and on Windows the MSVC build
tools (Visual Studio's "Desktop development with C++"). On Windows `dotnet build`
builds the plugin for .NET Framework 4.8 (Pulsar Legacy) and .NET 10 (Pulsar
Interim), and cargo builds `raytraced_audio.dll`.

```bash
git clone --recursive https://github.com/viktor-ferenczi/se-raytraced-audio.git
cd se-raytraced-audio
python3 setup.py      # finds the game, writes Directory.Build.props.user
dotnet build -c Release
```

`dotnet build` applies the patches in `native/patches/omg-audio` to the
submodule's working tree, runs `cargo build --release` in `native/raytraced-audio` and
copies `libraytraced_audio.so` (`raytraced_audio.dll` on Windows) next to the plugin (pass `-p:BuildNative=false`
to skip cargo). With `Pulsar` set in `Directory.Build.props.user` the build is
deployed to Pulsar's `Local` folder.

To load the checkout as a Pulsar DevFolder, register the repository folder as a
local plugin source, enable the plugin in the profile and build the native
library once with `dotnet build`. A bare `cargo build --release` in
`native/raytraced-audio` needs the patches applied first:
`for p in ../patches/omg-audio/*.patch; do git apply "$p"; done` in
`native/omg-audio`. Pulsar compiles the C# sources itself, and the manifest's
`AssetFolder` asset points the plugin at `native/raytraced-audio/target/release`.
Rebuild the native library after changing it, then restart the game.
`RAYTRACED_AUDIO_NATIVE` (a file or a folder) overrides where the library is
loaded from.

## Releasing the native library

Players get the native library from a GitHub release, not from a build on their
machine. Pushing a tag named `native-<version>` runs
[native-release.yml](.github/workflows/native-release.yml): it builds and tests
`native/raytraced-audio` on Ubuntu 22.04 (glibc 2.35, so it runs on every
distribution .NET 10 supports) and on Windows (MSVC, with the C runtime linked
in), and attaches `libraytraced_audio.so`, `raytraced_audio.dll` and their
SHA-256 to a release. A pull request that changes `native/` runs the same
builds and tests without a release. A tag with a suffix, like `native-0.1.0-test.1`, makes a
pre-release.

```bash
git tag native-0.1.0
git push origin native-0.1.0
```

The release notes list the `<Asset>` lines for the hub manifest, one per
platform. The DLL's line lists `Windows;Proton`: under Proton, Pulsar reports
the platform as Proton.
[hub/RaytracedAudio.xml](hub/RaytracedAudio.xml) is the manifest to register on
Pulsar Hub: the repository's `RaytracedAudio.xml` is for DevFolder use, while
the hub copy has the release asset in place of the local `AssetFolder`. Pulsar
downloads the file, refuses it if its SHA-256 differs from `Sha256`, puts it into
the plugin's `Bin` folder and passes its path to the plugin under the name
`Native`. Rebuild and re-pin the asset only when the native code changes; a C#
change needs only a new `<Commit>`.

The download works without a GitHub token only while the repository is public.

Native tests: `cargo test --release` in `native/raytraced-audio`. In-game smoke
test: [tests/ingame/README.md](tests/ingame/README.md).

The Windows build can be tested from Linux under wine, with
[MinGW-w64](https://www.mingw-w64.org) for the `x86_64-pc-windows-gnu` target:

```bash
cd native/raytraced-audio
CARGO_TARGET_X86_64_PC_WINDOWS_GNU_RUNNER=wine cargo test --release --target x86_64-pc-windows-gnu
cd ../..
tests/geometry/wine.sh    # the offline geometry tests as a Windows program
```

The ignored `game_waves_match_ffmpeg` test decodes every `.xwm` sound of the game
and compares it with FFmpeg's decode (`tests/decode-reference.sh` writes those):

```bash
native/raytraced-audio/tests/decode-reference.sh <game>/Content/Audio /tmp/ffref
RA_GAME_AUDIO='Z:<game>\Content\Audio' RA_FFMPEG_DECODED='Z:\tmp\ffref' \
  CARGO_TARGET_X86_64_PC_WINDOWS_GNU_RUNNER=wine \
  cargo test --release --target x86_64-pc-windows-gnu game_waves -- --ignored --nocapture
```

## License

Apache-2.0, like omg-audio, which is included as a git submodule under
`native/omg-audio`, pinned to an upstream commit. Changes upstream doesn't have
yet are kept as patches in `native/patches/omg-audio`; the build applies them, so
`git status` shows the submodule as modified. Drop a patch once the submodule is
moved to an upstream commit that has it. Its HRIR data comes from the SADIE II database (University
of York, Apache-2.0); see `native/omg-audio/crates/omg-audio/hrir/NOTICE.md`.
