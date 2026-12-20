using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.World;
using VRage.Audio;
using VRage.Game.Entity;
using VRage.Utils;
using VRageMath;
using VRageRender;

namespace ClientPlugin.Audio;

/// <summary>
/// One world's worth of raytraced audio: the native engine, the 3D voices
/// it renders instead of the game, the listener and the geometry.
///
/// The game keeps choosing and starting every sound, so its sound mode is
/// honored as it is: in realistic mode it picks the realistic cue variants
/// and drops sounds that cannot be heard in vacuum. A voice the game
/// itself keeps unspatialized (realistic mode, structure-borne sound in
/// vacuum: <see cref="IMy3DSoundEmitter.Realistic"/>) stays with the game,
/// as do 2D, HUD and music voices and voice chat. Every other 3D voice
/// keeps playing in XAudio2 muted, so the game's lifetime, looping and
/// callbacks work unchanged, while its sound is traced and rendered here.
/// </summary>
internal sealed class Session : IDisposable
{
    public static Session Current { get; private set; }

    private sealed class Voice
    {
        public object Game;
        public IMy3DSoundEmitter Emitter;
        public uint Source;
        public uint Handle;
        public uint LoopClip;
        public float MaxDistance;
        public float Loudness;
        public float Gain = -1;

        /// <summary>
        /// The gain the clip started at, which the source's fader scales: a
        /// fader starts at 1 and glides, so a shot would play its first
        /// milliseconds at full level if the gain came only by the fader.
        /// </summary>
        public float StartGain = 1;
        public SoundGroup Group;
        public string CueName;
        public int Played;
    }

    private readonly IntPtr ctx;
    private readonly ClipCache clips;
    private readonly AcousticFrame frame = new();
    private readonly GeometryBuilder geometry = new();
    private readonly Doors doors = new();
    private readonly Dictionary<object, Voice> voices = new(ReferenceEqualityComparer.Instance);
    private readonly List<Voice> finished = new();
    private readonly Queue<(uint source, long due)> retiring = new();
    private readonly float[] position = new float[3];
    private readonly float[] stats = new float[4];
    private readonly float[] trace = new float[17];
    private int frameCounter;
    private float master = -1;
    private TraceQuality? quality;
    private (bool, int, int)? ear;
    private int doppler = -1;

    private static readonly AcousticMaterial[] Materials = (AcousticMaterial[])
        Enum.GetValues(typeof(AcousticMaterial));

    /// <summary>The reflection shares sent, per material; NaN: none yet.</summary>
    private readonly float[] reflection = Materials.Select(_ => float.NaN).ToArray();
    private readonly Diagnostics diag = LogStats ? new Diagnostics() : null;

    private Session(IntPtr ctx)
    {
        this.ctx = ctx;
        clips = new ClipCache(ctx);
    }

    /// <summary>Starts the engine for the loaded world; logs and returns false on failure.</summary>
    public static bool Start()
    {
        var error = Native.Load();
        if (error != null)
        {
            MyLog.Default.WriteLine($"{Plugin.Name}: native library: {error}");
            return false;
        }
        MyLog.Default.WriteLine($"{Plugin.Name}: native library loaded from {Native.LoadedPath}");

        var config = Config.Current;
        var capture = Environment.GetEnvironmentVariable("RAYTRACED_AUDIO_CAPTURE");
        // RAYTRACED_AUDIO_GPU=1 or 0 overrides the setting (tests)
        var gpu = Environment.GetEnvironmentVariable("RAYTRACED_AUDIO_GPU") is { Length: > 0 } g
            ? g == "1"
            : config.GpuTrace;
        var flags =
            (Environment.GetEnvironmentVariable("RAYTRACED_AUDIO_NULL_OUTPUT") == "1" ? 1u : 0u)
            | (LogStats ? 2u : 0u)
            | (gpu ? 4u : 0u);
        var ctx = Native.ra_create(
            (uint)config.Quality,
            config.TickRate,
            flags,
            string.IsNullOrEmpty(capture) ? null : Encoding.UTF8.GetBytes(capture + "\0")
        );
        if (ctx == IntPtr.Zero)
        {
            MyLog.Default.WriteLine($"{Plugin.Name}: engine failed to start: {Native.LastError()}");
            return false;
        }

        Current = new Session(ctx);
        MyLog.Default.WriteLine(
            $"{Plugin.Name}: engine started, {Native.ra_sample_rate(ctx)} Hz output, early rays asked of the {(gpu ? "GPU" : "CPU")}"
        );
        return true;
    }

