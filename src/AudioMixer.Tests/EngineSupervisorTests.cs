using System.Collections.Concurrent;
using System.IO.Pipes;
using AudioMixer.Core.Engine;
using AudioMixer.Core.Engine.Hosting;
using AudioMixer.Core.Sonar;

namespace AudioMixer.Tests;

/// <summary>
/// The supervisor against engines that run in this process over a real pipe and heartbeat, so they can be killed or made
/// to hang on cue.
/// </summary>
public class EngineSupervisorTests
{
    static readonly SupervisorTimings Fast = new()
    {
        HangAfter = TimeSpan.FromMilliseconds(300),
        HealthyBeforeRetake = TimeSpan.FromMilliseconds(400),
        RestartDelay = TimeSpan.FromMilliseconds(20),
        CheckEvery = TimeSpan.FromMilliseconds(20),
        LaunchTimeout = TimeSpan.FromSeconds(5),
    };

    [Fact]
    public void Starts_available_and_passes_requests_through()
    {
        var launcher = new FakeLauncher();
        using var supervisor = new EngineSupervisor(launcher, Fast);
        supervisor.Start();

        Assert.True(supervisor.IsAvailable);
        var problems = supervisor.Apply([new ChannelRoute(Channel.Game, "capture", "output")]);
        Assert.Empty(problems);
        Assert.Equal("output", Assert.Single(launcher.Engines[0].LastRoutes!).OutputId);
        Assert.Equal(["fake engine"], supervisor.Describe());
    }

    [Fact]
    public void A_killed_engine_is_reported_at_once_restarted_and_given_back_its_settings()
    {
        var launcher = new FakeLauncher();
        using var supervisor = new EngineSupervisor(launcher, Fast);
        var changes = new BlockingCollection<bool>();
        supervisor.AvailabilityChanged += (_, _) => changes.Add(supervisor.IsAvailable);
        supervisor.Start();
        Assert.True(changes.Take(TestContext.Current.CancellationToken));
        var mix = new ChannelMix(null, Volume: 0.4f);
        supervisor.SetMix(Channel.Chat, mix);

        launcher.Engines[0].Kill();

        Assert.True(changes.TryTake(out var lost, 1000, TestContext.Current.CancellationToken));
        Assert.False(lost); // the router hands the channels to Sonar on this
        Assert.True(changes.TryTake(out var back, 3000, TestContext.Current.CancellationToken));
        Assert.True(back); // only after the new one has run cleanly for a while
        Assert.Equal(2, launcher.Engines.Count);
        Assert.Equal(0.4f, launcher.Engines[1].Mixes[Channel.Chat].Volume);
        Assert.Equal(1, supervisor.Losses);
    }

    [Fact]
    public void A_hung_engine_is_dropped()
    {
        var launcher = new FakeLauncher();
        using var supervisor = new EngineSupervisor(launcher, Fast);
        var lost = new ManualResetEventSlim();
        supervisor.EngineLost += (_, _) => lost.Set();
        supervisor.Start();

        launcher.Engines[0].Hang();

        Assert.True(lost.Wait(2000, TestContext.Current.CancellationToken));
        Assert.False(supervisor.IsAvailable);
        Assert.True(launcher.Engines[0].Killed);
    }

    [Fact]
    public void A_request_that_never_comes_back_counts_as_a_hang()
    {
        var launcher = new FakeLauncher();
        using var supervisor = new EngineSupervisor(launcher, Fast with { RequestTimeout = TimeSpan.FromMilliseconds(300) });
        supervisor.Start();
        launcher.Engines[0].StallRequests = true;

        Assert.Empty(supervisor.Stats());
        Assert.False(supervisor.IsAvailable);
        Assert.Equal(1, supervisor.Losses);
    }

    [Fact]
    public void After_repeated_failures_it_gives_up_and_stays_unavailable()
    {
        var launcher = new FakeLauncher();
        using var supervisor = new EngineSupervisor(launcher, Fast with { MaxFailures = 3 });
        supervisor.Start();
        for (var i = 0; i < 3; i++)
        {
            SpinWait.SpinUntil(() => launcher.Engines.Count > i, 3000);
            launcher.Engines[i].Kill();
            SpinWait.SpinUntil(() => supervisor.Losses > i, 3000);
        }

        Thread.Sleep(500); // longer than a restart and a retake would take
        Assert.True(supervisor.GaveUp);
        Assert.False(supervisor.IsAvailable);
        Assert.Equal(3, launcher.Engines.Count);
    }

