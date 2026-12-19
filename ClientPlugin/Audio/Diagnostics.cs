using System.Collections.Generic;
using System.Linq;
using System.Text;
using VRage.Utils;

namespace ClientPlugin.Audio;

/// <summary>
/// Test counters, only with RAYTRACED_AUDIO_LOG_STATS=1: per cue, how many
/// voices the game started, how many were taken over and how many of those
/// were heard (their source's output peak reached <see cref="AudibleLevel"/>).
/// </summary>
internal sealed class Diagnostics
{
    /// <summary>-60 dBFS.</summary>
    private const float AudibleLevel = 1e-3f;

    /// <summary>Frames to wait after a voice stopped before reading its peak (its paths still carry it).</summary>
    private const int PeakDelayFrames = 90;

    private sealed class Cue
    {
        public int Started,
            Taken,
            Heard,
            Silent,
            Inside;
    }

    private readonly Dictionary<string, Cue> cues = new();
    private readonly int[] groups = new int[System.Enum.GetValues(typeof(SoundGroup)).Length];
    private readonly Queue<(uint handle, string cue, int due, int played)> pending = new();
    private readonly float[] meter = new float[2];

    // Comma separated parts of cue names
    private static readonly string[] LogCues = System
        .Environment.GetEnvironmentVariable("RAYTRACED_AUDIO_LOG_CUE")
        ?.Split(new[] { ',' }, System.StringSplitOptions.RemoveEmptyEntries);
    public float MaxTickMs;
    public int ListenerInside,
        Rebuilds,
        FrameChanges;

    private Cue Get(string name)
    {
        if (!cues.TryGetValue(name, out var c))
            cues[name] = c = new Cue();
        return c;
    }

    public void Started(string cue)
    {
        lock (cues)
            Get(cue).Started++;
    }

    public void Taken(string cue, bool inside, SoundGroup group)
    {
        lock (cues)
        {
            groups[(int)group]++;
            var c = Get(cue);
            c.Taken++;
            if (inside)
                c.Inside++;
        }
    }

    public void Released(uint handle, string cue, int frame, int played)
    {
        if (handle == 0)
            return;
        lock (cues)
            pending.Enqueue((handle, cue, frame + PeakDelayFrames, played));
    }

    public void Update(System.IntPtr ctx, int frame)
    {
        lock (cues)
        {
            while (pending.Count > 0 && pending.Peek().due <= frame)
            {
                var (handle, cue, due, start) = pending.Dequeue();
                var played = due - PeakDelayFrames - start;
                if (Native.ra_voice_meter(ctx, handle, meter) == 0)
                    continue;
                var peak = meter[0];
                if (Logs(cue))
                    Log(
                        $"voice {cue}: played {played} frames from frame {start}, peak {20 * System.Math.Log10(System.Math.Max(peak, 1e-9)):0.0} dBFS, onset {meter[1] * 1000:0} ms"
                    );
                if (peak >= AudibleLevel)
                    Get(cue).Heard++;
                else
                    Get(cue).Silent++;
            }
        }
    }

    public string Text()
    {
        var sb = new StringBuilder(
            $"max tick {MaxTickMs:0} ms, geometry rebuilds {Rebuilds}, frame changes {FrameChanges}, listener inside geometry {ListenerInside} frames; cues (started/taken/heard/silent/inside) by group and cue:"
        );
        MaxTickMs = 0;
        lock (cues)
        {
            sb.Append(" groups (taken):");
            foreach (var g in (SoundGroup[])System.Enum.GetValues(typeof(SoundGroup)))
                sb.Append($" {g} {groups[(int)g]};");
            sb.Append(" cues:");
            foreach (var kv in cues.OrderByDescending(kv => kv.Value.Started))
                sb.Append(
                    $" {kv.Key} {kv.Value.Started}/{kv.Value.Taken}/{kv.Value.Heard}/{kv.Value.Silent}/{kv.Value.Inside};"
                );
        }
        return sb.ToString();
    }

    public static bool Logs(string cue) =>
        LogCues != null && cue != null && System.Array.Exists(LogCues, cue.Contains);

    public static void Log(string text) => MyLog.Default.WriteLine($"{Plugin.Name}: {text}");
}