    public void Dispose()
    {
        if (Current == this)
            Current = null;
        lock (voices)
        {
            foreach (var v in voices.Values)
                GameAudio.SetNativeVolume(v.Game, GameAudio.Volume(v.Game));
            voices.Clear();
        }
        Native.ra_destroy(ctx);
        MyLog.Default.WriteLine($"{Plugin.Name}: engine stopped");
    }

    // ---- voices (any thread) ---------------------------------------------

    /// <summary>MySourceVoice.Start is about to run: take the voice over if it is ours to render.</summary>
    public void OnStart(object gameVoice, bool skipIntro, bool skipToEnd)
    {
        Voice old;
        lock (voices)
        {
            if (voices.TryGetValue(gameVoice, out old))
                voices.Remove(gameVoice);
        }
        if (old != null)
        {
            // A pooled voice reused before we saw it finish: give the game back its volume
            Release(old, false);
            GameAudio.SetNativeVolume(gameVoice, GameAudio.Volume(gameVoice));
        }

        var emitter = GameAudio.Emitter(gameVoice);
        var cueName = diag != null ? GameAudio.Cue(gameVoice).ToString() : null;
        diag?.Started(cueName);
        if (
            emitter == null
            || emitter.Realistic
            || GameAudio.IsBuffered(gameVoice)
            || !GameAudio.Is3D(emitter)
        )
            return;
        var cue = MyAudio.Static.GetCue(GameAudio.Cue(gameVoice));
        if (cue == null || cue.IsHudCue)
            return;

        var waves = GameAudio.Waves(gameVoice);
        uint start,
            loop = 0;
        if (skipToEnd)
        {
            start = clips.Get(waves[2]);
        }
        else
        {
            start = skipIntro ? 0 : clips.Get(waves[0]);
            if (GameAudio.IsLoopable(gameVoice))
                loop = clips.Get(waves[1]);
        }
        if (start == 0 && loop == 0)
            return;

        var maxDistance = emitter.CustomMaxDistance ?? cue.MaxDistance;
        var voice = new Voice
        {
            Game = gameVoice,
            Emitter = emitter,
            LoopClip = loop,
            MaxDistance = Math.Max(1f, maxDistance),
            Group = SoundGroups.Of(emitter, cue),
            CueName = cueName,
            Played = frameCounter,
        };
        SetPosition(voice);
        voice.Loudness = Loudness(voice);
        voice.Source = Native.ra_source_add(ctx, position, voice.Loudness);
        voice.StartGain = voice.Gain = Math.Max(TargetGain(voice), MinStartGain);
        voice.Handle = Native.ra_play(
            ctx,
            voice.Source,
            start,
            loop,
            voice.StartGain,
            GameAudio.FrequencyRatio(gameVoice)
        );
        if (voice.Handle == 0)
        {
            Native.ra_source_remove(ctx, voice.Source);
            return;
        }
        UpdateGain(voice);
        GameAudio.SetNativeVolume(gameVoice, 0f);
        if (diag != null)
        {
            var at = (MySector.MainCamera?.Position ?? Vector3D.Zero) + emitter.SourcePosition;
            var inside = geometry.Inside(at);
            diag.Taken(cueName, inside, voice.Group);
            var character = MySession.Static?.LocalCharacter;
            if (Diagnostics.Logs(cueName) && character != null)
            {
                var feet = character.PositionComp.GetPosition();
                var up = character.PositionComp.WorldMatrixRef.Up;
                Diagnostics.Log(
                    $"take {cueName} ({voice.Group}) at frame {frameCounter}: inside {inside}, {Vector3D.Dot(at - feet, up):0.00} m above the feet, {(at - feet).Length():0.00} m away"
                );
            }
        }
        lock (voices)
            voices[gameVoice] = voice;
    }

