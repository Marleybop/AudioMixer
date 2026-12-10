using AudioMixer.Core.Engine;
using AudioMixer.Core.Sonar;

namespace AudioMixer.Tests;

public class SmartVolumeProcessorTests
{
    const int Rate = 48000;

    static float[] Program(float amplitude, int seconds, int channels = 2)
    {
        // A mix of tones across the band, like music or game audio, so K-weighting has something to weigh.
        var x = new float[Rate * seconds * channels];
        for (var f = 0; f < Rate * seconds; f++)
        {
            var s = amplitude * (float)(0.5 * Math.Sin(2 * Math.PI * 110 * f / Rate) + 0.3 * Math.Sin(2 * Math.PI * 1000 * f / Rate)
                                        + 0.2 * Math.Sin(2 * Math.PI * 4000 * f / Rate));
            for (var ch = 0; ch < channels; ch++)
                x[f * channels + ch] = s;
        }
        return x;
    }

    static void Run(SmartVolumeProcessor sv, float[] audio)
    {
        for (var i = 0; i < audio.Length; i += 960)
            sv.Process(audio.AsSpan(i, Math.Min(960, audio.Length - i)));
    }

    [Fact]
    public void Measures_a_1kHz_tone_as_BS1770_says()
    {
        // BS.1770: a 1 kHz sine on one channel at amplitude A reads 20·log10(A) − 3.01 LUFS.
        var sv = new SmartVolumeProcessor(Rate, 1) { Amount = 0 };
        Run(sv, BiquadTests.Sine(1000, 1, 0.1f, Rate * 2));
        Assert.Equal(-23.0, sv.LoudnessLufs, 0.3);
    }

    [Fact]
    public void Brings_quiet_audio_up_to_the_target()
    {
        var sv = new SmartVolumeProcessor(Rate, 2) { TargetLufs = -18 };
        var audio = Program(0.06f, 20); // about −29 LUFS: needs about +11 dB, inside the ±12 dB limit
        Run(sv, audio);
        var settled = new SmartVolumeProcessor(Rate, 2) { Amount = 0 };
        Run(settled, audio.AsSpan(audio.Length - Rate * 4).ToArray());
        Assert.InRange(settled.LoudnessLufs, -20, -16);
    }

    [Fact]
    public void Turns_loud_audio_down_quickly()
    {
        var sv = new SmartVolumeProcessor(Rate, 2) { TargetLufs = -23 };
        Run(sv, Program(0.5f, 3));
        Assert.True(sv.GainDb < -6, $"gain {sv.GainDb:0.0} dB after 3 s");
    }

    [Fact]
    public void Never_corrects_more_than_12_dB()
    {
        var sv = new SmartVolumeProcessor(Rate, 2) { TargetLufs = -18 };
        Run(sv, Program(0.02f, 30)); // about −39 LUFS
        Assert.InRange(sv.GainDb, 11, 12);
    }

    [Fact]
    public void Leaves_silence_alone_and_does_nothing_at_amount_zero()
    {
        var sv = new SmartVolumeProcessor(Rate, 2);
        Run(sv, new float[Rate * 2 * 5]);
        Assert.Equal(0, sv.GainDb);

        var off = new SmartVolumeProcessor(Rate, 2) { Amount = 0 };
        var audio = Program(0.02f, 3);
        var copy = audio.ToArray();
        Run(off, audio);
        Assert.Equal(copy, audio);
    }

    [Theory]
    [InlineData(Loudness.Loud, -14)]
    [InlineData(Loudness.Balanced, -18)]
    [InlineData(Loudness.Quiet, -23)]
    public void Sonar_presets_map_to_targets(Loudness loudness, float lufs) =>
        Assert.Equal(lufs, SmartVolumeProcessor.TargetFor(loudness));

    [Fact]
    public void Channel_processor_applies_smart_volume_when_it_is_on()
    {
        var sound = SoundSettings.Flat(Channel.Game);
        sound.SmartVolume = new AudioMixer.Core.Sonar.SmartVolume { Enabled = true, VolumeLevel = 1, Loudness = Loudness.Balanced };
        var processor = new ChannelProcessor(Rate, 2) { Mix = new ChannelMix(sound) };
        var audio = Program(0.02f, 10);
        for (var i = 0; i < audio.Length; i += 960)
            processor.Process(audio.AsSpan(i, 960));
        Assert.True(BiquadTests.Rms(audio.AsSpan(audio.Length - Rate * 2)) > 2 * BiquadTests.Rms(Program(0.02f, 1)));
    }

    [Fact]
    public void A_voice_channel_processor_leaves_EQ_to_the_voice_chain()
    {
        var sound = SoundSettings.Flat(Channel.Chat);
        sound.ParametricEQ.Filters[0] = new EqFilter(true, 1000, FilterType.Peaking, 12, 1);
        var processor = new ChannelProcessor(Rate, 1) { Voice = true, Mix = new ChannelMix(sound) };
        var audio = BiquadTests.Sine(1000, 1, 0.1f, 4800);
        var copy = audio.ToArray();
        processor.Process(audio);
        Assert.Equal(copy, audio);
    }
}

public class SonarBoostShapeTests
{
    /// <summary>Sonar's response, measured through its APO (eq-compare, 2026-12-09), at +6 dB on each boost.</summary>
    [Theory]
    [InlineData("bass", 40, 2.8)]
    [InlineData("bass", 150, 3.1)]
    [InlineData("voice", 1000, 3.7)]
    [InlineData("voice", 4000, 3.8)]
    [InlineData("treble", 4000, 2.7)]
    [InlineData("treble", 12000, 4.2)]
    public void Boosts_match_Sonars_measured_shape(string boost, double frequency, double sonarDb)
    {
        var s = SoundSettings.Flat(Channel.Game);
        s.BassBoostState = new Effect(boost == "bass", 6);
        s.VoiceClarityState = new Effect(boost == "voice", 6);
        s.TrebleBoostState = new Effect(boost == "treble", 6);
        var db = s.BoostFilters().Where(f => f.Enabled)
            .Sum(f => BiquadCoefficients.For(f.Type, f.Frequency, f.QFactor, f.Gain, 48000).ResponseDb(frequency, 48000));
        Assert.Equal(sonarDb, db, 0.4);
    }
}