    [Fact]
    public void An_engine_that_never_starts_is_retried_and_not_waited_on_forever()
    {
        var launcher = new FakeLauncher { FailLaunches = 1 };
        using var supervisor = new EngineSupervisor(launcher, Fast);
        var available = new ManualResetEventSlim();
        supervisor.AvailabilityChanged += (_, _) => { if (supervisor.IsAvailable) available.Set(); };
        supervisor.Start();

        Assert.False(supervisor.IsAvailable);
        Assert.True(available.Wait(3000, TestContext.Current.CancellationToken));
        Assert.Single(launcher.Engines);
    }

    [Fact]
    public void Requests_and_replies_survive_the_wire()
    {
        var sound = SoundSettings.Flat(Channel.Game);
        sound.BassBoostState = new Effect(true, 4);
        var request = new EngineRequest(7, EngineOp.Apply)
        {
            Routes = [new ChannelRoute(Channel.Mic, "mic", "virtual") { EchoReferenceId = "headset" }],
            Mix = new ChannelMix(sound, 0.5f, true, 0.25f),
        };
        using var stream = new MemoryStream();
        EngineWire.Write(stream, request);
        stream.Position = 0;
        var back = EngineWire.Read<EngineRequest>(stream)!;

        Assert.Equal(7, back.Id);
        Assert.Equal("headset", Assert.Single(back.Routes!).EchoReferenceId);
        Assert.Equal(0.25f, back.Mix!.ChatMixGain);
        Assert.True(back.Mix.Muted);
        Assert.True(back.Mix.Sound!.BassBoostState.Enabled);
        Assert.Null(EngineWire.Read<EngineRequest>(stream)); // end of the stream: the other side closed
    }

    /// <summary>Engines in this process: a real pipe pair, a real heartbeat, and an <see cref="EngineServer"/> on a thread.</summary>
    sealed class FakeLauncher : IEngineLauncher
    {
        public List<FakeProcess> Engines { get; } = [];
        public int FailLaunches { get; set; }

        public IEngineProcess Launch(TimeSpan timeout)
        {
            if (FailLaunches-- > 0)
                throw new IOException("it couldn't start");
            var process = new FakeProcess();
            lock (Engines)
                Engines.Add(process);
            return process;
        }
    }

    sealed class FakeProcess : IEngineProcess
    {
        static int _ids;
        readonly NamedPipeServerStream _server;
        readonly NamedPipeClientStream _client;
        readonly FakeEngine _engine = new();
        volatile bool _beating = true;
        volatile bool _exited;

