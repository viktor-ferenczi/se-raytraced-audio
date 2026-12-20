using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace ClientPlugin.Audio;

/// <summary>
/// P/Invoke surface of the native library (native/raytraced-audio).
/// Coordinates are the engine's: meters, right-handed, +z up.
/// </summary>
internal static class Native
{
    private const string Lib = "raytraced_audio";
    public const uint AbiVersion = 7;

    public static bool IsWindows => Path.DirectorySeparatorChar == '\\';
    public static string FileName => IsWindows ? "raytraced_audio.dll" : "libraytraced_audio.so";

    /// <summary>Name of the manifest asset that downloads the library into the plugin's Bin folder.</summary>
    public const string AssetName = "Native";

    /// <summary>Path of the <see cref="AssetName"/> asset Pulsar passed to LoadAssets.</summary>
    public static string AssetFile;

    /// <summary>Folder Pulsar passed to LoadAssets, searched for the library.</summary>
    public static string AssetFolder;

    /// <summary>Where the library was loaded from, once <see cref="Load"/> succeeded.</summary>
    public static string LoadedPath { get; private set; }

    /// <summary>Loads the library once; returns null on success or the reason it failed.</summary>
    public static string Load()
    {
        if (LoadedPath != null)
            return null;

        var path = Candidates().FirstOrDefault(File.Exists);
        if (path == null)
            return $"{FileName} not found (searched: {string.Join(", ", Candidates())})";

#if NETFRAMEWORK
        // DllImport finds a module of the same name that is already loaded
        if (LoadLibraryW(path) == IntPtr.Zero)
            return $"LoadLibrary failed for {path} (error {Marshal.GetLastWin32Error()})";
#else
        var handle = NativeLibrary.Load(path);
        NativeLibrary.SetDllImportResolver(
            typeof(Native).Assembly,
            (name, _, _) => name == Lib ? handle : IntPtr.Zero
        );
#endif
        var abi = ra_abi_version();
        if (abi != AbiVersion)
            return $"{path} has ABI version {abi}, the plugin needs {AbiVersion}";

        LoadedPath = path;
        return null;
    }

    private static IEnumerable<string> Candidates()
    {
        var env = Environment.GetEnvironmentVariable("RAYTRACED_AUDIO_NATIVE");
        if (!string.IsNullOrEmpty(env))
            yield return Directory.Exists(env) ? Path.Combine(env, FileName) : env;

        if (!string.IsNullOrEmpty(AssetFile))
            yield return AssetFile;

        var rid = IsWindows ? "win-x64" : "linux-x64";
        string assemblyDir = null;
        try
        {
            assemblyDir = Path.GetDirectoryName(typeof(Native).Assembly.Location);
        }
        catch (Exception) { }

        foreach (var dir in new[] { AssetFolder, assemblyDir })
        {
            if (string.IsNullOrEmpty(dir))
                continue;
            yield return Path.Combine(dir, FileName);
            yield return Path.Combine(dir, "Native", rid, FileName);
        }
    }

    public static string LastError()
    {
        var buf = new byte[1024];
        var len = ra_last_error(buf, (uint)buf.Length);
        return Encoding.UTF8.GetString(buf, 0, (int)Math.Min(len, buf.Length - 1));
    }

#if NETFRAMEWORK
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryW(string path);
#endif

    [DllImport(Lib)]
    public static extern uint ra_abi_version();

    [DllImport(Lib)]
    private static extern uint ra_last_error(byte[] buf, uint len);

    [DllImport(Lib)]
    public static extern IntPtr ra_create(
        uint quality,
        float tickHz,
        uint flags,
        byte[] captureWav
    );

    [DllImport(Lib)]
    public static extern void ra_destroy(IntPtr ctx);

    [DllImport(Lib)]
    public static extern float ra_sample_rate(IntPtr ctx);

    [DllImport(Lib)]
    public static extern uint ra_set_quality(IntPtr ctx, uint quality);

    [DllImport(Lib)]
    public static extern uint ra_clip_create(IntPtr ctx, float[] samples, uint len, float rate);

    /// <summary>A clip from a compressed wave: MS ADPCM (2), or xWMA (0x161) on Windows only, with its decoded length in bytes (0: unknown); 0 if it can't be decoded.</summary>
    [DllImport(Lib)]
    public static extern uint ra_clip_decode(
        IntPtr ctx,
        uint format,
        uint channels,
        uint rate,
        uint avgBytesPerSecond,
        uint blockAlign,
        uint decodedBytes,
        byte[] data,
        uint len
    );

