using AudioMixer.Core.Headset;

namespace AudioMixer.Tests;

public class OledFrameTests
{
    [Fact]
    public void Blank_frame_is_two_reports_with_the_draw_header()
    {
        var reports = new OledFrame().ToReports().ToList();

        Assert.Equal(2, reports.Count);
        Assert.Equal([0x06, 0x93, 0, 0, 64, 64], reports[0][..6]);
        Assert.Equal([0x06, 0x93, 64, 0, 64, 64], reports[1][..6]);
        Assert.All(reports, r => Assert.All(r[6..], b => Assert.Equal(0, b)));
    }

    [Theory]
    [InlineData(0, 0, 0, 6, 0)]   // top-left: first byte, lowest bit
    [InlineData(0, 7, 0, 6, 7)]   // eighth row of the first column
    [InlineData(0, 8, 0, 7, 0)]   // next byte down the column
    [InlineData(1, 0, 0, 14, 0)]  // second column starts 64 bits (8 bytes) later
    [InlineData(64, 0, 1, 6, 0)]  // right half goes in the second report
    [InlineData(127, 63, 1, 517, 7)]
    public void Pixel_lands_on_the_right_bit(int x, int y, int report, int index, int bit)
    {
        var frame = new OledFrame { [x, y] = true };
        var reports = frame.ToReports().ToList();

        Assert.Equal(1 << bit, reports[report][index]);
        Assert.Equal(1, reports.Sum(r => r[6..].Sum(b => System.Numerics.BitOperations.PopCount(b))));
    }

    [Fact]
    public void Out_of_bounds_pixels_are_ignored()
    {
        var frame = new OledFrame { [-1, 0] = true, [128, 0] = true, [0, 64] = true };
        Assert.True(frame.SameAs(new OledFrame()));
        Assert.False(frame[-1, 0]);
    }

    [Fact]
    public void FromGray_lights_pixels_at_or_above_the_threshold()
    {
        var gray = new byte[OledFrame.Width * OledFrame.Height];
        gray[0] = 128;
        gray[1] = 127;
        var frame = OledFrame.FromGray(gray, OledFrame.Width);

        Assert.True(frame[0, 0]);
        Assert.False(frame[1, 0]);
    }
}
