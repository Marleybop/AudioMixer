using AudioMixer.Core.Engine;
using AudioMixer.Core.Sonar;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

/// <summary>
/// denoise &lt;in.wav&gt; &lt;out.wav&gt; [strength 0-1] [--add-noise level] — runs a recording through the mic's noise
/// cancelling and writes the result, to hear what it does. --add-noise mixes in fan-like noise first (and writes that
/// version next to the output as *-noisy.wav), for trying it on a clean recording.
/// </summary>
static class DenoiseCommand
{
    const int Rate = 48000;

    public static void Run(string[] args)
    {
        var files = args.Skip(1).Where(a => a.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)).ToList();
        if (files.Count < 2)
        {
            Console.WriteLine("Usage: denoise <in.wav> <out.wav> [strength 0-1] [--add-noise level]");
            return;
        }
        var strength = args.Skip(1).Select(a => float.TryParse(a, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : -1)
            .FirstOrDefault(v => v is >= 0 and <= 1, 1f);
        var noiseAt = Array.IndexOf(args, "--add-noise");
        var noiseLevel = noiseAt > 0 && noiseAt + 1 < args.Length && float.TryParse(args[noiseAt + 1],
            System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0f;

        using var suppressor = DeepFilterSuppressor.TryCreate();
        if (suppressor is null)
        {
            Console.WriteLine("Noise cancelling isn't built: run tools/build-native.ps1.");
            return;
        }

        var samples = ReadMono48k(files[0]);
        if (noiseLevel > 0)
        {
            AddFanNoise(samples, noiseLevel);
            var noisyPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(files[1]))!, Path.GetFileNameWithoutExtension(files[1]) + "-noisy.wav");
            Write(noisyPath, samples);
            Console.WriteLine($"Noisy version: {noisyPath}");
        }

        var sound = SoundSettings.Flat(Channel.Mic);
        sound.NoiseCancelingState = new Effect(true, strength);
        var processor = new VoiceProcessor(Rate, suppressor) { Sound = sound };
        var started = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < samples.Length; i += 480)
            processor.Process(samples.AsSpan(i, Math.Min(480, samples.Length - i)));
        var seconds = samples.Length / (double)Rate;
        Write(files[1], samples);
        Console.WriteLine($"Cleaned {seconds:0.0} s at strength {strength:0.##} in {started.Elapsed.TotalSeconds:0.00} s " +
            $"({started.Elapsed.TotalSeconds / seconds * 100:0.0} % of one core); added delay {processor.LatencySamples * 1000.0 / Rate:0} ms.");
        Console.WriteLine($"Cleaned version: {Path.GetFullPath(files[1])}");
    }

    static float[] ReadMono48k(string path)
    {
        using var reader = new WaveFileReader(path);
        var source = reader.ToSampleProvider();
        if (source.WaveFormat.Channels > 1)
            source = new StereoToMonoSampleProvider(source.WaveFormat.Channels == 2 ? source : new MultiplexingSampleProvider([source], 2));
        if (source.WaveFormat.SampleRate != Rate)
            source = new WdlResamplingSampleProvider(source, Rate);
        var all = new List<float>();
        var buffer = new float[Rate];
        int read;
        while ((read = source.Read(buffer)) > 0)
            all.AddRange(buffer.AsSpan(0, read));
        return [.. all];
    }

    /// <summary>Fan-like noise: brown-ish broadband plus a 120 Hz hum.</summary>
    static void AddFanNoise(float[] samples, float level)
    {
        var random = new Random(7);
        double brown = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            brown = 0.98 * brown + 0.02 * (random.NextDouble() * 2 - 1);
            samples[i] += level * (float)(4 * brown + 0.3 * (random.NextDouble() * 2 - 1) + 0.3 * Math.Sin(2 * Math.PI * 120 * i / Rate));
        }
    }

    static void Write(string path, float[] samples)
    {
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1));
        writer.WriteSamples(samples, 0, samples.Length);
    }
}
