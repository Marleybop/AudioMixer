using System.Collections.Concurrent;
using AudioMixer.Core.Diagnostics;
using AudioMixer.Core.Sonar;

namespace AudioMixer.Core.Engine.Hosting;

/// <summary>How quickly the supervisor reacts, and how patient it is.</summary>
public sealed record SupervisorTimings
{
    /// <summary>No heartbeat for this long means the engine has hung.</summary>
    public TimeSpan HangAfter { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>A started engine has to stay healthy this long before it gets the channels back.</summary>
    public TimeSpan HealthyBeforeRetake { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Pause before starting a new engine after one died.</summary>
    public TimeSpan RestartDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>This many failures inside <see cref="FailureWindow"/> and it stops trying (the channels stay on Sonar).</summary>
    public int MaxFailures { get; init; } = 3;

    public TimeSpan FailureWindow { get; init; } = TimeSpan.FromMinutes(10);

    public TimeSpan LaunchTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Most requests; opening devices (<see cref="EngineOp.Apply"/>) gets <see cref="ApplyTimeout"/>.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan ApplyTimeout { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>How often it checks the heartbeat.</summary>
    public TimeSpan CheckEvery { get; init; } = TimeSpan.FromMilliseconds(50);
}

/// <summary>
/// Runs the audio engine in its own process so nothing else in AudioMixer can stall or crash the sound, and keeps it
/// running. If the engine dies, hangs or stops answering, the supervisor drops it at once and reports the engine
/// unavailable (the router then hands the channels back to Sonar's APO), starts a new one, and reports it available again
/// once it has run cleanly for a few seconds. After repeated failures it gives up and leaves the channels on Sonar.
/// </summary>
public sealed class EngineSupervisor : IAudioEngine
{
    readonly IEngineLauncher _launcher;
    readonly SupervisorTimings _timings;
    readonly Lock _lock = new();
    readonly Timer _check;
    readonly Dictionary<Channel, ChannelMix> _mixes = new();
    readonly List<DateTime> _failures = [];
    readonly ConcurrentDictionary<int, TaskCompletionSource<EngineReply>> _pending = new();
    SoundSettings? _voiceSound;
    Connection? _connection;
    DateTime _healthySince;
    bool _available;
    bool _disposed;
    bool _restartScheduled;
    int _nextId;

    public EngineSupervisor(IEngineLauncher launcher, SupervisorTimings? timings = null)
    {
        _launcher = launcher;
        _timings = timings ?? new SupervisorTimings();
        _check = new Timer(_ => Check());
    }

    public bool CanCancelNoise { get; private set; }
    public bool CanSpatialize { get; private set; }

    public bool IsAvailable
    {
        get { lock (_lock) return _available; }
    }

    /// <summary>True once it has stopped trying after repeated failures. <see cref="Start"/> tries again.</summary>
    public bool GaveUp { get; private set; }

    /// <summary>The engine process's id, while one runs.</summary>
    public int? ProcessId
    {
        get { lock (_lock) return _connection?.Process.Id; }
    }

    /// <summary>Engines lost so far (died, hung or stopped answering).</summary>
    public int Losses { get; private set; }

    public event EventHandler? Faulted;
    public event EventHandler? AvailabilityChanged;

    /// <summary>Why the last engine was lost, for the log and the UI.</summary>
    public event EventHandler<string>? EngineLost;

    /// <summary>Starts the engine. It's available as soon as it's up; if it can't start, it keeps trying in the background.</summary>
    public void Start()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            GaveUp = false;
            _failures.Clear();
        }
        Launch(firstStart: true);
        _check.Change(_timings.CheckEvery, _timings.CheckEvery);
    }

    void Launch(bool firstStart)
    {
        IEngineProcess? process = null;
        Connection connection;
        try
        {
            process = _launcher.Launch(_timings.LaunchTimeout);
            var pipe = process.Pipe;
            var readying = Task.Run(() => EngineWire.Read<EngineReply>(pipe));
            var ready = readying.Wait(_timings.LaunchTimeout) ? readying.Result : null; // a broken pipe throws here
            if (ready?.Event != EngineReply.ReadyEvent)
                throw new InvalidDataException("The audio engine didn't say it was ready");
            CanCancelNoise = ready.CanCancelNoise;
            CanSpatialize = ready.CanSpatialize;
            connection = new Connection(process);
            lock (_lock)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(EngineSupervisor));
                _connection = connection;
                _healthySince = DateTime.UtcNow;
            }
            process = null; // the connection owns it now
        }
        catch (Exception e)
        {
            if (process is not null)
            {
                process.Kill();
                process.Dispose();
            }
            if (_disposed)
                return;
            Log.Warn("Couldn't start the audio engine", e);
            Failed("it couldn't start: " + (e is AggregateException { InnerException: { } inner } ? inner.Message : e.Message));
            return;
        }
        var reader = new Thread(() => ReadReplies(connection)) { IsBackground = true, Name = "Engine pipe" };
        reader.Start();

