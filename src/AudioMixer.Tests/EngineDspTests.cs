using AudioMixer.Core.Engine;
using AudioMixer.Core.Sonar;

namespace AudioMixer.Tests;

public class BiquadTests
{
    const double Rate = 48000;

    [Theory]
    [InlineData(1000, 6)]
    [InlineData(100, -9)]
    [InlineData(8000, 12)]
    public void Peaking_band_has_its_gain_at_its_frequency(double frequency, double gainDb)
    {
        var c = BiquadCoefficients.For(FilterType.Peaking, frequency, 1.0, gainDb, Rate);
        Assert.Equal(gainDb, c.ResponseDb(frequency, Rate), 0.01);
        Assert.Equal(0, c.ResponseDb(frequency * 20 > Rate / 2 ? frequency / 40 : frequency * 20, Rate), 0.5);
    }

    [Fact]
    public void Shelves_reach_their_gain_far_from_the_corner()
    {
        var low = BiquadCoefficients.For(FilterType.LowShelf, 200, 0.7071, 6, Rate);
        Assert.Equal(6, low.ResponseDb(20, Rate), 0.2);
        Assert.Equal(0, low.ResponseDb(10000, Rate), 0.2);

        var high = BiquadCoefficients.For(FilterType.HighShelf, 4000, 0.7071, -6, Rate);
        Assert.Equal(-6, high.ResponseDb(20000, Rate), 0.3);
        Assert.Equal(0, high.ResponseDb(100, Rate), 0.2);
    }

    [Fact]
    public void Low_and_high_pass_are_3dB_down_at_the_corner()
    {
        Assert.Equal(-3.01, BiquadCoefficients.For(FilterType.LowPass, 1000, 0.7071, 0, Rate).ResponseDb(1000, Rate), 0.05);
        Assert.Equal(-3.01, BiquadCoefficients.For(FilterType.HighPass, 1000, 0.7071, 0, Rate).ResponseDb(1000, Rate), 0.05);
    }

    [Fact]
    public void Notch_removes_its_frequency_and_allpass_changes_no_level()
    {
        Assert.True(BiquadCoefficients.For(FilterType.Notch, 1000, 2, 0, Rate).ResponseDb(1000, Rate) < -60);
        var allPass = BiquadCoefficients.For(FilterType.AllPass, 1000, 2, 0, Rate);
        foreach (var f in new[] { 50.0, 1000, 15000 })
            Assert.Equal(0, allPass.ResponseDb(f, Rate), 0.01);
    }

    [Fact]
    public void Flat_and_bypassed_bands_are_identity()
    {
        Assert.True(BiquadCoefficients.For(FilterType.Peaking, 1000, 1, 0, Rate).IsIdentity);
        Assert.True(BiquadCoefficients.For(FilterType.Bypass, 1000, 1, 12, Rate).IsIdentity);
    }

    [Fact]
    public void Filter_matches_its_predicted_response_on_a_sine()
    {
        var biquad = new Biquad(1) { Coefficients = BiquadCoefficients.For(FilterType.Peaking, 1000, 1, 6, Rate) };
        var sine = Sine(1000, 1, 0.25f, 48000);
        biquad.Process(sine, 1);
        var settled = sine.AsSpan(24000);
        Assert.Equal(6, 20 * Math.Log10(Rms(settled) / (0.25 / Math.Sqrt(2))), 0.05);
    }

    internal static float[] Sine(double frequency, int channels, float amplitude, int frames)
    {
        var buffer = new float[frames * channels];
        for (var f = 0; f < frames; f++)
            for (var ch = 0; ch < channels; ch++)
                buffer[f * channels + ch] = amplitude * (float)Math.Sin(2 * Math.PI * frequency * f / Rate);
        return buffer;
    }

    internal static double Rms(ReadOnlySpan<float> x)
    {
        double sum = 0;
        foreach (var v in x)
            sum += v * v;
        return Math.Sqrt(sum / x.Length);
    }
}

public class ChannelProcessorTests
{
    [Fact]
    public void Default_mix_passes_audio_through_untouched()
    {
        var processor = new ChannelProcessor(48000, 2);
        var audio = BiquadTests.Sine(440, 2, 0.5f, 4800);
        var copy = audio.ToArray();
        processor.Process(audio);
        Assert.Equal(copy, audio);
    }

    [Fact]
    public void Mute_ramps_to_silence_within_one_block()
    {
        var processor = new ChannelProcessor(48000, 2) { Mix = new ChannelMix(null, Muted: true) };
        var audio = Enumerable.Repeat(0.5f, 960).ToArray();
        processor.Process(audio);
        Assert.True(audio[0] > 0.49f);          // starts where it was: no click
        Assert.Equal(0, audio[^1]);
        audio = Enumerable.Repeat(0.5f, 960).ToArray();
        processor.Process(audio);
        Assert.All(audio, s => Assert.Equal(0, s));
    }

