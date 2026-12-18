using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.Weapons;
using SpaceEngineers.Game.Entities.Blocks;
using VRage.Audio;
using VRage.Data.Audio;
using VRage.Game.ModAPI;

namespace ClientPlugin.Audio;

/// <summary>Sources a player can set the volume of, each with a slider in <see cref="Config"/>.</summary>
public enum SoundGroup
{
    Thrusters,
    Weapons,
    Tools,
    Blocks,
    SoundBlocks,
    Characters,
    Impacts,
}

internal static class SoundGroups
{
    /// <summary>
    /// The group of a sound, by the entity its emitter belongs to. Emitters
    /// without an entity (projectiles, explosions, collisions, meteors) go
    /// by the cue's category: shots are weapons, the rest impacts.
    /// </summary>
    public static SoundGroup Of(IMy3DSoundEmitter emitter, MySoundData cue)
    {
        var entity = (emitter as MyEntity3DSoundEmitter)?.Entity;
        if (entity is MyCubeBlock block && IsShipSound(block.CubeGrid, emitter))
            return SoundGroup.Thrusters;
        switch (entity)
        {
            case MyCharacter:
                return SoundGroup.Characters;
            case IMyGunObject<MyToolBase>:
                return SoundGroup.Tools;
            case MyUserControllableGun or IMyGunObject<MyDeviceBase> or MyAmmoBase:
                return SoundGroup.Weapons;
            case MyThrust or MyCubeGrid:
                return SoundGroup.Thrusters;
            case MySoundBlock:
                return SoundGroup.SoundBlocks;
            case MyCubeBlock:
                return SoundGroup.Blocks;
        }
        return cue.Category.ToString().StartsWith("SHOT") ? SoundGroup.Weapons : SoundGroup.Impacts;
    }

    /// <summary>
    /// A ship's engine, thruster and wind sounds come from its
    /// <see cref="MyShipSoundComponent"/>, whose emitters sit on the main
    /// cockpit or another block of the grid.
    /// </summary>
    private static bool IsShipSound(MyCubeGrid grid, IMy3DSoundEmitter emitter) =>
        grid?.Components.Get<MyShipSoundComponent>() is { } ship
        && System.Array.IndexOf(ShipEmitters(ship), emitter) >= 0;

    private static readonly AccessTools.FieldRef<
        MyShipSoundComponent,
        MyEntity3DSoundEmitter[]
    > ShipEmitters = AccessTools.FieldRefAccess<MyShipSoundComponent, MyEntity3DSoundEmitter[]>(
        "m_emitters"
    );
}
