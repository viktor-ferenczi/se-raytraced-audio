using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using ClientPlugin.Audio;
using ClientPlugin.Settings;
using ClientPlugin.Settings.Elements;

namespace ClientPlugin;

public enum TraceQuality
{
    Low,
    Medium,
    High,
    Ultra,
}

public class Config : INotifyPropertyChanged
{
    #region Options

    private bool enabled = true;
    private TraceQuality quality = TraceQuality.High;
    private int tickRate = 30;
    private bool gpuTrace = true;
    private int geometryRadius = 60;
    private float loudness = 0.25f;
    private int doppler = 35;
    private bool showStats;
    private bool earAdaptation = true;
    private int earMaxCut = 12;
    private int earMaxBoost = 0;
    private int thrusterVolume = 100;
    private int weaponVolume = 100;
    private int toolVolume = 100;
    private int blockVolume = 100;
    private int soundBlockVolume = 100;
    private int characterVolume = 100;
    private int yourFootstepVolume = 100;
    private int impactVolume = 100;
    private int interfaceVolume = 100;
    private int metalReflection = 50;
    private int glassReflection = 50;
    private int doorReflection = 50;
    private int rockReflection = 50;

    #endregion

    #region User interface

    public readonly string Title = "Raytraced Audio";

    [Separator("Sound propagation")]
    [Checkbox(description: "Render 3D game sounds with path-traced binaural propagation")]
    public bool Enabled
    {
        get => enabled;
        set => SetField(ref enabled, value);
    }

    [Dropdown(
        description: "Ray budget of the tracer: higher sounds more detailed and costs more CPU"
    )]
    public TraceQuality Quality
    {
        get => quality;
        set => SetField(ref quality, value);
    }

    [Slider(
        10f,
        60f,
        5f,
        SliderAttribute.SliderType.Integer,
        description: "Simulation ticks per second. Takes effect on the next world load.",
        unit: "Hz"
    )]
    public int TickRate
    {
        get => tickRate;
        set => SetField(ref tickRate, value);
    }

    [Checkbox(
        label: "Trace on the GPU",
        description: "Walk the early rays on the graphics card (Vulkan on Linux, Direct3D 12 on Windows), eight times as many for less CPU. Falls back to the CPU without a usable GPU. Takes effect on the next world load."
    )]
    public bool GpuTrace
    {
        get => gpuTrace;
        set => SetField(ref gpuTrace, value);
    }

    [Slider(
        20f,
        200f,
        10f,
        SliderAttribute.SliderType.Integer,
        description: "Grids and terrain within this distance of the listener form the acoustic geometry",
        unit: "m"
    )]
    public int GeometryRadius
    {
        get => geometryRadius;
        set => SetField(ref geometryRadius, value);
    }

