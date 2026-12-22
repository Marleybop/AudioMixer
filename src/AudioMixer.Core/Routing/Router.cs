using AudioMixer.Core.Audio;
using AudioMixer.Core.Config;
using AudioMixer.Core.Diagnostics;
using AudioMixer.Core.Engine;
using AudioMixer.Core.Engine.Hosting;
using AudioMixer.Core.Headset;
using AudioMixer.Core.Sonar;

namespace AudioMixer.Core.Routing;

/// <summary>What the router decided and applied on its last pass.</summary>
public sealed record RouteState(
    AudioEndpoint? Output,
    AudioEndpoint? Input,
    bool SonarActive,
    bool MicBridgeRunning,
    HeadsetStatus? Headset,
    IReadOnlyList<string> Problems)
{
    /// <summary>Where each playback channel actually goes (differs from <see cref="Output"/> when a channel has its own device).</summary>
    public IReadOnlyDictionary<Channel, AudioEndpoint?> ChannelOutputs { get; init; } = new Dictionary<Channel, AudioEndpoint?>();
}

/// <summary>
/// Decides which physical output and microphone to use from the user's priority lists and live device state
/// (including whether the wireless headset is actually switched on), then applies it: routes every Sonar
/// channel to that output, bridges the mic into the virtual mic, keeps blocked devices disabled and keeps
/// Windows' defaults where they belong. Without Sonar it falls back to switching Windows' defaults directly.
/// </summary>
public sealed class Router : IDisposable
{
    static readonly Channel[] RenderChannels = [Channel.Game, Channel.Chat, Channel.Media, Channel.Aux];

    readonly AudioEndpoints _endpoints;
    readonly NovaProWireless? _headset;
    readonly SonarEngine? _sonar;
    readonly IAudioEngine? _engine;
    readonly IChannelControl? _control;
    readonly string? _leasePath;
    readonly object _lock = new();
    readonly Timer _evaluateTimer;
    AppConfig _config;
    MicBridge? _micBridge;
    readonly Dictionary<Channel, string?> _appliedOutputs = new();
    volatile bool _disposed;

    public RouteState State { get; private set; } = new(null, null, false, false, null, []);

    /// <summary>Echo cancelling on the mic needs to know what each channel plays on (as Sonar does).</summary>
    static ApoSetting AecDeviceSetting(Channel channel) => channel switch
    {
        Channel.Game => ApoSetting.AECGameDeviceId,
        Channel.Chat => ApoSetting.AECChatRenderDeviceId,
        Channel.Media => ApoSetting.AECMediaDeviceId,
        _ => ApoSetting.AECAuxDeviceId,
    };

    public event EventHandler<RouteState>? StateChanged;

    /// <param name="engine">
    /// AudioMixer's own engine, to play the channels instead of Sonar's APO; null = Sonar does it. While it's unavailable
    /// (being restarted), Sonar plays them.
    /// </param>
    /// <param name="control">Where volume, sound and ChatMix go (Sonar, or the engine's control).</param>
    /// <param name="leasePath">Where to record what to give back to Sonar while the engine has the channels (<see cref="EngineLease"/>).</param>
    public Router(AudioEndpoints endpoints, NovaProWireless? headset, SonarEngine? sonar, AppConfig config,
        IAudioEngine? engine = null, IChannelControl? control = null, string? leasePath = null)
    {
        _endpoints = endpoints;
        _headset = headset;
        _sonar = sonar;
        _engine = engine;
        _control = control ?? sonar;
        _leasePath = leasePath;
        _config = config;
        _evaluateTimer = new Timer(_ => Evaluate());
        if (_engine is not null)
        {
            _engine.Faulted += OnEngineFaulted;
            _engine.AvailabilityChanged += OnEngineAvailabilityChanged;
        }

        // Never evaluate on the notifying thread: Windows audio notifications must return immediately
        // and must not call back into the audio stack, so every trigger just schedules a pass.
        _endpoints.Changed += (_, _) => RequestEvaluate();
        _endpoints.DefaultChanged += (_, _) => RequestEvaluate(); // something else changed a default: re-assert ours
        if (_headset is not null)
        {
            _headset.StatusChanged += (_, _) => RequestEvaluate();
            _headset.ConnectedChanged += (_, _) => RequestEvaluate();
            _headset.ChatMixChanged += OnChatMix;
        }
    }

