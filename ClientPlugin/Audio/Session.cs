using System;
using System.Collections.Generic;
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
        public float Gain = -1;
        public int FrameVersion;
    }

    private readonly IntPtr ctx;
    private readonly ClipCache clips;
    private readonly AcousticFrame frame = new();
    private readonly GeometryBuilder geometry = new();
    private readonly Dictionary<object, Voice> voices = new(ReferenceEqualityComparer.Instance);
    private readonly List<Voice> finished = new();
    private readonly float[] position = new float[3];
    private readonly float[] stats = new float[4];
    private int frameCounter;
    private float master = -1;
    private TraceQuality? quality;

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
        var flags =
            Environment.GetEnvironmentVariable("RAYTRACED_AUDIO_NULL_OUTPUT") == "1" ? 1u : 0u;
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
            $"{Plugin.Name}: engine started, {Native.ra_sample_rate(ctx)} Hz output"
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
            Release(old);
            GameAudio.SetNativeVolume(gameVoice, GameAudio.Volume(gameVoice));
        }

        var emitter = GameAudio.Emitter(gameVoice);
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
            FrameVersion = frame.Version,
        };
        SetPosition(voice);
        voice.Source = Native.ra_source_add(ctx, position, Loudness(voice));
        voice.Handle = Native.ra_play(
            ctx,
            voice.Source,
            start,
            loop,
            1f,
            GameAudio.FrequencyRatio(gameVoice)
        );
        if (voice.Handle == 0)
        {
            Native.ra_source_remove(ctx, voice.Source);
            return;
        }
        UpdateGain(voice);
        GameAudio.SetNativeVolume(gameVoice, 0f);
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

    /// <summary>The game finished or faded out a voice.</summary>
    public void OnStop(object gameVoice)
    {
        Voice voice;
        lock (voices)
        {
            if (!voices.TryGetValue(gameVoice, out voice))
                return;
            voices.Remove(gameVoice);
        }
        Release(voice);
    }

    public bool Owns(object gameVoice)
    {
        lock (voices)
            return voices.ContainsKey(gameVoice);
    }

    /// <summary>Distance the game expects back from Apply3D.</summary>
    public static float Distance(object gameVoice) =>
        (float)(GameAudio.Emitter(gameVoice)?.SourcePosition.Length() ?? 0);

    private void Release(Voice voice)
    {
        Native.ra_stop(ctx, voice.Handle);
        Native.ra_source_remove(ctx, voice.Source);
    }

    private float Loudness(Voice voice) =>
        Math.Max(1f, voice.MaxDistance * Config.Current.Loudness);

    private void SetPosition(Voice voice)
    {
        var camera = MySector.MainCamera;
        var world = (camera?.Position ?? Vector3D.Zero) + voice.Emitter.SourcePosition;
        AcousticFrame.ToEngine(frame.Point(world), position);
    }

    /// <summary>The game's volume, faded out over the last fifth of its max distance (where the game would stop it).</summary>
    private void UpdateGain(Voice voice)
    {
        var distance = (float)voice.Emitter.SourcePosition.Length();
        var fade = MathHelper.Clamp(
            (voice.MaxDistance - distance) / (0.2f * voice.MaxDistance),
            0f,
            1f
        );
        var gain = GameAudio.Silent(voice.Game) ? 0f : GameAudio.Volume(voice.Game) * fade;
        if (Math.Abs(gain - voice.Gain) < 0.005f)
            return;
        voice.Gain = gain;
        Native.ra_source_gain(ctx, voice.Source, gain);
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

        if (frameCounter++ % 30 == 0)
        {
            frame.Update(AnchorGrid(listener), listener);
            geometry.Update(ctx, frame, listener, config.GeometryRadius);
        }
        else
        {
            frame.Update(frame.Grid, listener);
        }

        AcousticFrame.ToEngine(frame.Point(listener), position);
        var (yaw, pitch, roll) = AcousticFrame.Orientation(
            frame.Direction(camera.ForwardVector),
            frame.Direction(camera.UpVector)
        );
        Native.ra_listener(ctx, position, yaw, pitch, roll);

        var audio = MyAudio.Static;
        var gain = audio == null || audio.Mute || audio.GameSoundIsPaused ? 0f : audio.VolumeGame;
        if (Math.Abs(gain - master) > 0.001f)
        {
            master = gain;
            Native.ra_master(ctx, gain);
        }

        UpdateVoices();

        if (config.ShowStats)
            DrawStats();
        if (LogStats && frameCounter % 300 == 0)
            MyLog.Default.WriteLine($"{Plugin.Name}: {StatsText().Replace("\n", " | ")}");
    }

    private static readonly bool LogStats =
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
            Release(v);

        lock (voices)
        {
            foreach (var v in voices.Values)
            {
                if (v.FrameVersion != frame.Version)
                    Rebase(v);
                SetPosition(v);
                Native.ra_source_set(ctx, v.Source, position, 1);
                UpdateGain(v);
            }
        }
    }

    /// <summary>
    /// The frame moved under the voice: a new source at the new place, so
    /// the jump is not heard as motion. A loop restarts, a one-shot ends.
    /// </summary>
    private void Rebase(Voice v)
    {
        v.FrameVersion = frame.Version;
        Release(v);
        SetPosition(v);
        v.Source = Native.ra_source_add(ctx, position, Loudness(v));
        v.Handle =
            v.LoopClip != 0
                ? Native.ra_play(ctx, v.Source, 0, v.LoopClip, 1f, GameAudio.FrequencyRatio(v.Game))
                : 0;
        v.Gain = -1;
    }

    /// <summary>The grid the listener is in or on: the controlled ship, else the biggest grid around the camera.</summary>
    private static MyCubeGrid AnchorGrid(Vector3D listener)
    {
        var controlled = MySession.Static?.ControlledEntity as MyEntity;
        if (controlled is MyCockpit cockpit)
            return cockpit.CubeGrid;
        if (controlled is MyCharacter character && character.Parent is MyCubeBlock seat)
            return seat.CubeGrid;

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
        return $"Raytraced Audio: {count} voices ({audible} audible in XAudio2), {clips.Count} clips, {geometry.Boxes} boxes, {geometry.TerrainTriangles} terrain tris\n"
            + $"tick {stats[0]:0.0} ms ({stats[1]:0} ticks), output load {stats[2] * 100:0}%, frame {(frame.Grid?.DisplayName ?? "world")}";
    }
}