    /// <summary>MySourceVoice.SetVolume: returns true if the voice is ours (the native voice stays muted).</summary>
    public bool OnSetVolume(object gameVoice, float volume)
    {
        Voice voice;
        lock (voices)
        {
            if (!voices.TryGetValue(gameVoice, out voice))
                return false;
        }
        GameAudio.SetVolumeBase(gameVoice, volume);
        GameAudio.SetNativeVolume(gameVoice, 0f);
        UpdateGain(voice);
        return true;
    }

    /// <summary>The game finished (played to its end) or faded out a voice.</summary>
    public void OnStop(object gameVoice, bool finished)
    {
        Voice voice;
        lock (voices)
        {
            if (!voices.TryGetValue(gameVoice, out voice))
                return;
            voices.Remove(gameVoice);
        }
        Release(voice, finished);
    }

    public bool Owns(object gameVoice)
    {
        lock (voices)
            return voices.ContainsKey(gameVoice);
    }

    /// <summary>Distance the game expects back from Apply3D.</summary>
    public static float Distance(object gameVoice) =>
        (float)(GameAudio.Emitter(gameVoice)?.SourcePosition.Length() ?? 0);

    /// <summary>
    /// Hands a voice back. A one-shot the game played to its end is not
    /// stopped: ours started later (it waits for the source's first paths),
    /// so stopping it with the game's would cut its end, or all of it.
    /// The source stays a while either way, so what it emitted still
    /// arrives and rings out.
    /// </summary>
    private void Release(Voice voice, bool finished)
    {
        diag?.Released(voice.Handle, voice.CueName, frameCounter, voice.Played);
        if (!finished || voice.LoopClip != 0)
            Native.ra_stop(ctx, voice.Handle);
        lock (retiring)
            retiring.Enqueue((voice.Source, NowMs + RetireMs));
    }

    /// <summary>How long a released voice's source stays: its start may wait for its first paths, then its sound rings out.</summary>
    private const long RetireMs = 2000;

    // Environment.TickCount64 is missing on .NET Framework
    private static long NowMs => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

    private void RemoveRetired()
    {
        var now = NowMs;
        lock (retiring)
        {
            while (retiring.Count > 0 && retiring.Peek().due <= now)
                Native.ra_source_remove(ctx, retiring.Dequeue().source);
        }
    }

    /// <summary>
    /// The source's acoustic amplitude, 1 being the clip's level at 1 m:
    /// the Loudness fraction of the game's max distance, so louder sounds
    /// carry farther. Closer than that distance it is capped at the
    /// listener's distance, so a sound never plays louder than its clip.
    /// Without the cap your own footsteps (max distance 35 m: amplitude 8.75,
    /// about 1.7 m from the ears) played about 20 dB louder than the game
    /// plays them (SE-2862).
    /// </summary>
    private float Loudness(Voice voice) =>
        Math.Max(
            1f,
            Math.Min(
                voice.MaxDistance * Config.Current.Loudness,
                (float)voice.Emitter.SourcePosition.Length()
            )
        );

    private void SetPosition(Voice voice)
    {
        var camera = MySector.MainCamera;
        var listener = camera?.Position ?? Vector3D.Zero;
        var at = frame.Point(listener + voice.Emitter.SourcePosition);
        if (voice.Emitter is MyEntity3DSoundEmitter { Entity: MyDoorBase door })
            at = doors.SoundAt(door, at, frame.Point(listener), frame);
        AcousticFrame.ToEngine(at, position);
    }

    /// <summary>
    /// Sets the source's fader to the voice's gain over the gain it started
    /// at. Runs every frame, so a moved slider is heard at once.
    /// </summary>
    private void UpdateGain(Voice voice)
    {
        var gain = TargetGain(voice);
        // Relative, so a quiet voice still follows a slider (0.1 dB)
        if (gain == voice.Gain || Math.Abs(gain - voice.Gain) < 0.01f * Math.Max(gain, voice.Gain))
            return;
        voice.Gain = gain;
        Native.ra_source_gain(ctx, voice.Source, gain / voice.StartGain);
    }

    // The fader goes up to 256: a voice started silent can still be turned up all the way
    private const float MinStartGain = 1f / 256;

