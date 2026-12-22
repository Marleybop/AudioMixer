using System.Diagnostics;
using System.Runtime.InteropServices;
using AudioMixer.Core.Audio;
using AudioMixer.Core.Config;
using AudioMixer.Core.Engine;
using AudioMixer.Core.Engine.Hosting;
using AudioMixer.Core.Routing;
using AudioMixer.Core.Sonar;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

/// <summary>
/// crashtest [--kills N] [--hangs N] [--audible] — the engine process's crash safety, on the real headset and Sonar.
/// Runs the router with the engine on Game and Chat (headset only, no mic, Windows defaults left alone), then:
///   kills the engine N times (default 200) and freezes it (default 5): each time, how long until Sonar has the channels again;
///   kills the host with the engine running: the engine must hand back on its own and exit;
///   leaves a lease behind, as a reboot would: start-up recovery must hand back.
/// With --audible, plays a quiet tone into Game for 10 kills and measures the real gap on the headset.
/// Sonar's routing is put back as it was at the end.
/// </summary>
static class CrashTestCommand
{
    static readonly Channel[] Channels = [Channel.Game, Channel.Chat, Channel.Media, Channel.Aux];
    const double LimitMs = 250;

    /// <summary>How long a frozen engine may go unnoticed (the supervisor's default), before the hand-back limit applies.</summary>
    const double HangLimitMs = 500;

