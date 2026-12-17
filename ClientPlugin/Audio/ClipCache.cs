using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;

namespace ClientPlugin.Audio;

/// <summary>
/// Turns the game's in-memory waves into mono float clips of the native
/// engine, once per wave. Only PCM and IEEE float waves are read; others
/// (ADPCM, xWMA on Windows) stay with the game. On Linux every wave is
/// decoded to PCM at load by linux-compat.
/// </summary>
internal sealed class ClipCache
{
    private const int EncodingPcm = 1;
    private const int EncodingFloat = 3;

    private readonly IntPtr ctx;
    private readonly Dictionary<object, uint> clips = new(ReferenceEqualityComparer.Instance);

    public ClipCache(IntPtr ctx)
    {
        this.ctx = ctx;
    }

    public int Count => clips.Count;

    /// <summary>The clip of a wave, 0 if the wave is missing or not readable.</summary>
    public uint Get(object wave)
    {
        if (wave == null)
            return 0;
        lock (clips)
        {
            if (clips.TryGetValue(wave, out var clip))
                return clip;
            clip = Create(wave);
            clips[wave] = clip;
            return clip;
        }
    }

    private uint Create(object wave)
    {
        var format = GameAudio.WaveFormatOf(wave);
        var buffer = GameAudio.WaveBufferOf(wave);
        if (format == null || buffer == null)
            return 0;

        var encoding = Convert.ToInt32(Traverse.Create(format).Property("Encoding").GetValue());
        var channels = Convert.ToInt32(Traverse.Create(format).Property("Channels").GetValue());
        var rate = Convert.ToInt32(Traverse.Create(format).Property("SampleRate").GetValue());
        var bits = Convert.ToInt32(Traverse.Create(format).Property("BitsPerSample").GetValue());
        if (encoding != EncodingPcm && encoding != EncodingFloat || channels < 1 || rate <= 0)
            return 0;

        var bytes = ReadBytes(buffer);
        if (bytes == null || bytes.Length == 0)
            return 0;

        var mono = ToMono(bytes, encoding == EncodingFloat, bits, channels);
        if (mono == null || mono.Length == 0)
            return 0;
        return Native.ra_clip_create(ctx, mono, (uint)mono.Length, rate);
    }

    /// <summary>Sample bytes of an AudioBuffer: the shim's Data array, or SharpDX's native stream.</summary>
    private static byte[] ReadBytes(object buffer)
    {
        var t = Traverse.Create(buffer);
        var length = Convert.ToInt32(t.Field("AudioBytes").GetValue());
        if (t.Field("Data").GetValue() is byte[] data)
        {
            if (length <= 0 || length >= data.Length)
                return data;
            var head = new byte[length];
            Array.Copy(data, head, length);
            return head;
        }

        var stream = t.Property("Stream").GetValue();
        if (stream == null || length <= 0)
            return null;
        var pointer = (IntPtr)Traverse.Create(stream).Property("DataPointer").GetValue();
        if (pointer == IntPtr.Zero)
            return null;
        var bytes = new byte[length];
        Marshal.Copy(pointer, bytes, 0, length);
        return bytes;
    }

    private static float[] ToMono(byte[] b, bool isFloat, int bits, int channels)
    {
        var bytesPerSample = bits / 8;
        if (bytesPerSample < 1)
            return null;
        var frames = b.Length / (bytesPerSample * channels);
        var mono = new float[frames];
        var scale = 1f / channels;
        for (var f = 0; f < frames; f++)
        {
            var sum = 0f;
            for (var c = 0; c < channels; c++)
            {
                var o = (f * channels + c) * bytesPerSample;
                sum += (isFloat, bits) switch
                {
                    (true, 32) => BitConverter.ToSingle(b, o),
                    (false, 8) => (b[o] - 128) / 128f,
                    (false, 16) => BitConverter.ToInt16(b, o) / 32768f,
                    (false, 24) => ((b[o] | b[o + 1] << 8 | (sbyte)b[o + 2] << 16)) / 8388608f,
                    (false, 32) => BitConverter.ToInt32(b, o) / 2147483648f,
                    _ => 0f,
                };
            }
            mono[f] = sum * scale;
        }
        return mono;
    }
}

/// <summary>Reference equality for objects (missing from .NET Framework).</summary>
internal sealed class ReferenceEqualityComparer : IEqualityComparer<object>
{
    public static readonly ReferenceEqualityComparer Instance = new();

    public new bool Equals(object x, object y) => ReferenceEquals(x, y);

    public int GetHashCode(object obj) =>
        System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
}
