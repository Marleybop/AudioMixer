using AudioMixer.Core.Sonar;

namespace AudioMixer.Core.Engine;

/// <summary>
/// Whatever turns the channels' knobs: Sonar's APO, or AudioMixer's own engine. The window and the router talk to this,
/// so they don't care which one is doing the work.
/// </summary>
public interface IChannelControl
{
    /// <summary>Channel volume, 0…1 linear.</summary>
    float GetVolume(Channel channel);

    void SetVolume(Channel channel, float linear);

    bool GetMute(Channel channel);

    void SetMute(Channel channel, bool muted);

    /// <summary>Applies a channel's EQ and effects. Pass <paramref name="force"/> to rewrite everything.</summary>
    void ApplySound(Channel channel, SoundSettings settings, bool force = false);

    /// <summary>ChatMix balance in [−1, 1]: negative favours Game, positive Chat, 0 = both full.</summary>
    void SetChatMixBalance(float balance);
}
