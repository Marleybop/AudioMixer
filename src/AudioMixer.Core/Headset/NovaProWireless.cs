using System.Collections.Concurrent;
using AudioMixer.Core.Diagnostics;
using HidSharp;

namespace AudioMixer.Core.Headset;

/// <summary>
/// Live connection to an Arctis Nova Pro Wireless base station. Opens the command interface (MI_04 Col01)
/// and the sync interface (MI_04 Col02), answers queries, raises events for state the base station pushes,
/// and reconnects automatically when the base station is unplugged and plugged back in.
/// Shared HID access: works alongside other software that has the device open.
/// </summary>
public sealed class NovaProWireless : IDisposable
{
    static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(1);
    static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    static readonly TimeSpan MinCommandGap = TimeSpan.FromMilliseconds(50); // the device can't take commands faster

    readonly object _writeLock = new();
    // Replies waited for, by command. Guarded by its own lock so a waiter can never be added to a list that a reply has
    // just taken away (it would then time out with the answer already in hand).
    readonly Dictionary<byte, List<TaskCompletionSource<byte[]>>> _pending = new();
    // Every write goes through one queue and one thread: writes stay in order and keep the gap the device needs, and no
    // caller (the UI thread included) ever waits on that gap.
    readonly BlockingCollection<Write> _writes = new();
    readonly CancellationTokenSource _cts = new();
    HidStream? _command;
    HidStream? _sync;
    DateTime _lastWrite;
    HeadsetStatus? _status;

    public event EventHandler<bool>? ConnectedChanged;
    public event EventHandler<HeadsetStatus>? StatusChanged;
    /// <summary>The ChatMix dial moved: (game level, chat level), 0–100, one of them is 100.</summary>
    public event EventHandler<(int Game, int Chat)>? ChatMixChanged;
    /// <summary>The base station volume dial moved (0–56).</summary>
    public event EventHandler<int>? VolumeChanged;
    /// <summary>A setting was changed on the base station itself (the command byte of the setting).</summary>
    public event EventHandler<byte>? SettingsChanged;
    /// <summary>Any report from the device (for diagnostics).</summary>
    public event EventHandler<byte[]>? ReportReceived;

    public bool IsConnected => _command is not null;
    public HeadsetStatus? Status => _status;

    public NovaProWireless()
    {
        new Thread(WriteLoop) { IsBackground = true, Name = "NovaPro HID writer" }.Start();
        DeviceList.Local.Changed += (_, _) => TryConnect();
        _ = Task.Run(PollLoop);
    }

    /// <summary>Connects if a base station is present. Safe to call repeatedly.</summary>
    public void TryConnect()
    {
        lock (_writeLock)
        {
            if (_command is not null)
                return;
            var devices = DeviceList.Local.GetHidDevices(NovaProProtocol.VendorId, NovaProProtocol.ProductId).ToList();
            var command = devices.FirstOrDefault(d => d.DevicePath.Contains("mi_04&col01", StringComparison.OrdinalIgnoreCase));
            var sync = devices.FirstOrDefault(d => d.DevicePath.Contains("mi_04&col02", StringComparison.OrdinalIgnoreCase));
            if (command is null || !command.TryOpen(out var commandStream))
                return;
            commandStream.ReadTimeout = Timeout.Infinite;
            _command = commandStream;
            StartReader(commandStream);
            if (sync is not null && sync.TryOpen(out var syncStream))
            {
                syncStream.ReadTimeout = Timeout.Infinite;
                _sync = syncStream;
                StartReader(syncStream);
            }
        }
        ConnectedChanged?.Invoke(this, true);
        _ = Task.Run(RefreshStatus);
    }

    void StartReader(HidStream stream)
    {
        var thread = new Thread(() => ReadLoop(stream)) { IsBackground = true, Name = "NovaPro HID reader" };
        thread.Start();
    }