    /// <summary>
    /// The game's volume times the player's volume of the sound's group,
    /// faded out over the last fifth of its max distance (where the game
    /// would stop it).
    /// </summary>
    private float TargetGain(Voice voice)
    {
        var distance = (float)voice.Emitter.SourcePosition.Length();
        var fade = MathHelper.Clamp(
            (voice.MaxDistance - distance) / (0.2f * voice.MaxDistance),
            0f,
            1f
        );
        return GameAudio.Silent(voice.Game)
            ? 0f
            : GameAudio.Volume(voice.Game) * fade * Config.Current.Volume(voice.Group);
    }

    // ---- per frame (game thread) -----------------------------------------

    public void Update()
    {
        var camera = MySector.MainCamera;
        if (camera == null)
            return;

        var listener = camera.Position;
        var config = Config.Current;
        if (config.Quality != quality)
        {
            quality = config.Quality;
            Native.ra_set_quality(ctx, (uint)config.Quality);
        }
        var wantEar = (config.EarAdaptation, config.EarMaxCut, config.EarMaxBoost);
        if (ear != wantEar)
        {
            ear = wantEar;
            Native.ra_ear(
                ctx,
                config.EarAdaptation ? 1u : 0u,
                config.EarMaxCut,
                config.EarMaxBoost
            );
        }
        if (config.Doppler != doppler)
        {
            doppler = config.Doppler;
            Native.ra_doppler(ctx, doppler / 100f);
        }
        for (var i = 0; i < Materials.Length; i++)
        {
            var want = config.Reflection(Materials[i]);
            if (want == reflection[i])
                continue;
            reflection[i] = want;
            Native.ra_material_reflection(ctx, (uint)Materials[i], want);
            geometry.Invalidate();
            doors.Reset(ctx);
        }

        if (frameCounter++ % 30 == 0)
        {
            var old = frame.Grid;
            if (frame.Update(AnchorGrid(listener, frame.Grid), listener) && diag != null)
            {
                diag.FrameChanges++;
                Diagnostics.Log(
                    $"frame {old?.DisplayName ?? "world"} -> {frame.Grid?.DisplayName ?? "world"} at {listener}"
                );
            }
            if (geometry.Update(ctx, frame, listener, config.GeometryRadius) && diag != null)
            {
                diag.Rebuilds++;
                Diagnostics.Log(
                    $"geometry rebuilt at frame {frameCounter}: {geometry.Boxes} boxes, {geometry.Shapes} shapes, {geometry.Reason}"
                );
            }
            doors.Collect(ctx, frame, listener, config.GeometryRadius);
        }
        else
        {
            frame.Update(frame.Grid, listener);
            doors.Update(ctx, frame);
        }

        AcousticFrame.ToEngine(frame.Point(listener), position);
        var (yaw, pitch, roll) = AcousticFrame.Orientation(
            frame.Direction(camera.ForwardVector),
            frame.Direction(camera.UpVector)
        );
        Native.ra_listener(ctx, position, yaw, pitch, roll);
        PoseTrace?.WriteLine(
            $"{Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency:F6} {position[0]:F5} {position[1]:F5} {position[2]:F5}"
        );

        var audio = MyAudio.Static;
        var gain = audio == null || audio.Mute || audio.GameSoundIsPaused ? 0f : audio.VolumeGame;
        if (Math.Abs(gain - master) > 0.001f)
        {
            master = gain;
            Native.ra_master(ctx, gain);
        }

        UpdateVoices();
        if (diag != null)
        {
            if (geometry.Inside(listener))
                diag.ListenerInside++;
            Native.ra_stats(ctx, stats);
            if (stats[0] > diag.MaxTickMs)
                diag.MaxTickMs = stats[0];
            diag.Update(ctx, frameCounter);
        }

        if (config.ShowStats)
            DrawStats();
        if (LogStats && frameCounter % 300 == 0)
        {
            MyLog.Default.WriteLine($"{Plugin.Name}: {StatsText().Replace("\n", " | ")}");
            Diagnostics.Log(diag.Text());
        }
    }