    public static int Run(AudioEndpoints endpoints, string[] args)
    {
        var kills = IntArg(args, "--kills", 200);
        var hangs = IntArg(args, "--hangs", 5);
        var audible = args.Contains("--audible");
        var all = endpoints.GetAll();
        var headset = all.FirstOrDefault(e => e.IsNovaProWireless && e.Flow == EndpointFlow.Output && e.State == EndpointState.Active);
        using var sonar = SonarEngine.TryCreate(out var error);
        if (headset is null || sonar is null)
        {
            Console.WriteLine($"Needs the headset and Sonar's engine. {error}");
            return 1;
        }
        var saved = Channels.ToDictionary(c => c, c => sonar.GetOutputDevice(c));
        var leasePath = Path.Combine(Path.GetTempPath(), $"amx-crashtest-{Environment.ProcessId}.json");
        timeBeginPeriod(1);
        var failures = 0;
        try
        {
            failures += KillRounds(endpoints, sonar, headset, leasePath, kills, hangs, retakeAfter: TimeSpan.FromSeconds(1));
            if (audible)
                AudibleRounds(endpoints, sonar, headset, leasePath, 10);
            failures += HostDeath(sonar, headset, leasePath);
            failures += StaleLease(sonar, headset, leasePath);
        }
        finally
        {
            foreach (var (channel, output) in saved)
                sonar.SetOutputDevice(channel, string.IsNullOrEmpty(output) ? null : output);
            EngineLease.Delete(leasePath);
            timeEndPeriod(1);
            var after = Channels.Select(c => $"{c}={(sonar.GetOutputDevice(c) == saved[c] ? "restored" : "DIFFERENT")}");
            Console.WriteLine("Sonar routing: " + string.Join(", ", after));
        }
        Console.WriteLine(failures == 0 ? "PASS" : $"FAIL ({failures})");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>The host side, as the app runs it, with the test's own lease file and quicker retakes.</summary>
    static (Router Router, EngineSupervisor Engine) StartHost(AudioEndpoints endpoints, SonarEngine sonar, AudioEndpoint headset,
        string leasePath, TimeSpan retakeAfter)
    {
        var config = new AppConfig
        {
            OutputPriority = [new DeviceRef(headset.Id, headset.DisplayName)],
            ManageWindowsDefaults = false,
            MixerChannels = [Channel.Game, Channel.Chat],
            Engine = EngineKind.AudioMixer,
        };
        var engine = new EngineSupervisor(new ProcessEngineLauncher(ProcessEngineLauncher.DefaultExePath, leasePath),
            new SupervisorTimings { HealthyBeforeRetake = retakeAfter, MaxFailures = int.MaxValue });
        engine.Start();
        var router = new Router(endpoints, null, sonar, config, engine, sonar, leasePath);
        router.Evaluate();
        return (router, engine);
    }

    static int KillRounds(AudioEndpoints endpoints, SonarEngine sonar, AudioEndpoint headset, string leasePath, int kills, int hangs,
        TimeSpan retakeAfter)
    {
        var (router, engine) = StartHost(endpoints, sonar, headset, leasePath, retakeAfter);
        var failures = 0;
        try
        {
            if (!WaitFor(() => OnEngine(sonar), 5000))
            {
                Console.WriteLine("The engine never took the channels: " + string.Join("; ", router.State.Problems));
                return 1;
            }
            var handBack = new List<double>();
            var retake = new List<double>();
            for (var i = 0; i < kills + hangs; i++)
            {
                var hang = i >= kills;
                if (engine.ProcessId is not { } pid)
                {
                    Console.WriteLine($"round {i}: no engine running");
                    failures++;
                    break;
                }
                using var process = Process.GetProcessById(pid);
                var clock = Stopwatch.StartNew();
                if (hang)
                    Suspend(process);
                else
                    process.Kill();
                if (!WaitFor(() => OnSonar(sonar, headset), 3000))
                {
                    Console.WriteLine($"round {i}: Sonar never got the channels back");
                    failures++;
                    continue;
                }
                handBack.Add(clock.Elapsed.TotalMilliseconds);
                if (clock.Elapsed.TotalMilliseconds > (hang ? HangLimitMs + LimitMs : LimitMs))
                    failures++;
                clock.Restart();
                if (!WaitFor(() => OnEngine(sonar), 15000))
                {
                    Console.WriteLine($"round {i}: the restarted engine never took the channels back: {string.Join("; ", router.State.Problems)}");
                    failures++;
                    continue;
                }
                retake.Add(clock.Elapsed.TotalMilliseconds);
                if ((i + 1) % 25 == 0)
                    Console.WriteLine($"  {i + 1} rounds");
            }
            Summarise($"kill -> Sonar ({kills}x)", handBack.Take(kills).ToList());
            Summarise($"freeze -> Sonar ({hangs}x, limit {HangLimitMs + LimitMs:0} ms)", handBack.Skip(kills).ToList(), HangLimitMs + LimitMs);
            Summarise($"restart -> engine again (after {retakeAfter.TotalSeconds:0.#} s healthy)", retake, retakeAfter.TotalMilliseconds + 1000);
            var health = engine.Health();
            if (health is not null)
                Console.WriteLine($"engine now: GC {health.Gen0}/{health.Gen1}/{health.Gen2}, {health.WorkingSetBytes / 1048576} MB");
        }
        finally
        {
            router.Dispose();
            engine.Dispose();
        }
        return failures;
    }

    /// <summary>A quiet tone in Game while the engine is killed: the real silence each time, on the headset.</summary>
    static void AudibleRounds(AudioEndpoints endpoints, SonarEngine sonar, AudioEndpoint headset, string leasePath, int kills)
    {
        using var enumerator = new MMDeviceEnumerator();
        var game = endpoints.GetAll().First(e => e.SonarChannel == Channel.Game && e.Flow == EndpointFlow.Output && e.State == EndpointState.Active);
        using var gameDevice = enumerator.GetDevice(game.Id);
        using var headsetDevice = enumerator.GetDevice(headset.Id);
        using var tone = new WasapiPlayerBuilder().WithDevice(gameDevice).WithSharedMode().Build();
        tone.Init(new SignalGenerator(48000, 2) { Frequency = 440, Gain = 0.05 }.ToWaveProvider());
        tone.Play();
        var gaps = new List<(double At, double Ms)>();
        var clock = Stopwatch.StartNew();
        using var recorder = new WasapiRecorderBuilder().WithDevice(headsetDevice).WithSharedMode().WithEventSync().WithLoopbackCapture().Build();
        var format = recorder.WaveFormat;
        var samples = new float[format.SampleRate * format.Channels];
        long quiet = 0;
        recorder.DataAvailable += (ReadOnlySpan<byte> data, AudioClientBufferFlags flags, long device, long qpc) =>
        {
            var count = SampleConverter.ToFloat(data, format, samples);
            for (var i = 0; i < count; i += format.Channels)
            {
                if (Math.Abs(samples[i]) < 0.002f)
                    quiet++;
                else
                {
                    if (quiet > format.SampleRate / 500) // over 2 ms of silence inside a tone
                        lock (gaps) gaps.Add((clock.Elapsed.TotalSeconds, quiet * 1000.0 / format.SampleRate));
                    quiet = 0;
                }
            }
        };
        recorder.StartRecording();
        var (router, engine) = StartHost(endpoints, sonar, headset, leasePath, TimeSpan.FromSeconds(5));
        var killedAt = new List<double>();
        try
        {
            WaitFor(() => OnEngine(sonar), 5000);
            Thread.Sleep(1000);
            for (var i = 0; i < kills; i++)
            {
                using (var process = Process.GetProcessById(engine.ProcessId!.Value))
                {
                    killedAt.Add(clock.Elapsed.TotalSeconds);
                    process.Kill();
                }
                WaitFor(() => OnSonar(sonar, headset), 3000);
                WaitFor(() => OnEngine(sonar), 15000);
                Thread.Sleep(500);
            }
        }
        finally
        {
            router.Dispose();
            engine.Dispose();
            recorder.StopRecording();
            tone.Stop();
        }
        lock (gaps)
        {
            var atKill = gaps.Where(g => killedAt.Any(k => g.At - k is > 0 and < 1.0)).Select(g => g.Ms).ToList();
            var other = gaps.Where(g => !killedAt.Any(k => g.At - k is > 0 and < 1.0)).Select(g => g.Ms).ToList();
            Summarise($"audible gap at kill ({kills} kills, {atKill.Count} gaps)", atKill);
            Summarise($"audible gap at retake ({other.Count} gaps)", other);
        }
    }

    /// <summary>The host dies with the engine holding the channels: the engine must give them back to Sonar and exit.</summary>
    static int HostDeath(SonarEngine sonar, AudioEndpoint headset, string leasePath)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add("crashtest-child");
        start.ArgumentList.Add(leasePath);
        using var child = Process.Start(start)!;
        var line = child.StandardOutput.ReadLine();
        if (line is null || !line.StartsWith("READY ") || !int.TryParse(line[6..], out var enginePid))
        {
            Console.WriteLine($"host death: the child host didn't start ({line})");
            child.Kill();
            return 1;
        }
        Thread.Sleep(500);
        var clock = Stopwatch.StartNew();
        child.Kill();
        // Another process wrote it: read through a fresh connection each time (each one caches what it has read).
        var handedBack = WaitFor(() => { using var fresh = SonarEngine.TryCreate(out _); return fresh is not null && OnSonar(fresh, headset); }, 5000);
        var ms = clock.Elapsed.TotalMilliseconds;
        bool exited;
        try
        {
            using var engineProcess = Process.GetProcessById(enginePid);
            exited = engineProcess.WaitForExit(5000);
        }
        catch (ArgumentException) { exited = true; }
        var leaseGone = WaitFor(() => !File.Exists(leasePath), 2000);
        Console.WriteLine($"host death: Sonar back {(handedBack ? $"in {ms:0} ms" : "NEVER")}, engine {(exited ? "exited" : "STILL RUNNING")}, lease {(leaseGone ? "removed" : "LEFT")}");
        return handedBack && exited && leaseGone ? 0 : 1;
    }

