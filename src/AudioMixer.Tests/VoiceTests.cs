using AudioMixer.Core.Engine;
using AudioMixer.Core.Sonar;

namespace AudioMixer.Tests;

public class NoiseGateTests
{
    const int Rate = 48000;

    static float[] Tone(float amplitude, int samples) => BiquadTests.Sine(1000, 1, amplitude, samples);

    [Fact]
    public void Quiet_noise_is_cut_and_speech_passes()
    {
        var gate = new NoiseGate(Rate) { ThresholdDb = -40 };
        var quiet = Tone(0.003f, Rate);          // about −50 dBFS
        gate.Process(quiet, 1);
        Assert.True(BiquadTests.Rms(quiet.AsSpan(Rate * 3 / 4)) < 0.003 / Math.Sqrt(2) * 0.01); // closed: down 40+ dB
        Assert.False(gate.IsOpen);

        var loud = Tone(0.1f, Rate / 2);          // −20 dBFS
        gate.Process(loud, 1);
        Assert.True(gate.IsOpen);
        Assert.Equal(0.1 / Math.Sqrt(2), BiquadTests.Rms(loud.AsSpan(Rate / 4)), 0.002);
    }

    [Fact]
    public void Holds_open_briefly_after_a_word_ends()
    {
        var gate = new NoiseGate(Rate) { ThresholdDb = -40 };
        gate.Process(Tone(0.1f, Rate / 4), 1);
        var tail = Tone(0.003f, Rate / 20);       // 50 ms of quiet: still inside the 100 ms hold
        gate.Process(tail, 1);
        Assert.True(gate.IsOpen);
    }

    [Fact]
    public void Automatic_threshold_follows_the_room()
    {
        var gate = new NoiseGate(Rate) { Automatic = true, OffsetDb = 6 };
        var room = Tone(0.01f, Rate * 10);        // steady −40 dBFS background for 10 s
        gate.Process(room, 1);
        Assert.InRange(gate.NoiseFloorDb, -46, -38);
        Assert.False(gate.IsOpen);
        var speech = Tone(0.1f, Rate / 4);
        gate.Process(speech, 1);
        Assert.True(gate.IsOpen);
    }
}

public class CompressorTests
{
    [Fact]
    public void Static_curve_is_flat_below_and_ratio_above_the_knee()
    {
        var c = new Compressor(48000) { Amount = 0 };   // −20 dB, 2:1
        Assert.Equal(-40, c.StaticCurve(-40), 0.001);
        Assert.Equal(-20 + 10 / 2f, c.StaticCurve(-10), 0.001);
        Assert.True(c.StaticCurve(-20) < -20);          // inside the soft knee: already a little down
    }

    [Fact]
    public void Loud_and_quiet_speech_end_up_closer_together()
    {
        var loud = BiquadTests.Sine(300, 1, 0.5f, 48000);
        var quiet = BiquadTests.Sine(300, 1, 0.05f, 48000);
        new Compressor(48000) { Amount = 1 }.Process(loud, 1);
        new Compressor(48000) { Amount = 1 }.Process(quiet, 1);
        var before = 20 * Math.Log10(0.5 / 0.05);
        var after = 20 * Math.Log10(BiquadTests.Rms(loud.AsSpan(24000)) / BiquadTests.Rms(quiet.AsSpan(24000)));
        Assert.True(after < before / 2, $"spread was {before:0.0} dB, now {after:0.0} dB");
    }
}

public class VoiceProcessorTests
{
    sealed class HalfVolume(int frameSize) : INoiseSuppressor
    {
        public int SampleRate => 48000;
        public int FrameSize => frameSize;
        public int LatencySamples => 0;
        public int Frames { get; private set; }
        public float Strength { get; private set; } = -1;

        public void SetStrength(float amount) => Strength = amount;

        public void ProcessFrame(Span<float> frame)
        {
            Frames++;
            foreach (ref var s in frame)
                s *= 0.5f;
        }

