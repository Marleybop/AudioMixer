using System.Diagnostics;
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
    public void Ring_scores_how_late_each_write_came()
    {
        var ring = new AudioRing(2, 48000, 48000);
        var packet = new float[480 * 2];
        long T(double s) => (long)((s + 1) * System.Diagnostics.Stopwatch.Frequency);
        ring.Write(packet, T(0.00));
        ring.Write(packet, T(0.01));
        Assert.InRange(ring.TakeWorstLateFrames(), -2, 2);       // on time
        ring.Write(packet, T(0.045));                          // held up 25 ms
        ring.Write(packet, T(0.045));                          // the burst behind it
        Assert.InRange(ring.TakeWorstLateFrames(), 1198, 1202);
        Assert.Equal(0, ring.TakeWorstLateFrames());           // taking it resets it
        ring.Write(packet, T(1.0));                            // apps went quiet: not lateness
        Assert.Equal(0, ring.TakeWorstLateFrames());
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
    // Offset so no write is stamped 0, which the ring reads as "never written".
    static long Ticks(double seconds) => (long)((seconds + 1) * Stopwatch.Frequency);

    [Fact]
    public void Waits_for_its_target_then_plays_the_input_unchanged_after_a_fade_in()
    {
        var ring = new AudioRing(2, 48000, 48000);
        var reader = new DriftReader(ring, 48000, maxFramesPerRead: Block);
        var output = new float[Block * 2];

        ring.Write(Ramp(0, 480), Ticks(0));
        Assert.False(reader.Read(output, Ticks(0.001))); // not enough buffered yet: silence
        Assert.All(output, s => Assert.Equal(0, s));

        ring.Write(Ramp(480, 2000), Ticks(0.010));
        Assert.True(reader.Read(output, Ticks(0.011)));
        Assert.Equal(1.0, reader.Ratio, 0.001);
        // After the 5 ms fade-in the output frames are consecutive input frames.
        for (var f = 241; f < Block; f++)
            Assert.Equal(output[2 * (f - 1)] + 1, output[2 * f], 0.01f);
    }

    [Theory]
    [InlineData(1.0005)] // capture clock 500 ppm fast
    [InlineData(0.9995)] // capture clock 500 ppm slow
    public void Matches_the_capture_clock_and_holds_its_level(double captureSpeed)
    {
        var ring = new AudioRing(2, 48000);
        var reader = new DriftReader(ring, 48000, maxFramesPerRead: Block);
        var output = new float[Block * 2];
        double owed = 0;
        for (var i = 0; i < 12000; i++) // 120 s
        {
            owed += Block * captureSpeed;
            var frames = (int)owed;
            owed -= frames;
            ring.Write(new float[frames * 2], Ticks(i * 0.01));
            reader.Read(output, Ticks(i * 0.01 + 0.004));
        }
        Assert.Equal(0, reader.Underruns);
        Assert.Equal(0, reader.Resyncs);
        Assert.Equal(captureSpeed, reader.Ratio, 0.0001);
        // One read + half a packet + the 5 ms margin = 963 frames.
        Assert.InRange(reader.SmoothedFill, 963 - 48, 963 + 48);
    }

    [Fact]
    public void A_channel_whose_apps_stop_fades_out_and_counts_as_idle_not_a_fault()
    {
        var ring = new AudioRing(2, 48000);
        var reader = new DriftReader(ring, 48000, maxFramesPerRead: Block);
        var output = new float[Block * 2];
        var t = 0.0;
        for (var i = 0; i < 10; i++, t += 0.01) // 100 ms of audio in 10 ms packets, then the app stops
        {
            ring.Write(Enumerable.Repeat(0.5f, 480 * 2).ToArray(), Ticks(t));
            reader.Read(output, Ticks(t + 0.005));
        }
        var last = new float[output.Length];
        while (reader.IsPlaying)
        {
            reader.Read(output, Ticks(t += 0.01));
            if (!reader.IsPlaying) output.CopyTo(last);
        }
        for (var i = 0; i < 20; i++)
            reader.Read(output, Ticks(t += 0.01)); // stays quiet past the 100 ms decision
        Assert.Equal(0, reader.Underruns);
        Assert.Equal(1, reader.IdleStops);
        output = last;
        // The last block fades from the audio to silence: no step.
        Assert.True(Math.Abs(output[0]) <= 0.5f && output[^1] == 0);
        Assert.True(Math.Abs(output[2] - output[0]) < 0.02f);
    }

    [Fact]
    public void Running_dry_while_audio_still_arrives_is_an_underrun_and_widens_the_margin()
    {
        var ring = new AudioRing(2, 48000);
        var reader = new DriftReader(ring, 48000, maxFramesPerRead: Block);
        var output = new float[Block * 2];
        ring.Write(new float[2000 * 2], Ticks(0));
        Assert.True(reader.Read(output, Ticks(0.001)));
        var margin = reader.MarginFrames;
        // Packets keep coming but too small: the ring drains while capture is clearly still running.
        var t = 0.0;
        for (var i = 0; i < 40 && reader.Underruns == 0; i++)
        {
            t += 0.01;
            ring.Write(new float[100 * 2], Ticks(t));
            reader.Read(output, Ticks(t + 0.001));
        }
        Assert.Equal(1, reader.Underruns);
        Assert.True(reader.MarginFrames >= margin + 240);
    }

    [Fact]
    public void A_backlog_after_a_stall_is_dropped_without_a_step()
    {
        var ring = new AudioRing(2, 48000);
        var reader = new DriftReader(ring, 48000, maxFramesPerRead: Block);
        var output = new float[Block * 2];
        ring.Write(Enumerable.Repeat(0.25f, 2000 * 2).ToArray(), Ticks(0));
        reader.Read(output, Ticks(0.001));
        reader.Read(output, Ticks(0.002)); // past the fade-in
        ring.Write(Ramp(0, 10000), Ticks(0.003)); // a stalled reader comes back to a backlog
        reader.Read(output, Ticks(0.004));
        Assert.Equal(1, reader.Resyncs);
        Assert.InRange(ring.AvailableFrames, 700, 1800); // back near the target, not 10,000 frames behind
        Assert.Equal(0.25f, output[0], 0.02f); // starts where the old audio left off
    }

    [Fact]
    public void After_a_pause_the_old_sound_is_not_spliced_onto_the_new_one()
    {
        var ring = new AudioRing(2, 48000, 48000);
        var reader = new DriftReader(ring, 48000, maxFramesPerRead: Block);
        var output = new float[Block * 2];
        var t = 0.0;
        for (var i = 0; i < 10; i++, t += 0.01) // old sound at 0.5, then the app stops
        {
            ring.Write(Enumerable.Repeat(0.5f, 480 * 2).ToArray(), Ticks(t));
            reader.Read(output, Ticks(t + 0.005));
        }
        for (var i = 0; i < 30; i++)
            reader.Read(output, Ticks(t += 0.01));
        Assert.Equal(1, reader.IdleStops);
        Assert.Equal(0, ring.AvailableFrames); // the leftover was dropped

        var heard = new List<float>();
        for (var i = 0; i < 20; i++, t += 0.01) // new sound at -0.3
        {
            ring.Write(Enumerable.Repeat(-0.3f, 480 * 2).ToArray(), Ticks(t));
            if (reader.Read(output, Ticks(t + 0.005)))
                heard.AddRange(output.Where((_, k) => k % 2 == 0));
        }
        Assert.NotEmpty(heard);
        Assert.All(heard, x => Assert.InRange(x, -0.31f, 0.0001f)); // fades in to -0.3; never any of the old 0.5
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
        var input = new BusInput("test", new DriftReader(ring, 48000, 480), processor);
        bus.Add(input);
        return (ring, input);
    }
}
