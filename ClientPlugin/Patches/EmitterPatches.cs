using ClientPlugin.Audio;
using HarmonyLib;
using Sandbox.Game.Entities;

namespace ClientPlugin.Patches;

/// <summary>
/// When a loop is stopped without force, the game plays its End sample next
/// on the same emitter, but it drops the emitter's Force2D for it. So the
/// End of a loop the game played 2D (a hand drill or grinder in first
/// person, a ship's sounds in its cockpit) comes out 3D: the other
/// recording, at the emitter. The plugin takes that voice over and renders
/// it next to the head while the loop came from the game, about 20 dB
/// louder. These patches keep the End 2D when its loop was.
/// </summary>
[HarmonyPatch(typeof(MyEntity3DSoundEmitter), nameof(MyEntity3DSoundEmitter.StopSound))]
internal static class EmitterStopSoundPatch
{
    [System.ThreadStatic]
    internal static bool EndIn2D;

    private static void Prefix(MyEntity3DSoundEmitter __instance, bool forced)
    {
        EndIn2D = Session.Current != null && !forced && __instance.Loop && __instance.Plays2D;
    }

    private static void Finalizer() => EndIn2D = false;
}

[HarmonyPatch(typeof(MyEntity3DSoundEmitter), "PlaySoundInternal")]
internal static class EmitterPlaySoundInternalPatch
{
    private static void Prefix(bool skipToEnd, ref bool force2D)
    {
        if (skipToEnd && EmitterStopSoundPatch.EndIn2D)
            force2D = true;
    }
}