        public void Dispose() { }
    }

    static SoundSettings Voice(Action<SoundSettings> change)
    {
        var s = SoundSettings.Flat(Channel.Mic);
        s.NoiseCancelingState = new Effect(false, 0.9f);
        change(s);
        return s;
    }

    [Fact]
    public void Says_when_it_would_change_nothing_so_stereo_can_stay_stereo()
    {
        var processor = new VoiceProcessor(48000) { Sound = Voice(_ => { }) };
        Assert.False(processor.Prepare());
        processor.Sound = Voice(s => s.VolumeStabilizerState = new Effect(true, 0.5f));
        Assert.True(processor.Prepare());
        processor.Sound = Voice(s => s.ParametricEQ.Filters[0] = new EqFilter(true, 1000, FilterType.Peaking, 3, 1));
        Assert.True(processor.Prepare());
    }

    [Fact]
    public void Flat_settings_pass_the_voice_through()
    {
        var processor = new VoiceProcessor(48000) { Sound = Voice(_ => { }) };
        var audio = BiquadTests.Sine(500, 1, 0.3f, 4800);
        var copy = audio.ToArray();
        processor.Process(audio);
        Assert.Equal(copy, audio);
    }

    [Fact]
    public void Noise_cancelling_runs_in_whole_frames_one_frame_late()
    {
        var suppressor = new HalfVolume(480);
        var processor = new VoiceProcessor(48000, suppressor) { Sound = Voice(s => s.NoiseCancelingState = new Effect(true, 1)) };
        var audio = Enumerable.Repeat(0.4f, 1000).ToArray();   // packets don't line up with frames
        processor.Process(audio);
        Assert.Equal(2, suppressor.Frames);
        Assert.Equal(0, audio[479]);         // first frame: nothing finished yet
        Assert.Equal(0.2f, audio[480], 0.0001f);
        Assert.Equal(480, processor.LatencySamples);
    }

    [Fact]
    public void Noise_cancelling_strength_goes_to_the_model()
    {
        var suppressor = new HalfVolume(480);
        var processor = new VoiceProcessor(48000, suppressor) { Sound = Voice(s => s.NoiseCancelingState = new Effect(true, 0.5f)) };
        processor.Process(new float[480]);
        Assert.Equal(0.5f, suppressor.Strength);
    }

    [Fact]
    public void Background_noise_reduction_uses_the_model_more_gently_when_ClearCast_is_off()
    {
        var suppressor = new HalfVolume(480);
        var processor = new VoiceProcessor(48000, suppressor)
        {
            Sound = Voice(s => { s.NoiseCancelingState = new Effect(false, 0.9f); s.NoiseReductionState = new Effect(true, 0.8f); }),
        };
        processor.Process(new float[960]);
        Assert.Equal(0.4f, suppressor.Strength, 0.0001f);
        Assert.Equal(2, suppressor.Frames);
    }

    [Fact]
    public void Without_a_suppressor_noise_cancelling_is_reported_unavailable_and_skipped()
    {
        var processor = new VoiceProcessor(48000) { Sound = Voice(s => s.NoiseCancelingState = new Effect(true, 1)) };
        Assert.False(processor.CanCancelNoise);
        var audio = Enumerable.Repeat(0.3f, 480).ToArray();
        processor.Process(audio);
        Assert.Equal(0.3f, audio[0]);
    }

    [Fact]
    public void A_broken_sample_never_reaches_the_suppressor()
    {
        var processor = new VoiceProcessor(48000, new HalfVolume(4)) { Sound = Voice(s => s.NoiseCancelingState = new Effect(true, 1)) };
        float[] audio = [float.NaN, 1, float.PositiveInfinity, 1, 0, 0, 0, 0];
        processor.Process(audio);
        Assert.All(audio, s => Assert.True(float.IsFinite(s)));
    }
}
