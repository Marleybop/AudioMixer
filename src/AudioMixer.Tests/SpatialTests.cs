using AudioMixer.Core.Engine;
using AudioMixer.Core.Sonar;

namespace AudioMixer.Tests;

/// <summary>Runs Valve's Steam Audio. Skipped when tools/build-native.ps1 hasn't fetched it.</summary>
public class SpatialTests
{
    const int Rate = 48000;

    static SpatialRenderer Load(SoundSettings? sound)
    {
        var renderer = SpatialRenderer.TryCreate(Rate);
        if (renderer is null)
            Assert.Skip("Steam Audio isn't installed (run tools/build-native.ps1).");
        renderer.Sound = sound;
        return renderer;
    }

    static SoundSettings Spatial(bool on = true)
    {
        var s = SoundSettings.Flat(Channel.Game);
        s.VirtualSurroundState = on;
        s.FormFactor = SpatialMode.Headphones;
        return s;
    }

    /// <summary>Noise on one speaker of a 7.1 stream, rendered; returns (left, right) RMS of the settled output.</summary>
    static (double Left, double Right) RenderOne(SpatialRenderer renderer, int speaker)
    {
        var random = new Random(3);
        const int frames = Rate;
        var input = new float[frames * 8];
        for (var f = 0; f < frames; f++)
            input[f * 8 + speaker] = (float)(random.NextDouble() * 2 - 1) * 0.1f;
        var stereo = new float[frames * 2];
        for (var i = 0; i < frames; i += 480)
            Assert.True(renderer.Render(input.AsSpan(i * 8, 480 * 8), 8, stereo.AsSpan(i * 2, 480 * 2)));
        var left = stereo.Where((_, i) => i % 2 == 0).Skip(Rate / 2).ToArray();
        var right = stereo.Where((_, i) => i % 2 == 1).Skip(Rate / 2).ToArray();
        return (BiquadTests.Rms(left), BiquadTests.Rms(right));
    }

    [Theory]
    [InlineData(0, true)]   // front left
    [InlineData(6, true)]   // side left
    [InlineData(1, false)]  // front right
    [InlineData(7, false)]  // side right
    public void A_speaker_on_one_side_is_louder_in_that_ear(int speaker, bool left)
    {
        using var renderer = Load(Spatial());
        var (l, r) = RenderOne(renderer, speaker);
        var difference = 20 * Math.Log10(l / r);
        Assert.True(left ? difference > 3 : difference < -3, $"left/right difference {difference:0.0} dB");
    }

    [Fact]
    public void The_side_speaker_is_further_to_the_side_than_the_front_one()
    {
        using var renderer = Load(Spatial());
        var (fl, fr) = RenderOne(renderer, 0);
        var (sl, sr) = RenderOne(renderer, 6);
        Assert.True(20 * Math.Log10(sl / sr) > 20 * Math.Log10(fl / fr));
    }

    [Fact]
    public void Moving_a_speaker_moves_the_sound()
    {
        var sound = Spatial();
        sound.VirtualSurroundChannels.FrontLeft.Position = -60; // front left moved over to the right
        using var renderer = Load(sound);
        var (l, r) = RenderOne(renderer, 0);
        Assert.True(r > l);
    }

    [Fact]
    public void Off_or_set_for_speakers_it_leaves_the_fold_down_to_the_caller()
    {
        using var off = Load(Spatial(on: false));
        Assert.False(off.Render(new float[480 * 8], 8, new float[480 * 2]));

        var speakers = Spatial();
        speakers.FormFactor = SpatialMode.Speakers;
        using var forSpeakers = Load(speakers);
        Assert.False(forSpeakers.Render(new float[480 * 8], 8, new float[480 * 2]));
    }
}

public class SpatialCostTests
{
    [Fact]
    public void Renders_7_1_well_under_real_time()
    {
        var renderer = SpatialRenderer.TryCreate(48000);
        if (renderer is null)
            Assert.Skip("Steam Audio isn't installed (run tools/build-native.ps1).");
        using (renderer)
        {
            var s = SoundSettings.Flat(Channel.Game);
            s.VirtualSurroundState = true;
            renderer.Sound = s;
            var input = new float[960 * 8];
            new Random(1).NextBytes(new byte[1]);
            for (var i = 0; i < input.Length; i++)
                input[i] = (float)Math.Sin(i * 0.01) * 0.1f;
            var stereo = new float[960 * 2];
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (var block = 0; block < 500; block++) // 10 s of audio at 48 kHz
                renderer.Render(input, 8, stereo);
            var share = watch.Elapsed.TotalSeconds / 10;
            TestContext.Current.SendDiagnosticMessage($"Spatial audio, 7.1 at 48 kHz: {share * 100:0.0} % of one core");
            Assert.True(share < 0.15, $"{share * 100:0.0} % of one core");
        }
    }
}
