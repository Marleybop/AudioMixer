using AudioMixer.Core.Engine;
using AudioMixer.Core.Sonar;

namespace AudioMixer.Tests;

/// <summary>Runs the real DeepFilterNet library. Skipped when tools/build-native.ps1 hasn't been run.</summary>
public class DeepFilterTests
{
    const int Rate = 48000;

    static DeepFilterSuppressor Load()
    {
        var suppressor = DeepFilterSuppressor.TryCreate();
        if (suppressor is null)
            Assert.Skip("Noise cancelling isn't built (run tools/build-native.ps1).");
        return suppressor;
    }

    static float[] Noise(int samples, float amplitude, int seed = 1)
    {
        var random = new Random(seed);
        return Enumerable.Range(0, samples).Select(_ => (float)(random.NextDouble() * 2 - 1) * amplitude).ToArray();
    }

    /// <summary>Real speech from Windows' speech synthesiser, at 48 kHz mono, peaking around <paramref name="peak"/>.</summary>
    static float[] Speech(float peak)
    {
        using var stream = new MemoryStream();
        using (var synth = new System.Speech.Synthesis.SpeechSynthesizer())
        {
            synth.SetOutputToAudioStream(stream, new System.Speech.AudioFormat.SpeechAudioFormatInfo(
                Rate, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono));
            synth.Speak("The quick brown fox jumps over the lazy dog. Can you hear me clearly over the fan noise?");
        }
        var bytes = stream.ToArray();
        var samples = new float[bytes.Length / 2];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = BitConverter.ToInt16(bytes, i * 2) / 32768f;
        var max = samples.Max(Math.Abs);
        return samples.Select(s => s / max * peak).ToArray();
    }

    [Fact]
    public void Reports_its_frame_and_rate()
    {
        using var suppressor = Load();
        Assert.Equal(48000, suppressor.SampleRate);
        Assert.Equal(480, suppressor.FrameSize);
        Assert.InRange(suppressor.LatencySamples, 0, 3 * 480);
    }

    [Fact]
    public void Steady_noise_is_removed()
    {
        using var suppressor = Load();
        var processor = new VoiceProcessor(Rate, suppressor) { Sound = Settings(1) };
        var noise = Noise(Rate * 3, 0.03f);
        var before = BiquadTests.Rms(noise.AsSpan(Rate * 2));
        processor.Process(noise);
        var after = BiquadTests.Rms(noise.AsSpan(Rate * 2));
        Assert.True(20 * Math.Log10(after / before) < -20, $"noise only went down {20 * Math.Log10(after / before):0.0} dB");
    }

    [Fact]
    public void A_voice_in_noise_keeps_most_of_its_level()
    {
        using var suppressor = Load();
        var processor = new VoiceProcessor(Rate, suppressor) { Sound = Settings(1) };
        var speech = Speech(0.3f);
        var noisy = speech.Zip(Noise(speech.Length, 0.01f), (v, n) => v + n).ToArray();
        processor.Process(noisy);
        // Compare with the speech shifted by the model's delay.
        var delay = processor.LatencySamples;
        var change = 20 * Math.Log10(BiquadTests.Rms(noisy.AsSpan(delay)) / BiquadTests.Rms(speech.AsSpan(0, speech.Length - delay)));
        Assert.InRange(change, -6, 2);
    }

    [Fact]
    public void Lower_strength_leaves_more_noise()
    {
        using var strong = Load();
        using var gentle = Load();
        var a = Noise(Rate * 3, 0.03f);
        var b = Noise(Rate * 3, 0.03f);
        new VoiceProcessor(Rate, strong) { Sound = Settings(1) }.Process(a);
        new VoiceProcessor(Rate, gentle) { Sound = Settings(0) }.Process(b);
        Assert.True(BiquadTests.Rms(b.AsSpan(Rate * 2)) > 2 * BiquadTests.Rms(a.AsSpan(Rate * 2)));
    }

    static SoundSettings Settings(float strength)
    {
        var s = SoundSettings.Flat(Channel.Mic);
        s.NoiseCancelingState = new Effect(true, strength);
        return s;
    }
}
