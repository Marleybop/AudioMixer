namespace AudioMixer.Core.Engine;

/// <summary>
/// Folds multichannel audio down to stereo (ITU-R BS.775 style: centre and surrounds at −3 dB, LFE left out), in the
/// Windows channel order FL FR FC LFE BL BR SL SR. Used until spatial audio takes over the surround channels.
/// </summary>
public static class Downmix
{
    const float Minus3dB = 0.70710677f;

    /// <summary>Writes stereo frames for every input frame. <paramref name="stereo"/> must hold frames × 2 samples.</summary>
    public static void ToStereo(ReadOnlySpan<float> input, int channels, Span<float> stereo)
    {
        var frames = input.Length / channels;
        switch (channels)
        {
            case 1:
                for (var f = 0; f < frames; f++)
                    stereo[2 * f] = stereo[2 * f + 1] = input[f];
                break;
            case 2:
                input[..(frames * 2)].CopyTo(stereo);
                break;
            default:
                for (var f = 0; f < frames; f++)
                {
                    var s = input.Slice(f * channels, channels);
                    float left = s[0], right = s[1];
                    if (channels >= 3)
                    {
                        left += Minus3dB * s[2];
                        right += Minus3dB * s[2];
                    }
                    // 5.1 (FL FR FC LFE BL BR) and 7.1 (… SL SR): every pair after the LFE is a left/right surround pair.
                    for (var pair = 4; pair + 1 < channels; pair += 2)
                    {
                        left += Minus3dB * s[pair];
                        right += Minus3dB * s[pair + 1];
                    }
                    stereo[2 * f] = left;
                    stereo[2 * f + 1] = right;
                }
                break;
        }
    }

    /// <summary>Spreads stereo onto a device with <paramref name="channels"/> channels (front left/right; the rest silent).</summary>
    public static void FromStereo(ReadOnlySpan<float> stereo, Span<float> output, int channels)
    {
        var frames = stereo.Length / 2;
        if (channels == 2)
        {
            stereo.CopyTo(output);
            return;
        }
        output[..(frames * channels)].Clear();
        for (var f = 0; f < frames; f++)
        {
            if (channels == 1)
            {
                output[f] = 0.5f * (stereo[2 * f] + stereo[2 * f + 1]);
                continue;
            }
            output[f * channels] = stereo[2 * f];
            output[f * channels + 1] = stereo[2 * f + 1];
        }
    }
}
