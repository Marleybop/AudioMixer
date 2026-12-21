using System.Diagnostics;
using AudioMixer.Core.Engine;

namespace AudioMixer.Tests;

/// <summary>
/// Simulates the real timing: capture delivers 10 ms packets on one clock, the output reads 10 ms blocks on another, and
/// their wake-ups slowly slide past each other. This is what made the old engine crackle in bursts: the buffer level it
/// saw depended on which side woke first, so its drift control wound up and drained the margin.
/// </summary>
public class DriftReaderClockTests
{
    const int Rate = 48000;
    const int Packet = 480;

    /// <param name="captureClockPpm">How far the capture clock runs from the output clock.</param>
    /// <param name="jitterMs">Random lateness of each capture packet (thread scheduling).</param>
    /// <param name="minutes">Simulated time.</param>
    static (DriftReader Reader, long Starved) Run(double captureClockPpm, double jitterMs, double minutes, int seed = 1,
        double stallEverySeconds = 0, double stallMs = 0, int readFrames = Packet)
    {
        var ring = new AudioRing(2, Rate, Rate);
        var reader = new DriftReader(ring, Rate, maxFramesPerRead: readFrames);
        var output = new float[readFrames * 2];
        var packet = new float[Packet * 2];
        Array.Fill(packet, 0.1f);
        var random = new Random(seed);

        var capturePeriod = 0.010 / (1 + captureClockPpm * 1e-6);
        var renderPeriod = readFrames / (double)Rate;
        double nextCapture = 0.0037, nextRender = 0; // start at an arbitrary phase
        var nextCaptureDue = nextCapture;
        var end = minutes * 60;
        var nextStall = stallEverySeconds > 0 ? stallEverySeconds : double.MaxValue;
        long starved = 0;
        var lastWrite = 0.0;
        var started = false;
        while (nextRender < end)
        {
            if (nextCaptureDue <= nextRender)
            {
                // Packets are handed over in order: one held up delays those behind it, which then come in a burst.
                lastWrite = Math.Max(lastWrite, nextCaptureDue);
                ring.Write(packet, Ticks(lastWrite));
                nextCapture += capturePeriod;
                var late = random.NextDouble() * jitterMs / 1000;
                if (nextCapture >= nextStall)
                {
                    late += stallMs / 1000; // a rare long delay, e.g. a busy system
                    nextStall += stallEverySeconds;
                }
                nextCaptureDue = nextCapture + late;
            }
            else
            {
                var played = reader.Read(output, Ticks(nextRender));
                if (played)
                    started = true;
                else if (started)
                    starved++;
                nextRender += renderPeriod;
            }
        }
        return (reader, starved);
    }

    // Offset so no write is stamped 0, which the ring reads as "never written".
    static long Ticks(double seconds) => (long)((seconds + 1) * Stopwatch.Frequency);

    [Theory]
    [InlineData(0, 0.5)]
    [InlineData(17, 0.5)]   // the phase walks a full 10 ms about every 10 minutes
    [InlineData(-17, 2)]
    [InlineData(120, 2)]    // two USB clocks can be this far apart
    [InlineData(-250, 3)]
    public void Never_starves_as_the_clocks_slide_past_each_other(double ppm, double jitterMs)
    {
        var (reader, starved) = Run(ppm, jitterMs, minutes: 30);
        Assert.Equal(0, reader.Underruns);
        Assert.Equal(0, starved);
    }

    [Theory]
    [InlineData(17, 0.5)]
    [InlineData(-250, 2)]
    public void Never_starves_with_3ms_reads_either(double ppm, double jitterMs)
    {
        // Low-latency shared mode can give the output a 3 ms period: the control must not depend on the read size.
        var (reader, starved) = Run(ppm, jitterMs, minutes: 30, readFrames: 144);
        Assert.Equal(0, reader.Underruns);
        Assert.Equal(0, starved);
    }

    [Fact]
    public void A_rare_long_stall_costs_at_most_one_glitch_and_the_margin_grows_to_cover_it()
    {
        // A 25 ms hiccup every 2 minutes: the first glitches, after which the margin has grown to absorb it.
        var (reader, _) = Run(17, 1, minutes: 20, stallEverySeconds: 120, stallMs: 25);
        Assert.Equal(1, reader.Underruns);
        Assert.True(reader.MarginFrames >= Rate * 25 / 1000, $"margin {reader.MarginFrames} frames");
    }

    [Theory]
    [InlineData(17)]
    [InlineData(-250)]
    public void Latency_stays_close_to_the_minimum_the_timing_needs(double ppm)
    {
        var (reader, _) = Run(ppm, 1, minutes: 30);
        // One packet plus one read plus the margin: about 20-30 ms here. Never creeping up to the old 1 s ring.
        Assert.InRange(reader.SmoothedFill / Rate * 1000, 10, 35);
    }
}
