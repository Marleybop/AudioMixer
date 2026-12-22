using System.Diagnostics;
using System.Runtime.InteropServices;
using AudioMixer.Core.Audio;
using AudioMixer.Core.Diagnostics;
using AudioMixer.Core.Sonar;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace AudioMixer.Core.Routing;

/// <summary>An app with sound open, and the channel it plays on.</summary>
/// <param name="Key">The app's program path (or name): one entry per program, however many processes it runs.</param>
/// <param name="ProcessIds">Its processes that have audio open.</param>
/// <param name="Channel">The Sonar channel it's playing on; null when it plays straight on a real device.</param>
/// <param name="DeviceName">The device it's playing on.</param>
/// <param name="Pinned">True if it has been sent to a device of its own, rather than following the Windows default.</param>
/// <param name="Playing">True while it's making sound.</param>
/// <param name="ExePath">Its program as a normal Windows path, for its icon; null when Windows won't say (an elevated app).</param>
/// <param name="DidNotMove">Routing it last time didn't move its sound (see <see cref="AppRouteOutcome.KeptPlayingWhereItWas"/>).</param>
public sealed record AppAudio(string Key, string Name, string? ExePath, IReadOnlyList<int> ProcessIds, Channel? Channel, string? DeviceName,
    bool Pinned, bool Playing, bool DidNotMove);

/// <summary>What happened when an app was routed.</summary>
public enum AppRouteOutcome
{
    /// <summary>Its sound moved to the channel (or it isn't playing now, and will play there next time).</summary>
    Moved,

    /// <summary>
    /// Windows took the setting (the app plays there from its next start) but its sound didn't move now: it only switches
    /// when it reopens its sound, or it picks its own output device (like Discord).
    /// </summary>
    KeptPlayingWhereItWas,

    /// <summary>The channel's device isn't there (Media and Aux are off while they're not in the mixer).</summary>
    ChannelUnavailable,

    /// <summary>Windows refused the setting for some or all of the app's processes (it may have just closed).</summary>
    NotSaved,
}

/// <summary>
/// Sends apps to Sonar's channels the way Sonar does: with Windows' own per-app output setting, which Windows remembers per
/// program. Lists the apps that have sound open on any playback device. An app that isn't routed follows the Windows
/// default, which AudioMixer keeps on the default channel (Game). Works the same whether Sonar's APO or our engine plays
/// the channels: both play what arrives on the channel devices.
/// </summary>
public sealed class AppRouting(AudioEndpoints endpoints, AppOutputPolicy policy)
{
    static readonly TimeSpan VerifyWithin = TimeSpan.FromMilliseconds(1500);

