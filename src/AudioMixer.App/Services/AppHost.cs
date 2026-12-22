using AudioMixer.Core.Audio;
using AudioMixer.Core.Config;
using AudioMixer.Core.Diagnostics;
using AudioMixer.Core.Engine;
using AudioMixer.Core.Engine.Hosting;
using AudioMixer.Core.Headset;
using AudioMixer.Core.Routing;
using AudioMixer.Core.Sonar;

namespace AudioMixer.App.Services;

/// <summary>
/// Owns the engine for the lifetime of the app: device enumeration, the base station link, the Sonar engine
/// and the router. The router only runs once Sonar's own app is out of the way, otherwise the two would
/// fight over routing and the microphone.
/// </summary>
public sealed class AppHost : IDisposable
{
    public AudioEndpoints Endpoints { get; } = new();
    public NovaProWireless Headset { get; } = new();
    public SonarEngine? Sonar { get; }
    public string? SonarError { get; }
    public AppConfig Config { get; private set; }
    public Router? Router { get; private set; }

    /// <summary>AudioMixer's own engine while it's the one playing the channels (<see cref="EngineKind.AudioMixer"/>).</summary>
    public IAudioEngine? Engine { get; private set; }

    /// <summary>Where channel volume, mute, sound and ChatMix go: our engine while it runs, otherwise Sonar.</summary>
    public IChannelControl? Channels { get; private set; }

    /// <summary>True while our engine, not Sonar's APO, plays the channels.</summary>
    public bool UsingOwnEngine => Engine is not null;

    /// <summary>Which channel each app plays on; null if this Windows doesn't offer per-app output.</summary>
    public AppRouting? Apps { get; }

    readonly AppOutputPolicy? _appOutputs;
    readonly Timer _saveSoon;

    /// <summary>Raised when the router starts or stops (e.g. after taking over from GG).</summary>
    public event EventHandler? ActiveChanged;

    public bool IsActive => Router is not null;

    public AppHost()
    {
        Config = AppConfig.Load();
        Sonar = SonarEngine.TryCreate(out var error);
        SonarError = error;
        if (Sonar is not null)
        {
            // A crash or reboot while our engine had the channels: give them back to Sonar before anything else.
            StopStrayEngines();
            EngineLease.RecoverStale(EngineLease.DefaultPath, Sonar);
        }
        Channels = Sonar;
        _appOutputs = AppOutputPolicy.TryCreate(out var appError);
        if (_appOutputs is null)
            Log.Warn(appError ?? "Per-app routing isn't available");
        else
            Apps = new AppRouting(Endpoints, _appOutputs);
        _saveSoon = new Timer(_ => SaveConfigQuietly());
        Headset.ConnectedChanged += (_, connected) =>
        {
            if (connected && IsActive)
                EnableBaseStationSoftwareMode(true);
        };
        Headset.TryConnect();
    }

    /// <summary>Starts managing audio, unless Sonar's app is still running (then <see cref="TakeOverFromGG"/> first).</summary>
    public bool TryActivate()
    {
        if (IsActive)
            return true;
        if (SteelSeriesGG.IsSonarRunning)
            return false;
        StartRouter();
        EnableBaseStationSoftwareMode(true);
        Router.Evaluate();
        ActiveChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    void StartRouter()
    {
        if (Config.Engine == EngineKind.AudioMixer && Sonar is not null)
        {
            // Its own process, restarted if it dies; Sonar plays the channels while it's down.
            var engine = new EngineSupervisor(new ProcessEngineLauncher(ProcessEngineLauncher.DefaultExePath, EngineLease.DefaultPath));
            engine.Start();
            Engine = engine;
            Channels = new EngineChannelControl(Engine, Sonar, () => Config, () => _saveSoon.Change(800, Timeout.Infinite));
        }
        Router = new Router(Endpoints, Headset, Sonar, Config, Engine, Channels, EngineLease.DefaultPath);
    }

    void StopRouter()
    {
        Router?.Dispose(); // gives the channels back to Sonar before the engine stops
        Router = null;
        Engine?.Dispose();
        Engine = null;
        Channels = Sonar;
    }

    /// <summary>Switches between Sonar's APO and our own engine. Audio carries on through the switch.</summary>
    public void SetEngine(EngineKind kind)
    {
        if (Config.Engine == kind)
            return;
        var config = Config.Clone();
        config.Channels = Config.Channels;
        config.Engine = kind;
        Config = config;
        SaveConfigQuietly();
        if (!IsActive)
            return;
        StopRouter();
        StartRouter();
        Router!.Evaluate();
        ActiveChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Last resort when AudioMixer is about to die: hands the channels back to Sonar so sound keeps playing without us.
    /// </summary>
    public void HandBackOnCrash()
    {
        try { StopRouter(); }
        catch (Exception e) { Log.Error("Couldn't hand the channels back to Sonar", e); }
    }

    /// <summary>Engines left running by an earlier copy of the app that died: they'd be playing channels nobody controls.</summary>
    static void StopStrayEngines()
    {
        foreach (var process in System.Diagnostics.Process.GetProcessesByName(System.IO.Path.GetFileNameWithoutExtension(ProcessEngineLauncher.ExeName)))
        {
            using (process)
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, ProcessEngineLauncher.DefaultExePath, StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Warn($"Stopping an audio engine left over from before (process {process.Id})");
                        process.Kill();
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } // gone, or not ours
            }
        }
    }

    void SaveConfigQuietly()
    {
        try { Config.Save(); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { Log.Warn("Couldn't save the settings", e); }
    }

    /// <summary>Stops GG/Sonar (and optionally its autostart) and starts our router.</summary>
    public void TakeOverFromGG(bool disableAutostart)
    {
        SteelSeriesGG.Stop();
        if (disableAutostart)
            SteelSeriesGG.DisableAutostart();
        TryActivate();
    }

    public void SaveConfig(AppConfig config)
    {
        Config = config;
        config.Save();
        Router?.UpdateConfig(config);
    }

    /// <summary>
    /// The dial only reports ChatMix to the PC while the base station is in software (Sonar) mode;
    /// SteelSeries' engine toggles the same two flags when Sonar starts and stops.
    /// </summary>
    void EnableBaseStationSoftwareMode(bool enabled)
    {
        if (!Headset.IsConnected)
            return;
        try
        {
            Headset.SetSonarPresent(enabled);
            Headset.SetSoftwareChatMix(enabled && Config.ChatMixEnabled);
        }
        catch (Exception e)
        {
            Log.Warn("Couldn't tell the base station about ChatMix", e);
            // Not fatal: routing still works, only the dial won't report ChatMix.
        }
    }

    public void Dispose()
    {
        if (IsActive)
            EnableBaseStationSoftwareMode(false);
        StopRouter();
        _saveSoon.Dispose();
        Sonar?.Dispose();
        Headset.Dispose();
        _appOutputs?.Dispose();
        Endpoints.Dispose();
    }
}