    /// <summary>A lease left behind with Sonar routing nowhere, as after a reboot: the start-up recovery must hand back.</summary>
    static int StaleLease(SonarEngine sonar, AudioEndpoint headset, string leasePath)
    {
        new EngineLease { Outputs = new() { [Channel.Game] = headset.Id, [Channel.Chat] = headset.Id } }.Write(leasePath);
        sonar.SetOutputDevice(Channel.Game, null);
        sonar.SetOutputDevice(Channel.Chat, null);
        var recovered = EngineLease.RecoverStale(leasePath, sonar);
        var ok = recovered && OnSonar(sonar, headset) && !File.Exists(leasePath);
        Console.WriteLine($"stale lease (reboot): {(ok ? "handed back, lease removed" : "FAILED")}");
        return ok ? 0 : 1;
    }

    /// <summary>The child for <see cref="HostDeath"/>: a host that runs until it's killed.</summary>
    public static void Child(AudioEndpoints endpoints, string leasePath)
    {
        var headset = endpoints.GetAll().First(e => e.IsNovaProWireless && e.Flow == EndpointFlow.Output && e.State == EndpointState.Active);
        var sonar = SonarEngine.TryCreate(out _)!;
        var (_, engine) = StartHost(endpoints, sonar, headset, leasePath, TimeSpan.FromSeconds(5));
        WaitFor(() => OnEngine(sonar), 5000);
        Console.WriteLine($"READY {engine.ProcessId}");
        Thread.Sleep(Timeout.Infinite);
    }

    static bool OnEngine(SonarEngine sonar) => sonar.GetOutputDevice(Channel.Game) == "" && sonar.GetOutputDevice(Channel.Chat) == "";

    static bool OnSonar(SonarEngine sonar, AudioEndpoint headset) =>
        sonar.GetOutputDevice(Channel.Game) == headset.Id && sonar.GetOutputDevice(Channel.Chat) == headset.Id;

    static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
                return true;
            Thread.Sleep(1);
        }
        return condition();
    }

    static void Summarise(string what, List<double> ms, double limitMs = LimitMs)
    {
        if (ms.Count == 0)
        {
            Console.WriteLine($"{what}: none");
            return;
        }
        ms.Sort();
        var over = ms.Count(m => m > limitMs);
        Console.WriteLine($"{what}: p50 {ms[ms.Count / 2]:0} ms, p95 {ms[(int)(ms.Count * 0.95)]:0} ms, max {ms[^1]:0} ms, over {limitMs:0} ms: {over}");
    }

    static int IntArg(string[] args, string name, int fallback)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out var v) ? v : fallback;
    }

    static void Suspend(Process process) => NtSuspendProcess(process.Handle);

    [DllImport("ntdll.dll")]
    static extern int NtSuspendProcess(IntPtr process);

    [DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    static extern uint timeEndPeriod(uint period);
}