        public FakeProcess()
        {
            var name = "AudioMixer.Test." + Guid.NewGuid().ToString("N");
            Heartbeat = EngineHeartbeat.Create(@"Local\" + name);
            var engineSide = EngineHeartbeat.Open(@"Local\" + name);
            _server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            _client = new NamedPipeClientStream(".", name, PipeDirection.InOut);
            var connecting = _server.WaitForConnectionAsync();
            _client.Connect(2000);
            connecting.Wait();
            new Thread(() =>
            {
                while (!_exited)
                {
                    if (_beating)
                        engineSide.Beat();
                    Thread.Sleep(20);
                }
                engineSide.Dispose();
            }) { IsBackground = true }.Start();
            new Thread(() =>
            {
                new EngineServer(_engine, _client).Run();
                _exited = true;
            }) { IsBackground = true }.Start();
        }

        public int Id { get; } = Interlocked.Increment(ref _ids);
        public Stream Pipe => _server;
        public EngineHeartbeat Heartbeat { get; }
        public bool HasExited => _exited;
        public bool Killed { get; private set; }
        public IReadOnlyList<ChannelRoute>? LastRoutes => _engine.LastRoutes;
        public Dictionary<Channel, ChannelMix> Mixes => _engine.Mixes;
        public bool StallRequests { set => _engine.Stall = value; }

        public void Hang() => _beating = false;

        public void Kill()
        {
            Killed = true;
            _engine.Stall = false;
            _exited = true;
            _client.Dispose();
        }

        public void Dispose()
        {
            _server.Dispose();
            _client.Dispose();
        }
    }

    sealed class FakeEngine : IAudioEngine
    {
        public IReadOnlyList<ChannelRoute>? LastRoutes { get; private set; }
        public Dictionary<Channel, ChannelMix> Mixes { get; } = new();
        public volatile bool Stall;
        public bool CanCancelNoise => true;
        public bool CanSpatialize => false;
        public bool IsAvailable => true;
        public event EventHandler? Faulted { add { } remove { } }
        public event EventHandler? AvailabilityChanged { add { } remove { } }

        public IReadOnlyList<string> Apply(IEnumerable<ChannelRoute> routes)
        {
            LastRoutes = routes.ToList();
            return [];
        }

        public void SetMix(Channel channel, ChannelMix mix) => Mixes[channel] = mix;
        public void SetVoiceSound(SoundSettings sound) { }
        public IReadOnlyList<string> Describe() => ["fake engine"];

        public IReadOnlyList<ChannelStats> Stats()
        {
            while (Stall)
                Thread.Sleep(10);
            return [];
        }

        public void Dispose() { }
    }
}

public class EngineLeaseTests
{
    [Fact]
    public void A_lease_left_behind_gives_the_channels_and_the_mic_back_and_is_removed()
    {
        var path = Path.Combine(Path.GetTempPath(), "amx-lease-" + Guid.NewGuid().ToString("N") + ".json");
        new EngineLease
        {
            Outputs = new() { [Channel.Game] = "headset", [Channel.Chat] = "headset", [Channel.Media] = null },
            SonarMicWasOn = true,
        }.Write(path);
        var sonar = new FakeSonar();

        Assert.True(EngineLease.RecoverStale(path, sonar));

        Assert.Equal("headset", sonar.Outputs[Channel.Game]);
        Assert.Equal("headset", sonar.Outputs[Channel.Chat]);
        Assert.True(sonar.Outputs.ContainsKey(Channel.Media));
        Assert.Null(sonar.Outputs[Channel.Media]);
        Assert.True(sonar.MicCapture);
        Assert.False(File.Exists(path));
        Assert.False(EngineLease.RecoverStale(path, sonar)); // nothing the second time
    }

    [Fact]
    public void A_hand_back_carries_on_past_a_channel_that_fails()
    {
        var sonar = new FakeSonar { FailOn = Channel.Game };
        var owed = new EngineLease { Outputs = new() { [Channel.Game] = "a", [Channel.Chat] = "b" } }.HandBack(sonar);
        Assert.Equal("b", sonar.Outputs[Channel.Chat]);
        Assert.Equal("a", Assert.Single(owed!.Outputs).Value); // Game is still owed
    }

    [Fact]
    public void What_Sonar_refuses_stays_in_the_lease_for_the_next_try()
    {
        var path = Path.Combine(Path.GetTempPath(), "amx-lease-" + Guid.NewGuid().ToString("N") + ".json");
        new EngineLease { Outputs = new() { [Channel.Game] = "a", [Channel.Chat] = "b" } }.Write(path);

        Assert.True(EngineLease.RecoverStale(path, new FakeSonar { FailOn = Channel.Game }));
        var left = EngineLease.Read(path);
        Assert.Equal(Channel.Game, Assert.Single(left!.Outputs).Key);

        var sonar = new FakeSonar();
        Assert.True(EngineLease.RecoverStale(path, sonar)); // Sonar takes it this time
        Assert.Equal("a", sonar.Outputs[Channel.Game]);
        Assert.False(File.Exists(path));
    }

    sealed class FakeSonar : ISonarRouting
    {
        public Dictionary<Channel, string?> Outputs { get; } = new();
        public bool? MicCapture { get; private set; }
        public Channel? FailOn { get; init; }

        public void SetOutputDevice(Channel channel, string? deviceId)
        {
            if (channel == FailOn)
                throw new InvalidOperationException("APO said no");
            Outputs[channel] = deviceId;
        }

        public bool GetBool(Channel channel, ApoSetting setting) => MicCapture ?? false;
        public void SetBool(Channel channel, ApoSetting setting, bool value) => MicCapture = value;
    }
}