    public void UpdateConfig(AppConfig config)
    {
        lock (_lock)
            _config = config;
        RequestEvaluate();
    }

    /// <summary>Schedules an evaluation shortly on a timer thread (coalesces bursts of events).</summary>
    public void RequestEvaluate() => Schedule(TimeSpan.FromMilliseconds(100));

    void OnEngineFaulted(object? sender, EventArgs e) => RequestEvaluate(); // a device went away: rebuild what's left

    // Lost or back: move the channels at once, not after the usual pause for bursts of device events.
    void OnEngineAvailabilityChanged(object? sender, EventArgs e) => Schedule(TimeSpan.Zero);

    /// <summary>Never throws: events can still arrive while (or after) the router is disposed.</summary>
    void Schedule(TimeSpan after)
    {
        if (_disposed)
            return;
        try { _evaluateTimer.Change(after, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Re-reads device state and applies the routing. Cheap and idempotent; called on every change.</summary>
    public void Evaluate()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            var problems = new List<string>();
            var all = _endpoints.GetAll();
            var headset = _headset?.Status;

            EnforceBlocklist(all, problems);
            if (_sonar is not null && EnableSonarEndpoints(all, problems))
                all = _endpoints.GetAll();

            var output = FirstAvailable(_config.OutputPriority, all, EndpointFlow.Output, headset);
            var input = Pinned(Channel.Mic, all, EndpointFlow.Input, headset)
                ?? FirstAvailable(_config.InputPriority, all, EndpointFlow.Input, headset);
            if (output is null && _config.OutputPriority.Count > 0)
                problems.Add("None of the preferred outputs is available.");

            var channelOutputs = RenderChannels.ToDictionary(c => c, c => Pinned(c, all, EndpointFlow.Output, headset) ?? output);
            var sonarActive = _sonar is not null && SonarEndpoint(all, Channel.Game, EndpointFlow.Output) is not null;
            if (sonarActive)
            {
                // The lease comes first: without it on disk, a crash would leave the channels going nowhere.
                // The engine takes only the channels it can capture (Media and Aux are off in Windows while they're not in
                // the mixer): every channel taken from Sonar is one more to give back, and each change costs Sonar tens of ms.
                // Channels it still holds from before stay in the lease until they've been given back.
                var taken = channelOutputs.Where(kv => SonarEndpoint(all, kv.Key, EndpointFlow.Output) is not null)
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
                var leased = channelOutputs.Where(kv => taken.ContainsKey(kv.Key) || (_engineMode && _appliedOutputs.ContainsKey(kv.Key)))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
                if (_engine is { IsAvailable: true } && WriteLease(leased, problems))
                {
                    EnterEngineMode();
                    ApplyEngineRouting(taken, input, all, problems);
                    GiveBackDropped(taken, channelOutputs, problems);
                }
                else
                {
                    if (_engineMode)
                        HandBackToSonar();
                    if (_engine is { IsAvailable: false })
                        problems.Add("AudioMixer's audio engine isn't running: Sonar is playing the channels meanwhile.");
                    ApplySonarRouting(channelOutputs, problems);
                    ApplyMicBridge(input, all, problems);
                    SettleOwedHandBack(problems);
                }
            }
            if (_config.ManageWindowsDefaults)
                ApplyWindowsDefaults(all, output, input, sonarActive, problems);

            SetState(new RouteState(output, input, sonarActive, _micBridge is not null || _engineMic, headset, problems) { ChannelOutputs = channelOutputs });
        }
    }

    AudioEndpoint? FirstAvailable(List<DeviceRef> priority, IReadOnlyList<AudioEndpoint> all, EndpointFlow flow, HeadsetStatus? headset)
    {
        foreach (var wanted in priority)
        {
            var endpoint = DeviceMatch.Find(wanted, all, flow);
            if (endpoint is null || endpoint.State != EndpointState.Active || IsBlocked(endpoint))
                continue;
            // The base station stays plugged in when the headset is off; only use it while the headset is on.
            if (endpoint.IsNovaProWireless && headset is not null && !headset.IsHeadsetOn)
                continue;
            return endpoint;
        }
        return null;
    }

    /// <summary>The device a channel is pinned to, if it has one and it can be used right now.</summary>
    AudioEndpoint? Pinned(Channel channel, IReadOnlyList<AudioEndpoint> all, EndpointFlow flow, HeadsetStatus? headset) =>
        _config.Channels.TryGetValue(channel, out var c) && c.Device is { } device
            ? FirstAvailable([device], all, flow, headset)
            : null;

    bool IsBlocked(AudioEndpoint endpoint) => _config.Blocked.Any(b => b.Id == endpoint.Id);

    void EnforceBlocklist(IReadOnlyList<AudioEndpoint> all, List<string> problems)
    {
        foreach (var endpoint in all.Where(e => e.State == EndpointState.Active && IsBlocked(e)))
        {
            try
            {
                PolicyConfig.SetEnabled(endpoint.Id, false);
            }
            catch (Exception e)
            {
                problems.Add($"Couldn't disable blocked device {endpoint.DisplayName}: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Turns Sonar's devices back on in Windows if something turned them off: GG disables them all when it's quit
    /// from its tray icon (killing it leaves them alone), which would leave nothing to route through. Media and Aux
    /// only while they're in the mixer, since removing them from the mixer turns them off on purpose.
    /// True if anything was turned on.
    /// </summary>
    bool EnableSonarEndpoints(IReadOnlyList<AudioEndpoint> all, List<string> problems)
    {
        var enabled = false;
        foreach (var endpoint in all.Where(e => e.State == EndpointState.Disabled && e.SonarChannel is { } c && !IsBlocked(e)
                                                && (c is Channel.Game or Channel.Chat or Channel.Mic || _config.MixerChannels.Contains(c))))
        {
            try
            {
                PolicyConfig.SetEnabled(endpoint.Id, true);
                enabled = true;
            }
            catch (Exception e)
            {
                problems.Add($"Couldn't turn on {endpoint.DisplayName}: {e.Message}");
            }
        }
        return enabled;
    }

    static AudioEndpoint? SonarEndpoint(IReadOnlyList<AudioEndpoint> all, Channel channel, EndpointFlow flow) =>
        all.FirstOrDefault(e => e.SonarChannel == channel && e.Flow == flow && e.State == EndpointState.Active);

    void ApplySonarRouting(Dictionary<Channel, AudioEndpoint?> outputs, List<string> problems)
    {
        foreach (var (channel, output) in outputs)
        {
            if (_appliedOutputs.TryGetValue(channel, out var applied) && applied == output?.Id)
                continue;
            try
            {
                _sonar!.SetOutputDevice(channel, output?.Id);
                _sonar.SetString(Channel.Mic, AecDeviceSetting(channel), output?.Id ?? "");
                _appliedOutputs[channel] = output?.Id;
            }
            catch (Exception e)
            {
                problems.Add($"Couldn't route {channel}: {e.Message}");
                _appliedOutputs.Remove(channel);
            }
        }
    }

    void ApplyMicBridge(AudioEndpoint? input, IReadOnlyList<AudioEndpoint> all, List<string> problems)
    {
        var target = SonarEndpoint(all, Channel.Mic, EndpointFlow.Output);
        if (_micBridge is not null && (_micBridge.SourceId != input?.Id || _micBridge.TargetId != target?.Id))
        {
            _micBridge.Dispose();
            _micBridge = null;
        }
        if (_micBridge is not null || input is null || target is null)
            return;
        try
        {
            var bridge = new MicBridge(_endpoints, input.Id, target.Id);
            bridge.Stopped += (_, _) => OnMicBridgeStopped(bridge);
            bridge.Start();
            _micBridge = bridge;
        }
        catch (Exception e)
        {
            problems.Add($"Couldn't start the microphone: {e.Message}");
            _evaluateTimer.Change(TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
        }
    }

    void OnMicBridgeStopped(MicBridge bridge)
    {
        lock (_lock)
        {
            if (_micBridge != bridge)
                return;
            _micBridge.Dispose();
            _micBridge = null;
        }
        // Device glitch or format change: rebuild shortly.
        _evaluateTimer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
    }

    void ApplyWindowsDefaults(IReadOnlyList<AudioEndpoint> all, AudioEndpoint? output, AudioEndpoint? input, bool sonarActive, List<string> problems)
    {
        string? playback, communications, recording;
        if (sonarActive)
        {
            playback = SonarEndpoint(all, _config.DefaultPlaybackChannel, EndpointFlow.Output)?.Id;
            communications = SonarEndpoint(all, Channel.Chat, EndpointFlow.Output)?.Id;
            recording = SonarEndpoint(all, Channel.Mic, EndpointFlow.Input)?.Id;
        }
        else
        {
            playback = communications = output?.Id;
            recording = input?.Id;
        }
        TrySetDefault(EndpointFlow.Output, DeviceRole.Console, playback, problems);
        TrySetDefault(EndpointFlow.Output, DeviceRole.Multimedia, playback, problems);
        TrySetDefault(EndpointFlow.Output, DeviceRole.Communications, communications, problems);
        foreach (var role in Enum.GetValues<DeviceRole>())
            TrySetDefault(EndpointFlow.Input, role, recording, problems);
    }

    void TrySetDefault(EndpointFlow flow, DeviceRole role, string? deviceId, List<string> problems)
    {
        if (deviceId is null || _endpoints.GetDefaultId(flow, role) == deviceId)
            return;
        try
        {
            PolicyConfig.SetDefault(deviceId, role);
        }
        catch (Exception e)
        {
            problems.Add($"Couldn't set the default {flow.ToString().ToLowerInvariant()} device: {e.Message}");
        }
    }

    /// <summary>
    /// Our engine plays the channels: the engine captures each channel's device and plays it on its output, then Sonar's APO
    /// stops sending them anywhere (it still tells the mic's echo cancelling where each channel plays). In that order, so
    /// a takeover overlaps for a moment instead of going silent while the engine opens its devices. The lease is already on
    /// disk (<see cref="Evaluate"/> writes it first), so from here on a crash can always be undone.
    /// </summary>
    void ApplyEngineRouting(Dictionary<Channel, AudioEndpoint?> outputs, AudioEndpoint? mic, IReadOnlyList<AudioEndpoint> all,
        List<string> problems)
    {
        var routes = new List<ChannelRoute>();
        foreach (var (channel, output) in outputs)
        {
            // Media and Aux are off in Windows while they're not in the mixer: nothing to capture.
            if (SonarEndpoint(all, channel, EndpointFlow.Output) is { } source)
                routes.Add(new ChannelRoute(channel, source.Id, output?.Id));
        }
        // The mic: the engine runs the voice chain and plays it into the virtual mic, so Sonar's own mic processing goes off.
        var virtualMic = mic is null ? null : SonarEndpoint(all, Channel.Mic, EndpointFlow.Output);
        if (mic is not null && virtualMic is not null)
            routes.Add(new ChannelRoute(Channel.Mic, mic.Id, virtualMic.Id) { EchoReferenceId = outputs.GetValueOrDefault(Channel.Chat)?.Id });
        problems.AddRange(_engine!.Apply(routes));
        _lastEngineRoutes = routes;

        var stillOnSonar = new HashSet<Channel>();
        foreach (var (channel, output) in outputs)
        {
            if (_appliedOutputs.TryGetValue(channel, out var applied) && applied == output?.Id)
                continue;
            try
            {
                _sonar!.SetOutputDevice(channel, null);
            }
            catch (Exception e)
            {
                problems.Add($"Couldn't take {channel} over from Sonar: {e.Message}");
                _appliedOutputs.Remove(channel);
                stillOnSonar.Add(channel);
                continue;
            }
            _appliedOutputs[channel] = output?.Id;
            // This only tells the mic's echo cancelling where the channel plays: failing it doesn't change who plays it.
            try { _sonar.SetString(Channel.Mic, AecDeviceSetting(channel), output?.Id ?? ""); }
            catch (Exception e) { problems.Add($"Couldn't tell the mic's echo cancelling where {channel} plays: {e.Message}"); }
        }
        _engineMic = mic is not null && virtualMic is not null && TakeMicFromSonar(problems);
        if (mic is not null && virtualMic is not null && !_engineMic)
            stillOnSonar.Add(Channel.Mic);
        // Whatever Sonar wouldn't let go of would play twice: leave it to Sonar alone, and try again shortly.
        if (stillOnSonar.Count > 0)
        {
            problems.AddRange(_engine.Apply(routes.Where(r => !stillOnSonar.Contains(r.Channel))));
            Schedule(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>
    /// Channels the engine took but can't capture any more (removed from the mixer): Sonar gets them back. They leave the
    /// lease on the next pass, once they're no longer held.
    /// </summary>
    void GiveBackDropped(Dictionary<Channel, AudioEndpoint?> taken, Dictionary<Channel, AudioEndpoint?> outputs, List<string> problems)
    {
        foreach (var channel in _appliedOutputs.Keys.Where(c => !taken.ContainsKey(c)).ToList())
        {
            try
            {
                _sonar!.SetOutputDevice(channel, outputs.GetValueOrDefault(channel)?.Id);
                _appliedOutputs.Remove(channel);
            }
            catch (Exception e)
            {
                problems.Add($"Couldn't give {channel} back to Sonar: {e.Message}");
                Schedule(TimeSpan.FromSeconds(3));
            }
        }
    }

    bool? _sonarMicWasOn;
    bool _engineMic;

    /// <summary>True while our engine, not Sonar, has the channels (and the lease is held).</summary>
    bool _engineMode;

    /// <summary>What Sonar refused to take back on the last hand-back; retried on every pass until it goes.</summary>
    EngineLease? _owed;

    /// <summary>Turns Sonar's own mic processing off, recording first how it was. False if the engine mustn't play the mic.</summary>
    bool TakeMicFromSonar(List<string> problems)
    {
        if (_sonarMicWasOn is not null)
            return true;
        bool wasOn;
        try { wasOn = _sonar!.GetBool(Channel.Mic, ApoSetting.CaptureState); }
        catch (Exception e)
        {
            problems.Add($"Couldn't take the mic over from Sonar: {e.Message}");
            return false;
        }
        _sonarMicWasOn = wasOn;
        if (!WriteLease(_leaseOutputs ?? [], problems))
        {
            _sonarMicWasOn = null;
            return false;
        }
        try
        {
            _sonar.SetBool(Channel.Mic, ApoSetting.CaptureState, false);
            return true;
        }
        catch (Exception e)
        {
            problems.Add($"Couldn't take the mic over from Sonar: {e.Message}");
            _sonarMicWasOn = null; // nothing changed; the lease restoring it to how it was is harmless
            return false;
        }
    }

    /// <summary>Starting to play the channels on our engine: Sonar-mode state doesn't carry over.</summary>
    void EnterEngineMode()
    {
        if (_engineMode)
            return;
        _engineMode = true;
        _appliedOutputs.Clear();
        _owed = null; // the engine is taking those channels anyway
        _micBridge?.Dispose(); // the engine plays the mic into the virtual mic itself
        _micBridge = null;
    }

    /// <summary>
    /// Gives the channels back to Sonar's APO on the devices they were playing on, then stops the engine's routes (if the
    /// engine is still there to stop: when it died, there's nothing left to stop). Whatever Sonar refuses stays in the lease
    /// and in <see cref="_owed"/>, and the engine keeps playing it meanwhile if it can.
    /// </summary>
    void HandBackToSonar()
    {
        var lease = new EngineLease
        {
            Outputs = _leaseOutputs ?? State.ChannelOutputs.ToDictionary(kv => kv.Key, kv => kv.Value?.Id),
            SonarMicWasOn = _sonarMicWasOn,
        };
        _engineMode = false;
        _engineMic = false;
        _leaseOutputs = null;
        _leaseWritten = null;
        Settle(lease);
    }

    /// <summary>Retries what Sonar refused last time, as long as the channels are meant to be on Sonar.</summary>
    void SettleOwedHandBack(List<string> problems)
    {
        if (_owed is null)
            return;
        Settle(_owed);
        if (_owed is not null)
            problems.Add($"Sonar hasn't taken back {string.Join(", ", _owed.Outputs.Keys)}{(_owed.SonarMicWasOn is null ? "" : " and the mic")} yet; trying again.");
    }

    void Settle(EngineLease lease)
    {
        var owed = _leasePath is null ? lease.HandBack(_sonar!) : EngineLease.HandBackAndSettle(lease, _leasePath, _sonar!);
        foreach (var (channel, output) in lease.Outputs)
        {
            if (owed is null || !owed.Outputs.ContainsKey(channel))
                _appliedOutputs[channel] = output; // only what really went back; the rest is retried
            else
                _appliedOutputs.Remove(channel);
        }
        _sonarMicWasOn = owed?.SonarMicWasOn;
        _owed = owed;
        if (_engine is { IsAvailable: true })
        {
            // Keep playing on the engine only what Sonar hasn't taken, so nothing goes silent.
            var keep = owed is null ? [] : _lastEngineRoutes.Where(r =>
                owed.Outputs.ContainsKey(r.Channel) || (r.Channel == Channel.Mic && owed.SonarMicWasOn is not null)).ToList();
            try { _engine.Apply(keep); }
            catch (Exception e) { Log.Warn("Couldn't stop the audio engine cleanly", e); }
        }
        if (owed is not null)
            Schedule(TimeSpan.FromSeconds(3));
    }

    List<ChannelRoute> _lastEngineRoutes = [];
    Dictionary<Channel, string?>? _leaseOutputs;
    string? _leaseWritten;

    /// <summary>
    /// Records what to give back to Sonar (only when that changed, so routine passes don't touch the disk). False if it
    /// couldn't be written: then the engine mustn't take anything more from Sonar.
    /// </summary>
    bool WriteLease(Dictionary<Channel, AudioEndpoint?> outputs, List<string> problems) =>
        WriteLease(outputs.ToDictionary(kv => kv.Key, kv => kv.Value?.Id), problems);

    bool WriteLease(Dictionary<Channel, string?> outputs, List<string> problems)
    {
        if (_leasePath is null)
        {
            _leaseOutputs = outputs;
            return true;
        }
        var text = string.Join(";", outputs.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}")) + $"|{_sonarMicWasOn}";
        if (text == _leaseWritten && File.Exists(_leasePath))
        {
            _leaseOutputs = outputs;
            return true;
        }
        try
        {
            new EngineLease { Outputs = outputs, SonarMicWasOn = _sonarMicWasOn }.Write(_leasePath);
            _leaseWritten = text;
            _leaseOutputs = outputs;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Couldn't write the engine lease", e);
            problems.Add("Couldn't record what to give back to Sonar if AudioMixer stops, so Sonar keeps playing the channels.");
            return false;
        }
    }

    void OnChatMix(object? sender, (int Game, int Chat) dial)
    {
        if (!_config.ChatMixEnabled || _control is null)
            return;
        try
        {
            _control.SetChatMixBalance(SonarEngine.BalanceFromDial(dial.Game, dial.Chat));
        }
        catch (Exception e)
        {
            Log.Warn("Couldn't apply ChatMix", e); // transient; the next dial event retries
        }
    }

    void SetState(RouteState state)
    {
        var changed = state.Output?.Id != State.Output?.Id || state.Input?.Id != State.Input?.Id
            || state.SonarActive != State.SonarActive || state.MicBridgeRunning != State.MicBridgeRunning
            || state.Headset != State.Headset || !state.Problems.SequenceEqual(State.Problems)
            || state.ChannelOutputs.Any(kv => !State.ChannelOutputs.TryGetValue(kv.Key, out var old) || old?.Id != kv.Value?.Id);
        foreach (var problem in state.Problems.Except(State.Problems))
            Log.Warn(problem);
        State = state;
        if (changed)
            StateChanged?.Invoke(this, state);
    }

    public void Dispose()
    {
        if (_engine is not null)
        {
            _engine.Faulted -= OnEngineFaulted;
            _engine.AvailabilityChanged -= OnEngineAvailabilityChanged;
        }
        lock (_lock)
        {
            _disposed = true;
            _evaluateTimer.Dispose();
            _micBridge?.Dispose();
            _micBridge = null;
            // Sonar first, then stop the engine: a moment of both beats a moment of neither.
            if (_engineMode && _sonar is not null)
                HandBackToSonar();
            // Leave no channel attenuated once we stop managing ChatMix (Sonar never resets Media/Aux).
            try { _sonar?.SetChatMixBalance(0); }
            catch (Exception e) { Log.Warn("Couldn't reset ChatMix", e); }
        }
    }
}