    [Fact]
    public void Volume_ChatMix_and_volume_boost_multiply()
    {
        var sound = SoundSettings.Flat(Channel.Game);
        sound.GeneralGain = 6;
        var processor = new ChannelProcessor(48000, 1) { Mix = new ChannelMix(sound, Volume: 0.5f, ChatMixGain: 0.5f) };
        processor.Process(new float[480]); // ramp
        var audio = Enumerable.Repeat(1f, 480).ToArray();
        processor.Process(audio);
        Assert.Equal(0.25f * MathF.Pow(10, 6 / 20f), audio[^1], 0.0001f);
    }

    [Fact]
    public void Eq_band_is_applied_and_switching_the_channel_off_bypasses_it()
    {
        var sound = SoundSettings.Flat(Channel.Game);
        sound.ParametricEQ.Filters[0] = new EqFilter(true, 1000, FilterType.Peaking, 6, 1);
        var processor = new ChannelProcessor(48000, 1) { Mix = new ChannelMix(sound) };
        var audio = BiquadTests.Sine(1000, 1, 0.25f, 48000);
        processor.Process(audio);
        Assert.Equal(6, 20 * Math.Log10(BiquadTests.Rms(audio.AsSpan(24000)) / (0.25 / Math.Sqrt(2))), 0.05);

        var off = sound.Clone();
        off.GlobalEnableState = false;
        processor.Mix = new ChannelMix(off);
        audio = BiquadTests.Sine(1000, 1, 0.25f, 48000);
        var copy = audio.ToArray();
        processor.Process(audio);
        Assert.Equal(copy, audio);
    }

    [Fact]
    public void Bass_boost_raises_80Hz()
    {
        var sound = SoundSettings.Flat(Channel.Game);
        sound.BassBoostState = new Effect(true, 6);
        var processor = new ChannelProcessor(48000, 1) { Mix = new ChannelMix(sound) };
        var audio = BiquadTests.Sine(80, 1, 0.25f, 96000);
        processor.Process(audio);
        Assert.Equal(6, 20 * Math.Log10(BiquadTests.Rms(audio.AsSpan(48000)) / (0.25 / Math.Sqrt(2))), 0.1);
    }
}

public class EngineBufferTests
{
    [Fact]
    public void Ring_keeps_order_across_the_wrap()
    {
        var ring = new AudioRing(2, 8);
        var read = new float[8];
        for (var round = 0; round < 5; round++)
        {
            var data = Enumerable.Range(round * 10, 6).Select(i => (float)i).ToArray(); // 3 frames
            ring.Write(data);
            Assert.Equal(3, ring.AvailableFrames);
            Assert.Equal(3, ring.Peek(read, 0, 3));
            Assert.Equal(data, read[..6]);
            ring.Skip(3);
        }
        Assert.Equal(0, ring.Overflows);
    }

    [Fact]
    public void Ring_drops_what_does_not_fit_and_counts_it()
    {
        var ring = new AudioRing(1, 4);
        ring.Write(new float[6]);
        Assert.Equal(4, ring.AvailableFrames);
        Assert.Equal(1, ring.Overflows);
    }

    [Fact]
    public void Downmix_folds_7_1_to_stereo_and_back()
    {
        float[] frame = [1, 0, 1, 1, 1, 0, 0, 1]; // FL, FC, LFE, BL on the left side; SR on the right
        var stereo = new float[2];
        Downmix.ToStereo(frame, 8, stereo);
        Assert.Equal(1 + 0.7071f + 0.7071f, stereo[0], 0.001f);
        Assert.Equal(0.7071f + 0.7071f, stereo[1], 0.001f);

        var six = new float[6];
        Downmix.FromStereo([0.5f, -0.5f], six, 6);
        Assert.Equal([0.5f, -0.5f, 0, 0, 0, 0], six);
    }

    [Fact]
    public void Limiter_is_transparent_below_the_knee_and_never_exceeds_full_scale()
    {
        float[] samples = [0.5f, -0.8f, 0.95f, -3f, 100f];
        Limiter.Process(samples);
        Assert.Equal(0.5f, samples[0]);
        Assert.Equal(-0.8f, samples[1]);
        Assert.All(samples, s => Assert.InRange(Math.Abs(s), 0, 1f));
        Assert.True(samples[2] < 0.95f && samples[2] > 0.89f);
    }
}

