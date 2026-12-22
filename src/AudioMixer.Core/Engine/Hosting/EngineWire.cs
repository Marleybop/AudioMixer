using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using AudioMixer.Core.Sonar;

namespace AudioMixer.Core.Engine.Hosting;

public enum EngineOp
{
    Apply,
    SetMix,
    SetVoiceSound,
    Describe,
    Stats,
    Health,
}

/// <summary>A command to the engine process. Only the fields its <see cref="Op"/> needs are set.</summary>
public sealed record EngineRequest(int Id, EngineOp Op)
{
    public List<ChannelRoute>? Routes { get; init; }
    public Channel Channel { get; init; }
    public ChannelMix? Mix { get; init; }
    public SoundSettings? Sound { get; init; }
}

/// <summary>
/// From the engine process: the answer to request <see cref="Id"/>, or, with Id 0, an event (<see cref="Event"/>).
/// </summary>
public sealed record EngineReply(int Id)
{
    public const string ReadyEvent = "ready";
    public const string FaultedEvent = "faulted";

    public string? Event { get; init; }
    public string? Error { get; init; }
    public List<string>? Lines { get; init; }
    public List<ChannelStats>? Stats { get; init; }
    public EngineHealth? Health { get; init; }
    public bool CanCancelNoise { get; init; }
    public bool CanSpatialize { get; init; }
}

/// <summary>How the engine process itself is doing: its garbage collections show whether its steady state allocates.</summary>
public sealed record EngineHealth(int ProcessId, long Gen0, long Gen1, long Gen2, long WorkingSetBytes, double CpuSeconds, double UptimeSeconds);

/// <summary>Messages on the engine pipe: a 4-byte little-endian length, then that many bytes of UTF-8 JSON.</summary>
public static class EngineWire
{
    const int MaxMessageBytes = 16 * 1024 * 1024;

    public static readonly JsonSerializerOptions Json = new(SoundSettings.Json)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static void Write<T>(Stream stream, T message)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        stream.Write(header);
        stream.Write(body);
        stream.Flush();
    }

    /// <summary>The next message, or null once the other end has closed the pipe.</summary>
    public static T? Read<T>(Stream stream) where T : class
    {
        Span<byte> header = stackalloc byte[4];
        if (!ReadExactly(stream, header))
            return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxMessageBytes)
            throw new InvalidDataException($"Bad engine message length {length}");
        var body = new byte[length];
        if (!ReadExactly(stream, body))
            return null;
        return JsonSerializer.Deserialize<T>(body, Json) ?? throw new InvalidDataException("Empty engine message");
    }

    static bool ReadExactly(Stream stream, Span<byte> buffer)
    {
        var done = 0;
        while (done < buffer.Length)
        {
            var n = stream.Read(buffer[done..]);
            if (n == 0)
                return false;
            done += n;
        }
        return true;
    }
}
