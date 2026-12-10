namespace AudioMixer.Core.Engine;

/// <summary>One channel feeding a bus: where its audio comes from and how it's shaped.</summary>
public sealed class BusInput(string name, DriftReader reader, ChannelProcessor processor)
{
    public string Name { get; } = name;
    public DriftReader Reader { get; } = reader;
    public ChannelProcessor Processor { get; } = processor;

    /// <summary>Peak level of the last block after processing, 0…1+ (for the level meters).</summary>
    public float Peak { get; internal set; }
}

/// <summary>
/// Mixes every channel that plays on one output device into one stereo stream, then keeps it below full scale. Called
/// from that device's render thread; inputs can be added or removed from any thread without stopping it.
/// </summary>
public sealed class MixBus
{
    readonly float[] _scratch;
    BusInput[] _inputs = [];

    public MixBus(int sampleRate, int maxFramesPerRead)
    {
        SampleRate = sampleRate;
        MaxFramesPerRead = maxFramesPerRead;
        _scratch = new float[maxFramesPerRead * 2];
    }

    public const int Channels = 2;

    public int SampleRate { get; }

    public int MaxFramesPerRead { get; }

    public IReadOnlyList<BusInput> Inputs => Volatile.Read(ref _inputs);

    public void Add(BusInput input)
    {
        lock (_scratch)
            Volatile.Write(ref _inputs, [.. _inputs, input]);
    }

    public void Remove(BusInput input)
    {
        lock (_scratch)
            Volatile.Write(ref _inputs, _inputs.Where(i => i != input).ToArray());
    }

    /// <summary>Fills <paramref name="output"/> with interleaved stereo. Never allocates.</summary>
    public void Read(Span<float> output)
    {
        output.Clear();
        var inputs = Volatile.Read(ref _inputs);
        var remaining = output;
        while (!remaining.IsEmpty)
        {
            var block = remaining[..Math.Min(remaining.Length, _scratch.Length)];
            foreach (var input in inputs)
            {
                var temp = _scratch.AsSpan(0, block.Length);
                if (!input.Reader.Read(temp))
                {
                    input.Peak = 0;
                    continue;
                }
                input.Processor.Process(temp);
                var peak = 0f;
                for (var i = 0; i < temp.Length; i++)
                {
                    block[i] += temp[i];
                    peak = Math.Max(peak, Math.Abs(temp[i]));
                }
                input.Peak = peak;
            }
            Limiter.Process(block);
            remaining = remaining[block.Length..];
        }
    }
}

/// <summary>
/// A safety limiter: leaves everything below −1 dBFS alone and bends louder peaks smoothly towards full scale, so boosted
/// or summed channels never hard-clip. (A proper look-ahead limiter comes with smart volume.)
/// </summary>
public static class Limiter
{
    const float Knee = 0.891f; // −1 dBFS

    public static void Process(Span<float> samples)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            var x = samples[i];
            var a = Math.Abs(x);
            if (a <= Knee)
                continue;
            var over = (a - Knee) / (1 - Knee);
            samples[i] = MathF.CopySign(Knee + (1 - Knee) * MathF.Tanh(over), x);
        }
    }
}
