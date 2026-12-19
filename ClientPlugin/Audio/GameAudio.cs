using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using VRage.Audio;

namespace ClientPlugin.Audio;

/// <summary>
/// Reflection access to the internals of VRage.Audio. Nothing here names a
/// SharpDX type: on Linux the game's XAudio2 types come from the
/// linux-compat shim, on Windows from SharpDX, so they are read by name.
/// </summary>
internal static class GameAudio
{
    public static readonly Type SourceVoiceType = AccessTools.TypeByName(
        "VRage.Audio.MySourceVoice"
    );
    public static readonly Type XAudio2Type = AccessTools.TypeByName("VRage.Audio.MyXAudio2");
    public static readonly Type WaveType = AccessTools.TypeByName("VRage.Audio.MyInMemoryWave");

    private static readonly FieldInfo LoopBuffers = AccessTools.Field(
        SourceVoiceType,
        "m_loopBuffers"
    );
    private static readonly FieldInfo Voice = AccessTools.Field(SourceVoiceType, "m_voice");
    private static readonly FieldInfo VolumeBase = AccessTools.Field(
        SourceVoiceType,
        "m_volumeBase"
    );
    private static readonly FieldInfo VolumeMultiplier = AccessTools.Field(
        SourceVoiceType,
        "m_volumeMultiplier"
    );
    private static readonly FieldInfo EmitterField = AccessTools.Field(SourceVoiceType, "Emitter");
    private static readonly FieldInfo Sounds3D = AccessTools.Field(XAudio2Type, "m_3Dsounds");

    private static readonly PropertyInfo CueEnum = AccessTools.Property(SourceVoiceType, "CueEnum");
    private static readonly PropertyInfo IsPlayingProp = AccessTools.Property(
        SourceVoiceType,
        "IsPlaying"
    );
    private static readonly PropertyInfo IsValidProp = AccessTools.Property(
        SourceVoiceType,
        "IsValid"
    );
    private static readonly PropertyInfo IsLoopableProp = AccessTools.Property(
        SourceVoiceType,
        "IsLoopable"
    );
    private static readonly PropertyInfo IsBufferedProp = AccessTools.Property(
        SourceVoiceType,
        "IsBuffered"
    );
    private static readonly PropertyInfo SilentProp = AccessTools.Property(
        SourceVoiceType,
        "Silent"
    );
    private static readonly PropertyInfo FrequencyRatioProp = AccessTools.Property(
        SourceVoiceType,
        "FrequencyRatio"
    );

    private static readonly PropertyInfo WaveBuffer = AccessTools.Property(WaveType, "Buffer");
    private static readonly PropertyInfo WaveFormatProp = AccessTools.Property(
        WaveType,
        "WaveFormat"
    );
    private static readonly PropertyInfo WaveStream = AccessTools.Property(WaveType, "Stream");

    private static MethodInfo setVolume;
    private static MethodInfo getVolume;
    private static PropertyInfo stateProp;
    private static FieldInfo buffersQueued;

    public static IMy3DSoundEmitter Emitter(object voice) =>
        (IMy3DSoundEmitter)EmitterField.GetValue(voice);

    public static MyCueId Cue(object voice) => (MyCueId)CueEnum.GetValue(voice);

    public static bool IsPlaying(object voice) => (bool)IsPlayingProp.GetValue(voice);

    public static bool IsValid(object voice) => (bool)IsValidProp.GetValue(voice);

    public static bool IsLoopable(object voice) => (bool)IsLoopableProp.GetValue(voice);

    public static bool IsBuffered(object voice) => (bool)IsBufferedProp.GetValue(voice);

    public static bool Silent(object voice) => (bool)SilentProp.GetValue(voice);

    public static float FrequencyRatio(object voice) => (float)FrequencyRatioProp.GetValue(voice);

    public static object[] Waves(object voice) => (object[])LoopBuffers.GetValue(voice);

    /// <summary>The volume the game wants for the voice (before 3D attenuation).</summary>
    public static float Volume(object voice) =>
        (float)VolumeBase.GetValue(voice) * (float)VolumeMultiplier.GetValue(voice);

    public static void SetVolumeBase(object voice, float volume) =>
        VolumeBase.SetValue(voice, volume);

    /// <summary>Volume of the underlying XAudio2 voice, bypassing MySourceVoice.</summary>
    public static void SetNativeVolume(object voice, float volume)
    {
        var native = Voice.GetValue(voice);
        if (native == null)
            return;
        var type = native.GetType();
        setVolume ??=
            AccessTools.Method(type, "SetVolume", new[] { typeof(float), typeof(int) })
            ?? AccessTools.Method(type, "SetVolume", new[] { typeof(float) })
            ?? throw new MissingMethodException(type.FullName, "SetVolume");
        var args =
            setVolume.GetParameters().Length == 1
                ? new object[] { volume }
                : new object[] { volume, 0 };
        setVolume.Invoke(native, args);
    }

    /// <summary>Volume of the underlying XAudio2 voice.</summary>
    public static float NativeVolume(object voice)
    {
        var native = Voice.GetValue(voice);
        if (native == null)
            return 0f;
        getVolume ??= AccessTools.Method(
            native.GetType(),
            "GetVolume",
            new[] { typeof(float).MakeByRefType() }
        );
        var args = new object[] { 0f };
        getVolume.Invoke(native, args);
        return (float)args[0];
    }

    /// <summary>Buffers still queued on the XAudio2 voice, -1 if unknown.</summary>
    public static int BuffersQueued(object voice)
    {
        var native = Voice.GetValue(voice);
        if (native == null)
            return 0;
        stateProp ??= AccessTools.Property(native.GetType(), "State");
        var state = stateProp?.GetValue(native);
        if (state == null)
            return -1;
        buffersQueued ??= AccessTools.Field(state.GetType(), "BuffersQueued");
        return buffersQueued == null ? -1 : Convert.ToInt32(buffersQueued.GetValue(state));
    }

    /// <summary>Is the emitter's voice updated as a 3D sound?</summary>
    public static bool Is3D(IMy3DSoundEmitter emitter)
    {
        if (MyAudio.Static == null || !XAudio2Type.IsInstanceOfType(MyAudio.Static))
            return false;
        var list = (List<IMy3DSoundEmitter>)Sounds3D.GetValue(MyAudio.Static);
        lock (list)
            return list.Contains(emitter);
    }

    public static object WaveBufferOf(object wave) => WaveBuffer.GetValue(wave);

    public static object WaveFormatOf(object wave) => WaveFormatProp.GetValue(wave);

    /// <summary>The wave's SoundStream (SharpDX on Windows), null if the platform has none.</summary>
    public static object WaveStreamOf(object wave) => WaveStream?.GetValue(wave);
}