    [Slider(
        0.05f,
        1f,
        0.05f,
        SliderAttribute.SliderType.Float,
        description: "Acoustic loudness of a sound as a fraction of its game max distance: higher carries farther"
    )]
    public float Loudness
    {
        get => loudness;
        set => SetField(ref loudness, value);
    }

    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Doppler effect",
        description: "How much motion shifts the pitch. At 100 % it is real: running past a humming block bends it by a third of a semitone either way. Lower plays every sound earlier than real, echoes keeping their spacing",
        unit: "%"
    )]
    public int Doppler
    {
        get => doppler;
        set => SetField(ref doppler, value);
    }

    [Checkbox(description: "Show the tracer's statistics on the screen")]
    public bool ShowStats
    {
        get => showStats;
        set => SetField(ref showStats, value);
    }

    [Separator("Reflections of each material")]
    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Blocks",
        description: "How much of the sound armor and other blocks reflect, of what metal reflects. At 100 % it is real; lower dampens the echoes and the reverb of ship and station interiors",
        unit: "%"
    )]
    public int MetalReflection
    {
        get => metalReflection;
        set => SetField(ref metalReflection, value);
    }

    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Windows",
        description: "How much of the sound windows reflect, of what glass reflects",
        unit: "%"
    )]
    public int GlassReflection
    {
        get => glassReflection;
        set => SetField(ref glassReflection, value);
    }

    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Doors",
        description: "How much of the sound doors and hangar doors reflect, of what they reflect as built",
        unit: "%"
    )]
    public int DoorReflection
    {
        get => doorReflection;
        set => SetField(ref doorReflection, value);
    }

    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Rock",
        description: "How much of the sound asteroids and planets reflect, of what rock reflects",
        unit: "%"
    )]
    public int RockReflection
    {
        get => rockReflection;
        set => SetField(ref rockReflection, value);
    }

    /// <summary>The reflection slider of a material as a share, 0 to 1.</summary>
    internal float Reflection(AcousticMaterial material) =>
        material switch
        {
            AcousticMaterial.Glass or AcousticMaterial.HeavyGlass => glassReflection,
            AcousticMaterial.Door or AcousticMaterial.HeavyDoor => doorReflection,
            AcousticMaterial.Rock => rockReflection,
            _ => metalReflection,
        } / 100f;

    [Separator("Ear adaptation")]
    [Checkbox(
        label: "Ear adaptation",
        description: "Lower the volume in very loud places and, if Largest boost allows it, raise it in very quiet ones, the way the ear adapts. Off, everything plays at its own level"
    )]
    public bool EarAdaptation
    {
        get => earAdaptation;
        set => SetField(ref earAdaptation, value);
    }

    [Slider(
        0f,
        30f,
        1f,
        SliderAttribute.SliderType.Integer,
        label: "Largest cut",
        description: "How far the ear adaptation may lower a very loud place (above about 80 dB SPL)",
        enabledBy: nameof(EarAdaptation),
        unit: "dB"
    )]
    public int EarMaxCut
    {
        get => earMaxCut;
        set => SetField(ref earMaxCut, value);
    }

    [Slider(
        0f,
        24f,
        1f,
        SliderAttribute.SliderType.Integer,
        label: "Largest boost",
        description: "How far the ear adaptation may raise a very quiet place (below about 50 dB SPL). Above 0 the first sounds after a silence play louder",
        enabledBy: nameof(EarAdaptation),
        unit: "dB"
    )]
    public int EarMaxBoost
    {
        get => earMaxBoost;
        set => SetField(ref earMaxBoost, value);
    }

    [Separator("Volume of each kind of sound")]
    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Thrusters",
        description: "Thrusters and a ship's own sounds: engine, wind, jump drive",
        unit: "%"
    )]
    public int ThrusterVolume
    {
        get => thrusterVolume;
        set => SetField(ref thrusterVolume, value);
    }

    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Weapons",
        description: "Guns, turrets, missile launchers, hand weapons, missiles and shots in flight",
        unit: "%"
    )]
    public int WeaponVolume
    {
        get => weaponVolume;
        set => SetField(ref weaponVolume, value);
    }

    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Tools",
        description: "Drills, grinders and welders, held or on ships",
        unit: "%"
    )]
    public int ToolVolume
    {
        get => toolVolume;
        set => SetField(ref toolVolume, value);
    }

    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Blocks",
        description: "Machinery, doors, rotors, pistons, timers and every other block",
        unit: "%"
    )]
    public int BlockVolume
    {
        get => blockVolume;
        set => SetField(ref blockVolume, value);
    }

    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Sound blocks",
        description: "Sound blocks and jukeboxes",
        unit: "%"
    )]
    public int SoundBlockVolume
    {
        get => soundBlockVolume;
        set => SetField(ref soundBlockVolume, value);
    }

    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Characters",
        description: "Footsteps, jetpacks, suits and voices of other characters, and your own jetpack and suit in third person",
        unit: "%"
    )]
    public int CharacterVolume
    {
        get => characterVolume;
        set => SetField(ref characterVolume, value);
    }

    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Your footsteps",
        description: "Your own footsteps and magnetic boots",
        unit: "%"
    )]
    public int YourFootstepVolume
    {
        get => yourFootstepVolume;
        set => SetField(ref yourFootstepVolume, value);
    }

    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Impacts",
        description: "Collisions, explosions, meteors and every other sound not covered above",
        unit: "%"
    )]
    public int ImpactVolume
    {
        get => impactVolume;
        set => SetField(ref impactVolume, value);
    }

    [Slider(
        0f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        label: "Interface",
        description: "Clicks, screens and dialogs (terminal, inventory, ATM), HUD beeps and voice warnings, which the game plays itself",
        unit: "%"
    )]
    public int InterfaceVolume
    {
        get => interfaceVolume;
        set => SetField(ref interfaceVolume, value);
    }

    /// <summary>The volume slider of a group as a gain, 0 to 1.</summary>
    public float Volume(SoundGroup group) =>
        group switch
        {
            SoundGroup.Thrusters => thrusterVolume,
            SoundGroup.Weapons => weaponVolume,
            SoundGroup.Tools => toolVolume,
            SoundGroup.Blocks => blockVolume,
            SoundGroup.SoundBlocks => soundBlockVolume,
            SoundGroup.Characters => characterVolume,
            SoundGroup.YourFootsteps => yourFootstepVolume,
            _ => impactVolume,
        } / 100f;

    #endregion

    #region Property change notification boilerplate

    public static readonly Config Default = new Config();
    public static readonly Config Current = ConfigStorage.Load();

    public event PropertyChangedEventHandler PropertyChanged;

    protected virtual void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    #endregion
}