    /// <summary>Not apps to route: ours, Windows' audio engine and Sonar's own.</summary>
    static readonly HashSet<string> OwnProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "AudioMixer", "AudioMixer.Engine", "AudioMixer.Cli",
        "audiodg", // Windows' audio engine: what Sonar's APO plays comes from it
        "SteelSeriesSonar", "SteelSeriesGG", "SteelSeriesEngine", // the mixer itself
    };

    readonly HashSet<string> _didNotMove = new(StringComparer.OrdinalIgnoreCase);
    readonly Lock _lock = new();

    /// <summary>Every app with sound open on a playback device, playing ones first.</summary>
    public IReadOnlyList<AppAudio> List()
    {
        var all = endpoints.GetAll();
        var sessions = ReadSessions();
        var apps = new List<AppAudio>();
        foreach (var group in sessions.GroupBy(s => s.Key, StringComparer.OrdinalIgnoreCase))
        {
            var current = group.OrderByDescending(s => s.Active).First();
            var pids = group.Select(s => s.ProcessId).Distinct().ToList();
            string? pinnedTo = null;
            foreach (var pid in pids)
            {
                try { pinnedTo ??= policy.GetOutput(pid); }
                catch (Exception) { } // a process that has just ended
            }
            var playing = group.Any(s => s.Active);
            // Where it plays: while it's playing, where its sound is; while it's quiet, where it's been sent (if it has),
            // since that's where it plays next.
            var deviceId = !playing && pinnedTo is not null && all.Any(e => e.Id == pinnedTo) ? pinnedTo : current.DeviceId;
            var device = all.FirstOrDefault(e => e.Id == deviceId);
            bool didNotMove;
            lock (_lock)
                didNotMove = _didNotMove.Contains(group.Key);
            apps.Add(new AppAudio(group.Key, current.Name, group.Select(s => s.ExePath).FirstOrDefault(p => p is not null), pids,
                device?.SonarChannel, device?.DisplayName, pinnedTo is not null, playing, didNotMove));
        }
        return apps.OrderByDescending(a => a.Playing).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Sends <paramref name="app"/> to <paramref name="channel"/>, or back to the default with null, then checks it really
    /// moved (an app that picks its own device doesn't; it's remembered and reported).
    /// </summary>
    public AppRouteOutcome Route(AppAudio app, Channel? channel)
    {
        string? target = null;
        if (channel is { } c)
        {
            target = endpoints.GetAll().FirstOrDefault(e => e.SonarChannel == c && e.Flow == EndpointFlow.Output && e.State == EndpointState.Active)?.Id;
            if (target is null)
                return AppRouteOutcome.ChannelUnavailable;
        }
        var saved = 0;
        foreach (var pid in app.ProcessIds)
        {
            try
            {
                policy.SetOutput(pid, target);
                saved++;
            }
            catch (Exception e) // access denied, a process that has just ended, a device id Windows rejects
            {
                Log.Warn($"Couldn't route {app.Name} (process {pid})", e);
            }
        }
        if (saved < app.ProcessIds.Count)
            return AppRouteOutcome.NotSaved;
        Log.Info($"Routed {app.Name} to {channel?.ToString() ?? "the default"}");

        // Only a playing app can be seen to move; a quiet one plays there next time.
        if (!app.Playing)
            return AppRouteOutcome.Moved;
        // Moved only once all its playing sound is on the new device; if it stops playing meanwhile, there's nothing to see.
        var expected = target ?? DefaultOutputId();
        var clock = Stopwatch.StartNew();
        var sawPlaying = false;
        while (clock.Elapsed < VerifyWithin)
        {
            var now = ReadSessions().Where(s => s.Key.Equals(app.Key, StringComparison.OrdinalIgnoreCase) && s.Active).ToList();
            sawPlaying |= now.Count > 0;
            if (now.Count > 0 && now.All(s => s.DeviceId == expected))
            {
                lock (_lock)
                    _didNotMove.Remove(app.Key);
                return AppRouteOutcome.Moved;
            }
            Thread.Sleep(100);
        }
        if (!sawPlaying)
            return AppRouteOutcome.Moved;
        lock (_lock)
            _didNotMove.Add(app.Key);
        Log.Warn($"{app.Name} kept playing where it was (it switches when it restarts its sound, or picks its own output)");
        return AppRouteOutcome.KeptPlayingWhereItWas;
    }

    string? DefaultOutputId() => endpoints.GetDefaultId(EndpointFlow.Output, DeviceRole.Multimedia);

    sealed record Session(string Key, string Name, string? ExePath, int ProcessId, string DeviceId, bool Active);

    /// <summary>The apps' sessions on every active playback device (system sounds and AudioMixer itself left out).</summary>
    static List<Session> ReadSessions()
    {
        var found = new List<Session>();
        using var enumerator = new MMDeviceEnumerator();
        using var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        foreach (var device in devices)
        {
            using (device)
            {
                // A device unplugged, or the audio service restarting, mid-scan: skip that device, not the whole list.
                try
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        using var session = sessions[i];
                        if (Read(session, device.ID) is { } entry)
                            found.Add(entry);
                    }
                }
                catch (COMException) { }
            }
        }
        return found;
    }

    static Session? Read(AudioSessionControl session, string deviceId)
    {
        try
        {
            if (session.IsSystemSoundsSession || session.State == AudioSessionState.AudioSessionStateExpired)
                return null;
            var pid = (int)session.GetProcessID;
            if (pid == 0 || Describe(pid, session) is not { } app || OwnProcesses.Contains(app.ProcessName))
                return null;
            return new Session(app.Key, app.Name, app.ExePath, pid, deviceId, session.State == AudioSessionState.AudioSessionStateActive);
        }
        catch (COMException)
        {
            return null; // the session closed while being read
        }
    }

    /// <summary>
    /// The program path in a session identifier, which looks like
    /// <c>{device}|\Device\HarddiskVolume3\...\app.exe%b{...}|1%b1234</c>: the second part, without its trailing
    /// <c>%b{...}</c>. A path can't contain | but can contain %b, so the path is cut at the last %b{ before the next |.
    /// </summary>
    public static string? ProgramFromSessionId(string? id)
    {
        var start = id?.IndexOf('|') ?? -1;
        if (start < 0)
            return null;
        var stop = id!.IndexOf('|', start + 1);
        var part = stop < 0 ? id[(start + 1)..] : id[(start + 1)..stop];
        var end = part.LastIndexOf("%b{", StringComparison.Ordinal);
        var program = end > 0 ? part[..end] : null;
        return program is not null && program.Contains('\\') ? program : null; // system sounds have "#" there
    }

    /// <summary>The app behind a session: its program path (from the session, which works even for elevated apps) and a name to show.</summary>
    static (string Key, string Name, string ProcessName, string? ExePath)? Describe(int pid, AudioSessionControl session)
    {
        string processName;
        string? description = null;
        string? exePath = null;
        try
        {
            using var process = Process.GetProcessById(pid);
            processName = process.ProcessName;
            try
            {
                exePath = process.MainModule?.FileName;
                description = process.MainModule?.FileVersionInfo.FileDescription;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { } // elevated or protected
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return null; // it has exited (before or while being read)
        }
        var key = ProgramFromSessionId(session.GetSessionIdentifier) ?? processName;
        var name = !string.IsNullOrWhiteSpace(session.DisplayName) && !session.DisplayName.StartsWith('@')
            ? session.DisplayName
            : !string.IsNullOrWhiteSpace(description) ? description! : processName;
        return (key, name, processName, exePath);
    }
}
