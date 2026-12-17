using System.Reflection;
using ClientPlugin.Audio;
using HarmonyLib;

namespace ClientPlugin.Patches;

// The game's types are internal and their XAudio2 parameter types differ
// between Windows (SharpDX) and Linux (the linux-compat shim), so the
// targets are found by name and arguments are taken as objects.

[HarmonyPatch]
internal static class SourceVoiceStartPatch
{
    private static MethodBase TargetMethod() =>
        AccessTools.Method(GameAudio.SourceVoiceType, "Start");

    private static void Prefix(object __instance, bool skipIntro, bool skipToEnd)
    {
        Session.Current?.OnStart(__instance, skipIntro, skipToEnd);
    }
}

[HarmonyPatch]
internal static class SourceVoiceSetVolumePatch
{
    private static MethodBase TargetMethod() =>
        AccessTools.Method(GameAudio.SourceVoiceType, "SetVolume");

    private static bool Prefix(object __instance, float volume)
    {
        return Session.Current?.OnSetVolume(__instance, volume) != true;
    }
}

[HarmonyPatch]
internal static class SourceVoiceFinishedPatch
{
    private static MethodBase TargetMethod() =>
        AccessTools.Method(GameAudio.SourceVoiceType, "OnAllBuffersFinished");

    private static void Postfix(object __instance)
    {
        Session.Current?.OnStop(__instance, true);
    }
}

[HarmonyPatch]
internal static class SourceVoiceFadeoutPatch
{
    private static MethodBase TargetMethod() =>
        AccessTools.Method(
            AccessTools.TypeByName("VRage.Audio.MySourceVoicePool"),
            "AddToFadeoutList"
        );

    private static void Prefix(object voice)
    {
        Session.Current?.OnStop(voice, false);
    }
}

/// <summary>The game's own panning and attenuation of a voice we render: skipped, the native voice stays muted.</summary>
[HarmonyPatch]
internal static class Apply3DPatch
{
    private static MethodBase TargetMethod() =>
        AccessTools.Method(GameAudio.XAudio2Type, "Apply3D");

    private static bool Prefix(object[] __args, ref float __result)
    {
        var session = Session.Current;
        var voice = __args[0];
        if (session == null || voice == null || !session.Owns(voice))
            return true;
        __result = Session.Distance(voice);
        return false;
    }
}
