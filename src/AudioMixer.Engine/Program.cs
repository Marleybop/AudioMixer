using System.Diagnostics;
using System.IO.Pipes;
using AudioMixer.Core.Diagnostics;
using AudioMixer.Core.Engine;
using AudioMixer.Core.Engine.Hosting;
using AudioMixer.Core.Sonar;

namespace AudioMixer.Engine;

/// <summary>
/// The audio engine process. Started by the app's <see cref="EngineSupervisor"/> with a pipe for commands and a heartbeat
/// in shared memory. If the app goes away (crashed or killed), it gives the channels back to Sonar from the lease and exits,
/// so sound never stays routed to an engine nobody controls.
/// </summary>
static class Program
{
    static int Main(string[] args)
    {
        Log.Name = "engine";
        var pipeName = Arg(args, "--pipe");
        var heartbeatName = Arg(args, "--heartbeat");
        var leasePath = Arg(args, "--lease");
        if (pipeName is null || heartbeatName is null || !int.TryParse(Arg(args, "--parent"), out var parentId))
        {
            Log.Error("The audio engine is started by AudioMixer, not on its own");
            return 2;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("The audio engine crashed", e.ExceptionObject as Exception);

        using var heartbeat = EngineHeartbeat.Open(heartbeatName);
        var beating = new Thread(() =>
        {
            while (true)
            {
                heartbeat.Beat();
                Thread.Sleep(EngineHeartbeat.Interval);
            }
        }) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Heartbeat" };
        beating.Start();

        // Opened now, so that if the app dies the hand-back takes milliseconds rather than the time this takes.
        string? sonarError = null;
        _sonar = leasePath is null ? null : SonarEngine.TryCreate(out sonarError);
        _sonarError = sonarError;
        _leasePath = leasePath;

        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        pipe.Connect(5000);
        var stopped = new ManualResetEventSlim();
        WatchHost(parentId, pipe, stopped);

        using (var engine = new AudioEngine())
        {
            new EngineServer(engine, pipe).Run();
            // The app closed the pipe. If it still holds a lease, it didn't hand the channels back: do it for it, before
            // this engine stops playing them.
            HandBackOnce();
        }
        Log.Info("Audio engine stopped");
        stopped.Set();
        _sonar?.Dispose();
        return 0;
    }

    static SonarEngine? _sonar;
    static string? _sonarError;
    static string? _leasePath;
    static int _handedBack;

    /// <summary>Gives the channels back to Sonar if the lease is still there. Runs at most once, from whichever path gets there first.</summary>
    static void HandBackOnce()
    {
        if (Interlocked.Exchange(ref _handedBack, 1) == 1 || _leasePath is null || EngineLease.Read(_leasePath) is not { } lease)
            return;
        if (_sonar is null)
        {
            Log.Error($"Couldn't give the channels back to Sonar: {_sonarError}");
            return;
        }
        Log.Warn("Giving the channels back to Sonar");
        if (EngineLease.HandBackAndSettle(lease, _leasePath, _sonar) is not null)
            Log.Error("Sonar didn't take every channel back; the next start of AudioMixer will try again");
    }

    /// <summary>
    /// When the app's process ends, hand back straight away from this thread (the command loop may be stuck in a device
    /// call), then close the pipe so the loop ends. If it still hasn't a moment later, exit anyway.
    /// </summary>
    static void WatchHost(int parentId, Stream pipe, ManualResetEventSlim stopped)
    {
        Process host;
        try { host = Process.GetProcessById(parentId); }
        catch (ArgumentException)
        {
            HandBackOnce();
            pipe.Dispose(); // already gone
            return;
        }
        new Thread(() =>
        {
            host.WaitForExit();
            Log.Warn("AudioMixer went away without stopping the audio engine");
            HandBackOnce();
            pipe.Dispose();
            if (!stopped.Wait(TimeSpan.FromSeconds(3)))
            {
                Log.Error("The audio engine was stuck; exiting");
                Environment.Exit(1);
            }
        }) { IsBackground = true, Name = "Host watch" }.Start();
    }

    static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