    void ReadLoop(HidStream stream)
    {
        var buffer = new byte[stream.Device.GetMaxInputReportLength()];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var n = stream.Read(buffer, 0, buffer.Length);
                if (n >= 2 && buffer[0] is NovaProProtocol.ReportId or NovaProProtocol.SyncReportId)
                    HandleReport(buffer.AsSpan(0, n).ToArray());
            }
        }
        catch (Exception e) when (!_cts.IsCancellationRequested)
        {
            Log.Warn("Lost the base station", e);
            Disconnect();
        }
        catch (Exception)
        {
        }
    }

    void HandleReport(byte[] report)
    {
        ReportReceived?.Invoke(this, report);
        var command = report[1];
        if (report[0] == NovaProProtocol.ReportId)
        {
            List<TaskCompletionSource<byte[]>>? waiters;
            lock (_pending)
                _pending.Remove(command, out waiters);
            foreach (var waiter in waiters ?? [])
                waiter.TrySetResult(report);
        }

        switch (command)
        {
            case NovaProProtocol.WirelessSettings:
                UpdateStatus(HeadsetStatus.FromWirelessSettings(report));
                break;
            case NovaProProtocol.ConnectionEvent:
            case NovaProProtocol.BatteryStatus:
                // Partial pushes: re-read the full picture rather than patching fields.
                _ = Task.Run(RefreshStatus);
                break;
            case NovaProProtocol.ChatMixEvent:
                ChatMixChanged?.Invoke(this, (report[2], report[3]));
                break;
            case NovaProProtocol.VolumeEvent when report[0] == NovaProProtocol.SyncReportId:
                VolumeChanged?.Invoke(this, report[2]);
                break;
            case var c when report[0] == NovaProProtocol.SyncReportId && NovaProProtocol.SettingEchoes.Contains(c):
                // Changed on the base station's own menu: let the UI re-read its settings.
                SettingsChanged?.Invoke(this, c);
                if (c is NovaProProtocol.MutedMicBrightness or NovaProProtocol.PowerInactivityTimer
                    or NovaProProtocol.WirelessMode or NovaProProtocol.BluetoothStartup or NovaProProtocol.BluetoothCallMode)
                    _ = Task.Run(RefreshStatus);
                break;
        }
    }

    void UpdateStatus(HeadsetStatus status)
    {
        if (status == _status)
            return;
        _status = status;
        StatusChanged?.Invoke(this, status);
    }

    async Task RefreshStatus()
    {
        try { await QueryAsync(NovaProProtocol.WirelessSettings); }
        catch (Exception e) { Log.Warn("Couldn't read the headset status", e); }
    }

    async Task PollLoop()
    {
        // Backstop for missed pushes and for picking up a base station that appears later.
        while (!_cts.IsCancellationRequested)
        {
            TryConnect();
            if (IsConnected)
                await RefreshStatus();
            try { await Task.Delay(PollInterval, _cts.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Sends a read command and returns the device's reply report.</summary>
    public async Task<byte[]> QueryAsync(byte command)
    {
        // Several callers may query the same command at once; one reply answers all of them.
        var waiter = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending)
        {
            if (!_pending.TryGetValue(command, out var waiters))
                _pending[command] = waiters = [];
            waiters.Add(waiter);
        }
        Send(command);
        var done = await Task.WhenAny(waiter.Task, Task.Delay(QueryTimeout));
        if (done != waiter.Task)
        {
            waiter.TrySetCanceled();
            throw new TimeoutException($"No reply to 0x{command:X2}");
        }
        return await waiter.Task;
    }

    public async Task<BaseAudioSettings> GetAudioSettingsAsync() =>
        BaseAudioSettings.FromReport(await QueryAsync(NovaProProtocol.AudioSettings));

    public async Task<FirmwareVersions> GetFirmwareAsync() =>
        FirmwareVersions.FromReport(await QueryAsync(NovaProProtocol.FirmwareVersions));

    public async Task<BaseUxSettings> GetUxSettingsAsync() =>
        BaseUxSettings.FromReport(await QueryAsync(NovaProProtocol.UxSettings));

    /// <summary>
    /// Queues a command with optional parameter bytes and returns at once; commands go out in the order they're sent.
    /// Refuses anything not on the allowlist.
    /// </summary>
    public void Send(byte command, params byte[] parameters)
    {
        if (!NovaProProtocol.AllowedCommands.Contains(command))
            throw new InvalidOperationException($"Command 0x{command:X2} is not allowed.");
        var stream = _command ?? throw new InvalidOperationException("Base station not connected.");
        var report = new byte[stream.Device.GetMaxOutputReportLength()];
        report[0] = NovaProProtocol.ReportId;
        report[1] = command;
        parameters.CopyTo(report, 2);
        Enqueue(new Write([report], Feature: false, Done: null));
    }

    /// <summary>Shows an image on the base station's screen until <see cref="ShowBaseStationScreen"/> (or its own UI redraws).</summary>
    /// <remarks>Waits until the frame is written; call it off the UI thread.</remarks>
    public void DrawOled(OledFrame frame)
    {
        var stream = _command ?? throw new InvalidOperationException("Base station not connected.");
        var length = stream.Device.GetMaxFeatureReportLength();
        var reports = frame.ToReports().Select(r =>
        {
            var buffer = new byte[Math.Max(length, r.Length)];
            r.CopyTo(buffer, 0);
            return buffer;
        }).ToArray();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new Write(reports, Feature: true, done));
        if (!done.Task.Wait(QueryTimeout))
            throw new TimeoutException("The base station didn't take the screen image in time.");
        done.Task.GetAwaiter().GetResult(); // rethrows a write failure
    }

    void Enqueue(Write write)
    {
        try { _writes.Add(write); }
        catch (InvalidOperationException) { throw new ObjectDisposedException(nameof(NovaProWireless)); }
    }

    void WriteLoop()
    {
        try
        {
            foreach (var write in _writes.GetConsumingEnumerable(_cts.Token))
            {
                try
                {
                    foreach (var report in write.Reports)
                    {
                        // Only this thread writes, so sleeping here holds nobody else up.
                        var wait = _lastWrite + MinCommandGap - DateTime.UtcNow;
                        if (wait > TimeSpan.Zero)
                            Thread.Sleep(wait);
                        lock (_writeLock)
                        {
                            var stream = _command ?? throw new InvalidOperationException("Base station not connected.");
                            if (write.Feature)
                                stream.SetFeature(report);
                            else
                                stream.Write(report);
                        }
                        _lastWrite = DateTime.UtcNow;
                    }
                    write.Done?.TrySetResult();
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException)
                {
                    write.Done?.TrySetException(e);
                    if (e is IOException)
                    {
                        Log.Warn($"Couldn't write 0x{write.Reports[0][1]:X2} to the base station", e);
                        Disconnect();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    sealed record Write(byte[][] Reports, bool Feature, TaskCompletionSource? Done);

    /// <summary>Gives the screen back to the base station's own display.</summary>
    public void ShowBaseStationScreen() => Send(NovaProProtocol.ReloadDisplay);

    // ---- Typed settings ----

    public void SetCustomEq(IReadOnlyList<double> bandsDb)
    {
        if (bandsDb.Count != 10)
            throw new ArgumentException("The base station EQ has exactly 10 bands.", nameof(bandsDb));
        Send(NovaProProtocol.EqPreset, 4); // 4 = Custom
        Send(NovaProProtocol.CustomEq, bandsDb.Select(NovaProProtocol.EqGainToByte).ToArray());
    }

    public void SetSidetone(int level) => Send(NovaProProtocol.Sidetone, (byte)Math.Clamp(level, 0, 3));
    public void SetMicVolume(int level) => Send(NovaProProtocol.MicVolume, (byte)Math.Clamp(level, 1, 10));
    public void SetHighGain(bool enabled) => Send(NovaProProtocol.HighGain, (byte)(enabled ? 2 : 1));
    public void SetOledBrightness(int level) => Send(NovaProProtocol.OledBrightness, (byte)Math.Clamp(level, 1, 10));
    /// <summary>Selects a stored EQ preset: 0 Flat, 1 Bass boost, 2 Focus, 3 Smiley, 4 Custom, 5–18 game presets.</summary>
    public void SetEqPreset(int preset) => Send(NovaProProtocol.EqPreset, (byte)Math.Clamp(preset, 0, 18));
    public void SetLineOutMode(LineOutMode mode) => Send(NovaProProtocol.LineOutMode, (byte)mode);
    /// <summary>Levels (0–100) of the line out's stream mix: main audio, aux, mic. Byte 3 of the command is unused.</summary>
    public void SetStreamMix(int main, int aux, int mic) =>
        Send(NovaProProtocol.StreamMix, (byte)Math.Clamp(main, 0, 100), 0, (byte)Math.Clamp(aux, 0, 100), (byte)Math.Clamp(mic, 0, 100));
    /// <summary>Dims the base station screen after this many minutes (0 = never); see <see cref="NovaProProtocol.TimerMinutes"/>.</summary>
    public void SetDimTimer(int minutes) => Send(NovaProProtocol.DimTimer, NovaProProtocol.MinutesToTimerStep(minutes));
    public void SetSimpleHomeScreen(bool simple) => Send(NovaProProtocol.HomeScreenType, (byte)(simple ? 1 : 0));
    public void SetBluetoothOnAtStartup(bool on) => Send(NovaProProtocol.BluetoothStartup, (byte)(on ? 1 : 0));
    public void SetBluetoothCallMode(BluetoothCallMode mode) => Send(NovaProProtocol.BluetoothCallMode, (byte)mode);
    public void SetMutedMicBrightness(int level) => Send(NovaProProtocol.MutedMicBrightness, (byte)Math.Clamp(level, 1, 10));
    /// <summary>Puts the headset to sleep after this many idle minutes (0 = never); see <see cref="NovaProProtocol.TimerMinutes"/>.</summary>
    public void SetSleepTimer(int minutes) => Send(NovaProProtocol.PowerInactivityTimer, NovaProProtocol.MinutesToTimerStep(minutes));
    /// <summary>Speed (lower latency) or Range mode for the 2.4 GHz link.</summary>
    public void SetRangeMode(bool range) => Send(NovaProProtocol.WirelessMode, (byte)(range ? 1 : 0));
    /// <summary>Stores the current settings in the base station's flash so they survive a power cycle.</summary>
    public void SaveToFlash() => Send(NovaProProtocol.SaveToFlash);
    /// <summary>Tells the base station whether Sonar-style software (us) is managing ChatMix/routing.</summary>
    public void SetSonarPresent(bool present) => Send(NovaProProtocol.SonarPresent, (byte)(present ? 1 : 0));
    public void SetSoftwareChatMix(bool enabled) => Send(NovaProProtocol.SoftwareChatMix, (byte)(enabled ? 1 : 0));

    // ---- Lifecycle ----

    void Disconnect()
    {
        bool wasConnected;
        lock (_writeLock)
        {
            wasConnected = _command is not null;
            DisconnectLocked();
        }
        if (wasConnected)
            ConnectedChanged?.Invoke(this, false);
    }

    void DisconnectLocked()
    {
        _command?.Dispose();
        _sync?.Dispose();
        _command = null;
        _sync = null;
        _status = null;
        lock (_pending)
        {
            foreach (var waiter in _pending.Values.SelectMany(w => w))
                waiter.TrySetCanceled();
            _pending.Clear();
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _writes.CompleteAdding();
        lock (_writeLock)
            DisconnectLocked();
    }
}