public class DriftReaderTests
{
    const int Block = 480; // 10 ms at 48 kHz

    [Fact]
    public void Waits_for_the_margin_then_plays_the_input_unchanged()
    {
        var ring = new AudioRing(2, 48000);
        var reader = new DriftReader(ring, targetFrames: 960, maxFramesPerRead: Block);
        var output = new float[Block * 2];

        ring.Write(Ramp(0, 480));
        Assert.False(reader.Read(output)); // not enough buffered yet: silence
        Assert.All(output, s => Assert.Equal(0, s));

        ring.Write(Ramp(480, 960));
        Assert.True(reader.Read(output));
        Assert.Equal(1.0, reader.Ratio, 0.001);
        // At ratio 1 the output frames are the input frames.
        Assert.Equal(0f, output[0], 0.001f);
        Assert.Equal(100f, output[2 * 100], 0.001f);
    }

    [Theory]
    [InlineData(1.001)]  // capture clock 0.1 % fast
    [InlineData(0.999)]  // capture clock 0.1 % slow
    public void Keeps_the_buffer_near_its_target_when_the_clocks_differ(double captureSpeed)
    {
        var ring = new AudioRing(2, 48000);
        var reader = new DriftReader(ring, targetFrames: 960, maxFramesPerRead: Block);
        var output = new float[Block * 2];
        double owed = 0;
        var fill = 0;
        for (var i = 0; i < 6000; i++) // 60 s
        {
            owed += Block * captureSpeed;
            var frames = (int)owed;
            owed -= frames;
            ring.Write(new float[frames * 2]);
            fill = ring.AvailableFrames; // what the reader sees
            reader.Read(output);
        }
        Assert.InRange(fill, 960 - 120, 960 + 120);
        Assert.Equal(0, reader.Underruns);
        Assert.Equal(0, reader.Resyncs);
        Assert.Equal(captureSpeed, reader.Ratio, 0.0003);
    }

    [Fact]
    public void A_quiet_channel_goes_silent_and_restarts_with_the_full_margin()
    {
        var ring = new AudioRing(2, 48000);
        var reader = new DriftReader(ring, targetFrames: 960, maxFramesPerRead: Block);
        var output = new float[Block * 2];
        ring.Write(new float[2000 * 2]);
        Assert.True(reader.Read(output));
        while (reader.Read(output)) { }       // drains, then stops
        Assert.False(reader.IsPlaying);
        ring.Write(new float[200 * 2]);
        Assert.False(reader.Read(output));   // below the margin: still waiting
        ring.Write(new float[800 * 2]);
        Assert.True(reader.Read(output));
    }

    [Fact]
    public void A_backlog_after_a_stall_is_dropped()
    {
        var ring = new AudioRing(2, 48000);
        var reader = new DriftReader(ring, targetFrames: 960, maxFramesPerRead: Block);
        ring.Write(new float[960 * 2]);
        reader.Read(new float[Block * 2]);   // playing
        ring.Write(new float[10000 * 2]);     // a stalled reader comes back to a backlog
        reader.Read(new float[Block * 2]);
        Assert.Equal(1, reader.Resyncs);
        Assert.InRange(ring.AvailableFrames, 400, 960);
    }

    static float[] Ramp(int from, int to)
    {
        var data = new float[(to - from) * 2];
        for (var i = from; i < to; i++)
            data[(i - from) * 2] = data[(i - from) * 2 + 1] = i;
        return data;
    }
}

public class MixBusTests
{
    [Fact]
    public void Sums_its_inputs_and_applies_each_channel_mix()
    {
        var bus = new MixBus(48000, 480);
        var a = Input(bus, 0.2f, new ChannelMix(null));
        var b = Input(bus, 0.3f, new ChannelMix(null, Volume: 0.5f));
        var output = new float[480 * 2];
        bus.Read(output); // ramps b's gain towards 0.5
        a.ring.Write(Enumerable.Repeat(0.2f, 960 * 2).ToArray());
        b.ring.Write(Enumerable.Repeat(0.3f, 960 * 2).ToArray());
        bus.Read(output);
        Assert.Equal(0.2f + 0.15f, output[^1], 0.001f);
        Assert.True(bus.Inputs[0].Peak > 0);
    }

    static (AudioRing ring, BusInput input) Input(MixBus bus, float level, ChannelMix mix)
    {
        var ring = new AudioRing(2, 48000);
        ring.Write(Enumerable.Repeat(level, 960 * 2).ToArray());
        var processor = new ChannelProcessor(48000, 2) { Mix = mix };
        var input = new BusInput("test", new DriftReader(ring, 960, 480), processor);
        bus.Add(input);
        return (ring, input);
    }
}
