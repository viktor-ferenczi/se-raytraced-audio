using ClientPlugin.Audio;
using HarmonyLib;
using Sandbox.Game.GUI;
using VRage.Audio;

namespace ClientPlugin.Patches;

/// <summary>
/// The game plays every interface sound (clicks, screens, HUD beeps, voice
/// warnings) 2D through this method, and the plugin leaves them to it. The
/// Interface slider scales the voice it starts. The game resets a voice's
/// multiplier when it reuses it, so other sounds are not affected.
/// </summary>
[HarmonyPatch(typeof(MyGuiAudio), nameof(MyGuiAudio.PlaySound), typeof(MyGuiSounds))]
internal static class GuiAudioPlaySoundPatch
{
    private static void Postfix(MyGuiSounds sound, IMySourceVoice __result)
    {
        var config = Config.Current;
        if (__result == null || !config.Enabled)
            return;
        if (config.InterfaceVolume < 100)
            __result.VolumeMultiplier = config.InterfaceVolume / 100f;
        if (Diagnostics.Logs(sound.ToString()))
            Diagnostics.Log($"interface sound {sound} at {__result.VolumeMultiplier:0.00}");
    }
}