    [DllImport(Lib)]
    public static extern void ra_clip_release(IntPtr ctx, uint clip);

    [DllImport(Lib)]
    public static extern uint ra_source_add(IntPtr ctx, float[] position, float loudness);

    [DllImport(Lib)]
    public static extern void ra_source_set(IntPtr ctx, uint source, float[] position, uint active);

    [DllImport(Lib)]
    public static extern void ra_source_loudness(IntPtr ctx, uint source, float loudness);

    [DllImport(Lib)]
    public static extern void ra_source_gain(IntPtr ctx, uint source, float gain);

    [DllImport(Lib)]
    public static extern void ra_source_remove(IntPtr ctx, uint source);

    [DllImport(Lib)]
    public static extern uint ra_play(
        IntPtr ctx,
        uint source,
        uint start,
        uint looped,
        float gain,
        float rate
    );

    [DllImport(Lib)]
    public static extern void ra_stop(IntPtr ctx, uint voice);

    [DllImport(Lib)]
    public static extern void ra_listener(
        IntPtr ctx,
        float[] position,
        float yaw,
        float pitch,
        float roll
    );

    [DllImport(Lib)]
    public static extern void ra_master(IntPtr ctx, float gain);

    [DllImport(Lib)]
    public static extern void ra_ear(IntPtr ctx, uint on, float maxCutDb, float maxBoostDb);

    [DllImport(Lib)]
    public static extern void ra_doppler(IntPtr ctx, float strength);

    /// <summary>The share (0 to 1) of what a material reflects as measured that it reflects; the next geometry build takes it.</summary>
    [DllImport(Lib)]
    public static extern void ra_material_reflection(
        IntPtr ctx,
        uint materialPreset,
        float reflection
    );

    [DllImport(Lib)]
    public static extern void ra_geometry_begin(IntPtr ctx);

    [DllImport(Lib)]
    public static extern void ra_geometry_add_mesh(
        IntPtr ctx,
        float[] vertices,
        uint vertexCount,
        uint[] indices,
        uint indexCount,
        uint material
    );

    [DllImport(Lib)]
    public static extern void ra_geometry_add_box(
        IntPtr ctx,
        float[] min,
        float[] max,
        uint material
    );

    [DllImport(Lib)]
    public static extern void ra_geometry_commit(IntPtr ctx);

    /// <summary>A box that moves or changes without a geometry rebuild (min and max corners); returns its handle, uint.MaxValue on failure.</summary>
    [DllImport(Lib)]
    public static extern uint ra_object_add(
        IntPtr ctx,
        float[] min,
        float[] max,
        uint materialPreset
    );

    [DllImport(Lib)]
    public static extern void ra_object_set(IntPtr ctx, uint obj, float[] min, float[] max);

    /// <summary>The opening the object fills (a doorway): a box, thinnest across the opening.</summary>
    [DllImport(Lib)]
    public static extern void ra_object_aperture(IntPtr ctx, uint obj, float[] min, float[] max);

    /// <summary>A disabled object is acoustically absent; its aperture stays, bare.</summary>
    [DllImport(Lib)]
    public static extern void ra_object_enabled(IntPtr ctx, uint obj, uint enabled);

    [DllImport(Lib)]
    public static extern void ra_object_remove(IntPtr ctx, uint obj);

    [DllImport(Lib)]
    public static extern void ra_stats(IntPtr ctx, float[] stats);

    /// <summary>The trace's last tick, the first len of: wall-clock (ms), ticks so far, the GPU walk (ms, 0 on the CPU), 1 if the early rays walk on the GPU, 1 if the tick traced a world change's extra rays, then the tick by part (ms): direct, one-edge, two-edge, early, late, chains, fold, portals, then the last exact frame (ms), exact frames so far, and the GPU walker's memory allocated and reserved (MiB).</summary>
    [DllImport(Lib)]
    public static extern void ra_trace_stats(IntPtr ctx, float[] stats, uint len);

    /// <summary>A voice's loudest output so far and the seconds to its first output (-1: none yet); 0 if it is not metered (see the meter flag of ra_create).</summary>
    [DllImport(Lib)]
    public static extern uint ra_voice_meter(IntPtr ctx, uint voice, float[] meter);
}

/// <summary>Material presets, in the order the native library maps them.</summary>
internal enum AcousticMaterial : uint
{
    Metal = 0,
    Glass = 1,
    HeavyGlass = 2,
    Door = 3,
    HeavyDoor = 4,
    Rock = 5,
    Earth = 6,
    Concrete = 7,
    Carpet = 8,
    Stone = 9,
    Wood = 10,
}
