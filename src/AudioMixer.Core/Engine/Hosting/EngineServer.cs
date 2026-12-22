using System.Diagnostics;

namespace AudioMixer.Core.Engine.Hosting;

/// <summary>
/// The engine process's end of the pipe: answers the supervisor's requests with <paramref name="engine"/> and tells it
/// when the engine faults. One connection; <see cref="Run"/> returns when the supervisor closes it (or goes away).
/// </summary>
public sealed class EngineServer(IAudioEngine engine, Stream pipe)
{
    readonly Lock _writing = new();

    public void Run()
    {
        engine.Faulted += OnFaulted;
        try
        {
            Send(new EngineReply(0) { Event = EngineReply.ReadyEvent, CanCancelNoise = engine.CanCancelNoise, CanSpatialize = engine.CanSpatialize });
            while (EngineWire.Read<EngineRequest>(pipe) is { } request)
                Send(Handle(request));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The supervisor went away mid-message: same as it closing the pipe.
        }
        finally
        {
            engine.Faulted -= OnFaulted;
        }
    }

    EngineReply Handle(EngineRequest request)
    {
        try
        {
            switch (request.Op)
            {
                case EngineOp.Apply:
                    return new EngineReply(request.Id) { Lines = engine.Apply(request.Routes ?? []).ToList() };
                case EngineOp.SetMix:
                    engine.SetMix(request.Channel, request.Mix ?? ChannelMix.Default);
                    return new EngineReply(request.Id);
                case EngineOp.SetVoiceSound:
                    if (request.Sound is { } sound)
                        engine.SetVoiceSound(sound);
                    return new EngineReply(request.Id);
                case EngineOp.Describe:
                    return new EngineReply(request.Id) { Lines = engine.Describe().ToList() };
                case EngineOp.Stats:
                    return new EngineReply(request.Id) { Stats = engine.Stats().ToList() };
                case EngineOp.Health:
                    return new EngineReply(request.Id) { Health = ReadHealth() };
                default:
                    return new EngineReply(request.Id) { Error = $"Unknown request {request.Op}" };
            }
        }
        catch (Exception e)
        {
            return new EngineReply(request.Id) { Error = e.Message };
        }
    }

    static EngineHealth ReadHealth()
    {
        using var self = Process.GetCurrentProcess();
        return new EngineHealth(self.Id, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), self.WorkingSet64,
            self.TotalProcessorTime.TotalSeconds, (DateTime.Now - self.StartTime).TotalSeconds);
    }

    void OnFaulted(object? sender, EventArgs e)
    {
        try { Send(new EngineReply(0) { Event = EngineReply.FaultedEvent }); }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { } // closing: nobody to tell
    }

    void Send(EngineReply reply)
    {
        lock (_writing)
            EngineWire.Write(pipe, reply);
    }
}
