using System;
using System.Collections.Generic;
using System.Reflection;
using ClientPlugin.Audio;
using ClientPlugin.Settings;
using ClientPlugin.Settings.Layouts;
using HarmonyLib;
using Sandbox.Game.World;
using Sandbox.Graphics.GUI;
using VRage.Plugins;
using VRage.Utils;

// Define assembly version when compiled by Pulsar
#if !LOCAL_BUILD
[assembly: AssemblyVersion("0.2.0.0")]
[assembly: AssemblyFileVersion("0.2.0.0")]

#endif
namespace ClientPlugin;

// ReSharper disable once UnusedType.Global
public class Plugin : IPlugin
{
    public const string Name = "RaytracedAudio";
    public static Plugin Instance { get; private set; }
    private SettingsGenerator settingsGenerator;

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining
    )]
    public void Init(object gameInstance)
    {
        Instance = this;
        Instance.settingsGenerator = new SettingsGenerator();

        var harmony = new Harmony(Name);
        harmony.PatchAll(Assembly.GetExecutingAssembly());
    }

    public void Dispose()
    {
        // IMPORTANT: Do NOT call harmony.UnpatchAll() here! It may break other plugins.
        Session.Current?.Dispose();
        Instance = null;
    }

    private bool startFailed;

    public void Update()
    {
        var inWorld =
            MySession.Static != null
            && MySession.Static.Ready
            && !Sandbox.Engine.Platform.Game.IsDedicated;
        var session = Audio.Session.Current;
        if (!inWorld || !Config.Current.Enabled)
        {
            session?.Dispose();
            startFailed = false;
            return;
        }

        if (session == null)
        {
            if (startFailed)
                return;
            startFailed = !Audio.Session.Start();
            return;
        }

        try
        {
            session.Update();
        }
        catch (Exception e)
        {
            MyLog.Default.WriteLine($"{Name}: disabled after an error: {e}");
            session.Dispose();
            startFailed = true;
        }
    }

    // ReSharper disable once UnusedMember.Global
    public void OpenConfigDialog()
    {
        Instance.settingsGenerator.SetLayout<Simple>();
        MyGuiSandbox.AddScreen(Instance.settingsGenerator.Dialog);
    }

    // ReSharper disable once UnusedMember.Global
    public void LoadAssets(string folder)
    {
        Native.AssetFolder = folder;
    }

    // ReSharper disable once UnusedMember.Global
    public void LoadAssets(IReadOnlyDictionary<string, string> assets)
    {
        if (assets.TryGetValue(Native.AssetName, out var file))
            Native.AssetFile = file;
    }
}