        // A new engine knows nothing: give it the sound settings it had.
        List<(Channel, ChannelMix)> mixes;
        SoundSettings? voice;
        lock (_lock)
        {
            mixes = _mixes.Select(kv => (kv.Key, kv.Value)).ToList();
            voice = _voiceSound;
        }
        foreach (var (channel, mix) in mixes)
            TrySend(new EngineRequest(0, EngineOp.SetMix) { Channel = channel, Mix = mix });
        if (voice is not null)
            TrySend(new EngineRequest(0, EngineOp.SetVoiceSound) { Sound = voice });

        Log.Info($"Audio engine running (process {connection.Process.Id})");
        if (firstStart)
            SetAvailable(true, connection); // nothing to wait out on the first start
    }

    void ReadReplies(Connection connection)
    {
        try
        {
            while (EngineWire.Read<EngineReply>(connection.Process.Pipe) is { } reply)
            {
                if (reply.Id != 0)
                {
                    if (_pending.TryRemove(reply.Id, out var waiting))
                        waiting.TrySetResult(reply);
                }
                else if (reply.Event == EngineReply.FaultedEvent)
                    Faulted?.Invoke(this, EventArgs.Empty);
            }
            Lose(connection, "it exited");
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidDataException or System.Text.Json.JsonException)
        {
            Lose(connection, "its pipe broke: " + e.Message);
        }
    }

    /// <summary>Runs every <see cref="SupervisorTimings.CheckEvery"/>: catches a dead or hung engine, and gives a restarted one the channels once it has proven itself.</summary>
    void Check()
    {
        // A timer thread: an exception here would end the app, so nothing gets out.
        Connection? connection = null;
        try
        {
            lock (_lock)
                connection = _connection;
            if (connection is null)
                return;
            if (connection.Process.HasExited)
            {
                Lose(connection, "it exited");
                return;
            }
            if (connection.Process.Heartbeat.Age is { } age && age > _timings.HangAfter)
            {
                Lose(connection, $"it stopped responding for {age.TotalMilliseconds:0} ms");
                return;
            }
            bool due;
            lock (_lock)
                due = _connection == connection && !_available && DateTime.UtcNow - _healthySince >= _timings.HealthyBeforeRetake;
            if (due && SetAvailable(true, connection))
                Log.Info("The restarted audio engine has run cleanly: giving it the channels back");
        }
        catch (Exception e)
        {
            // Usually a connection lost (and disposed) by another thread meanwhile; if it's still the current one, it's broken.
            if (connection is not null)
                Lose(connection, "checking it failed: " + e.Message);
        }
    }

    /// <summary>Drops a lost engine: kills it, reports unavailable right away, and schedules a new one.</summary>
    void Lose(Connection connection, string why)
    {
        lock (_lock)
        {
            if (_connection != connection)
                return; // already dealt with
            _connection = null;
        }
        Losses++;
        Log.Warn($"The audio engine was lost: {why}");
        connection.Process.Kill();
        foreach (var id in _pending.Keys)
            if (_pending.TryRemove(id, out var waiting))
                waiting.TrySetException(new IOException("The audio engine was lost"));
        SetAvailable(false); // first, so the channels go back to Sonar before anything else
        EngineLost?.Invoke(this, why);
        ThreadPool.QueueUserWorkItem(_ => connection.Process.Dispose());
        Failed(why);
    }

    void Failed(string why)
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            var now = DateTime.UtcNow;
            _failures.Add(now);
            _failures.RemoveAll(t => now - t > _timings.FailureWindow);
            if (_failures.Count >= _timings.MaxFailures)
            {
                GaveUp = true;
                Log.Error($"The audio engine failed {_failures.Count} times in {_timings.FailureWindow.TotalMinutes:0} minutes; staying on Sonar");
                return;
            }
            if (_restartScheduled)
                return;
            _restartScheduled = true;
        }
        Task.Delay(_timings.RestartDelay).ContinueWith(_ =>
        {
            lock (_lock)
                _restartScheduled = false;
            if (!_disposed)
                Launch(firstStart: false);
        });
    }

    /// <summary>
    /// Changes <see cref="IsAvailable"/> and raises the event (outside the lock). Becoming available needs
    /// <paramref name="connection"/> to still be the current engine, checked in the same step, so an engine lost
    /// meanwhile can't be declared available. True if it changed.
    /// </summary>
    bool SetAvailable(bool available, Connection? connection = null)
    {
        lock (_lock)
        {
            if (_available == available || (available && (_disposed || _connection is null || _connection != connection)))
                return false;
            _available = available;
        }
        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    EngineReply Send(EngineRequest request, TimeSpan timeout)
    {
        Connection connection;
        lock (_lock)
            connection = _connection ?? throw new IOException("The audio engine isn't running");
        var id = Interlocked.Increment(ref _nextId);
        var waiting = new TaskCompletionSource<EngineReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiting;
        // One deadline for everything: waiting to write, writing (an engine that stops reading fills the pipe and blocks
        // it), and the answer.
        var deadline = DateTime.UtcNow + timeout;
        var writing = Task.Run(() =>
        {
            lock (connection.Writing)
                EngineWire.Write(connection.Process.Pipe, request with { Id = id });
        });
        try
        {
            if (!writing.Wait(timeout))
                throw new TimeoutException();
        }
        catch (Exception e)
        {
            _pending.TryRemove(id, out _);
            var why = e is TimeoutException ? $"writing {request.Op} to it took over {timeout.TotalSeconds:0.#} s" : "its pipe broke: " + (e.InnerException ?? e).Message;
            Lose(connection, why); // killing it unblocks the write
            throw new IOException("The audio engine was lost", e);
        }
        var left = deadline - DateTime.UtcNow;
        if (left < TimeSpan.Zero || !((IAsyncResult)waiting.Task).AsyncWaitHandle.WaitOne(left)) // doesn't throw when the engine is lost meanwhile
        {
            _pending.TryRemove(id, out _);
            Lose(connection, $"it didn't answer {request.Op} within {timeout.TotalSeconds:0.#} s");
            throw new TimeoutException($"The audio engine didn't answer {request.Op}");
        }
        EngineReply reply;
        try { reply = waiting.Task.Result; }
        catch (AggregateException e) { throw new IOException("The audio engine was lost", e.InnerException); }
        if (reply.Error is { } error)
            throw new InvalidOperationException(error);
        return reply;
    }

    void TrySend(EngineRequest request)
    {
        try { Send(request, _timings.RequestTimeout); }
        catch (Exception e) { Log.Warn($"Couldn't send {request.Op} to the audio engine", e); }
    }

    public IReadOnlyList<string> Apply(IEnumerable<ChannelRoute> routes)
    {
        try
        {
            return Send(new EngineRequest(0, EngineOp.Apply) { Routes = routes.ToList() }, _timings.ApplyTimeout).Lines ?? [];
        }
        catch (Exception e)
        {
            return [$"The audio engine couldn't apply the routes: {e.Message}"];
        }
    }

    public void SetMix(Channel channel, ChannelMix mix)
    {
        lock (_lock)
            _mixes[channel] = mix;
        if (IsAvailable || ProcessId is not null)
            TrySend(new EngineRequest(0, EngineOp.SetMix) { Channel = channel, Mix = mix });
    }

    public void SetVoiceSound(SoundSettings sound)
    {
        lock (_lock)
            _voiceSound = sound;
        if (IsAvailable || ProcessId is not null)
            TrySend(new EngineRequest(0, EngineOp.SetVoiceSound) { Sound = sound });
    }

    public IReadOnlyList<string> Describe()
    {
        try { return Send(new EngineRequest(0, EngineOp.Describe), _timings.RequestTimeout).Lines ?? []; }
        catch (Exception e) { return [$"Audio engine: {e.Message}"]; }
    }

    public IReadOnlyList<ChannelStats> Stats()
    {
        try { return Send(new EngineRequest(0, EngineOp.Stats), _timings.RequestTimeout).Stats ?? []; }
        catch (Exception) { return []; }
    }

    /// <summary>The engine process's own numbers, or null if none is running.</summary>
    public EngineHealth? Health()
    {
        try { return Send(new EngineRequest(0, EngineOp.Health), _timings.RequestTimeout).Health; }
        catch (Exception) { return null; }
    }

    public void Dispose()
    {
        Connection? connection;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _available = false;
            connection = _connection;
            _connection = null;
        }
        // Let a check that is already running finish before its engine is torn down (bounded, in case it is this thread).
        using (var drained = new ManualResetEvent(false))
            if (_check.Dispose(drained))
                drained.WaitOne(TimeSpan.FromSeconds(1));
        connection?.Process.Dispose(); // closes the pipe; the engine exits by itself
    }

    sealed class Connection(IEngineProcess process)
    {
        public IEngineProcess Process { get; } = process;
        public Lock Writing { get; } = new();
    }
}
