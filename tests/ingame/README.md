# In-game smoke test (Linux)

`rig.py` starts an isolated headless client, loads `RemoteAPITestEarthPlanet`,
stays next to the station (its blocks hum) and lets the plugin render for 20 s. The native output
goes to no device (`RAYTRACED_AUDIO_NULL_OUTPUT=1`), so nothing plays on the
speakers, and the whole mix is captured to a WAV (`RAYTRACED_AUDIO_CAPTURE`). The
rig passes when the engine started, took over at least one voice, the
simulation ticked and the capture is neither silent nor mono.

It follows `testing/parallel-test-work/README.md` of the workspace: a slot of its
own (`slot.sh claim raytraced-audio`), the RAM guard (`run-test.sh se1 6`), and
its own Pulsar and appdata folders.

## One-time setup

1. `cargo build --release` in `native/raytraced-audio`.
2. Make a Pulsar instance: `testing/pulsar-dev-instances/new-pulsar-instance.sh ~/.se-test/raytraced-audio-c0`.
3. In its `Legacy/Sources/sources.xml` register this repository as a
   `<LocalPlugin>` (`<File>RaytracedAudio.xml</File>`). Its
   `Legacy/Profiles/Current.xml` enables three DevFolder plugins and nothing else:
   `linux-compat`, `remote` and `83CF9B36-38B2-467F-92AB-527F74AB61D3`.
4. Make the appdata folder `~/.se-test/raytraced-audio-c0-data` with a test
   client's `SpaceEngineers.cfg`, a `Remote.cfg` whose `ListenPort` is the slot's
   Remote port, and the world copied into `Saves/<slot client id>/`.

## Environment variables the plugin reads

| Variable | Effect |
|---|---|
| `RAYTRACED_AUDIO_NATIVE` | file or folder of `libraytraced_audio.so`, searched first |
| `RAYTRACED_AUDIO_NULL_OUTPUT=1` | render in real time into no device |
| `RAYTRACED_AUDIO_CAPTURE` | write the whole output to this WAV at world unload |
| `RAYTRACED_AUDIO_LOG_STATS=1` | log the statistics line every 300 frames |
