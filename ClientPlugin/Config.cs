using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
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
    private TraceQuality quality = TraceQuality.Medium;
    private int tickRate = 20;
    private int geometryRadius = 60;
    private float loudness = 0.25f;
    private bool showStats;

    #endregion

    #region User interface

    public readonly string Title = "Raytraced Audio";

    [Separator("Sound propagation")]
    [Checkbox(
        description: "Render 3D game sounds with path-traced binaural propagation. Takes effect on the next world load."
    )]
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

    [Checkbox(description: "Show the tracer's statistics on the screen")]
    public bool ShowStats
    {
        get => showStats;
        set => SetField(ref showStats, value);
    }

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