    /// <summary>
    /// Each frame's listener position as sent to the engine, with the time
    /// it was sent: the input of native/raytraced-audio/examples/doppler.rs.
    /// </summary>
    private static readonly StreamWriter PoseTrace = Environment.GetEnvironmentVariable(
        "RAYTRACED_AUDIO_POSE_TRACE"
    )
        is { Length: > 0 } file
        ? new StreamWriter(file) { AutoFlush = true }
        : null;

    internal static readonly bool LogStats =
        Environment.GetEnvironmentVariable("RAYTRACED_AUDIO_LOG_STATS") == "1";

    private void UpdateVoices()
    {
        finished.Clear();
        lock (voices)
        {
            foreach (var v in voices.Values)
            {
                if (
                    !GameAudio.IsValid(v.Game)
                    || !GameAudio.IsPlaying(v.Game)
                    || GameAudio.BuffersQueued(v.Game) == 0
                )
                    finished.Add(v);
            }
            foreach (var v in finished)
                voices.Remove(v.Game);
        }
        foreach (var v in finished)
            Release(v, true);
        RemoveRetired();

        // A changed frame moves every source and the listener at once; the
        // engine takes a move faster than sound as a jump (what was
        // emitted before rings out where it was), so nothing restarts
        lock (voices)
        {
            foreach (var v in voices.Values)
            {
                SetPosition(v);
                Native.ra_source_set(ctx, v.Source, position, 1);
                var loudness = Loudness(v);
                if (Math.Abs(loudness - v.Loudness) > 0.02f * v.Loudness)
                {
                    v.Loudness = loudness;
                    Native.ra_source_loudness(ctx, v.Source, loudness);
                }
                UpdateGain(v);
            }
        }
    }

    /// <summary>
    /// The grid the listener is in or on: the controlled ship, else the
    /// grid it was on while it stays near it, else the biggest grid around
    /// the camera. Staying keeps the frame from flipping where two grids'
    /// boxes meet.
    /// </summary>
    private static MyCubeGrid AnchorGrid(Vector3D listener, MyCubeGrid current)
    {
        var controlled = MySession.Static?.ControlledEntity as MyEntity;
        if (controlled is MyCockpit cockpit)
            return cockpit.CubeGrid;
        if (controlled is MyCharacter character && character.Parent is MyCubeBlock seat)
            return seat.CubeGrid;

        if (
            current is { Closed: false, Physics: not null }
            && current.PositionComp.WorldAABB.Inflate(AnchorKeepDistance).Contains(listener)
                != ContainmentType.Disjoint
        )
            return current;

        MyCubeGrid best = null;
        var box = new BoundingBoxD(listener - 3, listener + 3);
        var found = new List<MyEntity>();
        MyGamePruningStructure.GetTopMostEntitiesInBox(ref box, found);
        foreach (var e in found)
        {
            if (
                e is MyCubeGrid grid
                && grid.Physics != null
                && grid.Projector == null
                && (best == null || grid.BlocksCount > best.BlocksCount)
            )
                best = grid;
        }
        return best;
    }

    /// <summary>How far outside its bounding box the listener may go before the frame leaves a grid (m).</summary>
    private const double AnchorKeepDistance = 10;

    private void DrawStats() =>
        MyRenderProxy.DebugDrawText2D(new Vector2(20, 200), StatsText(), Color.Yellow, 0.7f);

    private string StatsText()
    {
        Native.ra_stats(ctx, stats);
        int count,
            audible = 0;
        lock (voices)
        {
            count = voices.Count;
            foreach (var v in voices.Values)
                if (GameAudio.NativeVolume(v.Game) > 0f)
                    audible++;
        }
        Native.ra_trace_stats(ctx, trace, (uint)trace.Length);
        var walk = trace[3] > 0 ? $", GPU walk {trace[2]:0.0} ms, {trace[16]:0} MiB" : "";
        return $"Raytraced Audio: {count} voices ({audible} audible in XAudio2), {clips.Count} clips, {geometry.Boxes} boxes, {geometry.Shapes} shapes, {doors.Count} doors, {geometry.TerrainTriangles} terrain tris\n"
            + $"tick {stats[0]:0.0} ms ({stats[1]:0} ticks){walk}, output load {stats[2] * 100:0}%, mixer rendering {stats[3]:0}, frame {(frame.Grid?.DisplayName ?? "world")}";
    }
}
