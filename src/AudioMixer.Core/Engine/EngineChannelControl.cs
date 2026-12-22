using AudioMixer.Core.Config;
using AudioMixer.Core.Sonar;

namespace AudioMixer.Core.Engine;

/// <summary>
/// Turns the knobs of AudioMixer's own engine. Volume and mute live in the config (Sonar kept them in its APO); the first
/// time, they're taken over from what Sonar had. The mic's voice chain runs in the engine too; its volume and mute stay Windows' own (the virtual mic device).
/// </summary>
public sealed class EngineChannelControl : IChannelControl
{
    readonly IAudioEngine _engine;
    readonly SonarEngine _sonar;
    readonly Func<AppConfig> _config;
    readonly Action _changed;
    readonly object _lock = new();
    readonly Dictionary<Channel, SoundSettings> _sounds = new();
    (float Game, float Chat) _chatMix = (1, 1);

    /// <param name="config">The current config (it's replaced when settings are saved).</param>
    /// <param name="changed">Called after a volume or mute change, so the config gets saved.</param>
    public EngineChannelControl(IAudioEngine engine, SonarEngine sonar, Func<AppConfig> config, Action changed)
    {
        _engine = engine;
        _sonar = sonar;
        _config = config;
        _changed = changed;
        var tookOver = false;
        foreach (var channel in Playback)
        {
            var c = _config().ForChannel(channel);
            if (c.Volume is null)
            {
                tookOver = true;
                // First time on our engine: start from Sonar's volume and mute rather than jumping to full.
                c.Volume = Try(() => _sonar.GetVolume(channel), 1f);
                c.Muted = Try(() => _sonar.GetMute(channel), false);
            }
            if (c.Sound is { } sound)
                _sounds[channel] = sound.Clone();
            Push(channel);
        }
        if (_config().ForChannel(Channel.Mic).Sound is { } mic)
            _engine.SetVoiceSound(mic.Clone());
        if (tookOver)
            _changed(); // keep what was taken over from Sonar
    }

    static readonly Channel[] Playback = [Channel.Game, Channel.Chat, Channel.Media, Channel.Aux];

    public float GetVolume(Channel channel) =>
        channel == Channel.Mic ? _sonar.GetVolume(channel) : _config().ForChannel(channel).Volume ?? 1;

    public void SetVolume(Channel channel, float linear)
    {
        if (channel == Channel.Mic)
        {
            _sonar.SetVolume(channel, linear);
            return;
        }
        _config().ForChannel(channel).Volume = Math.Clamp(linear, 0, 1);
        Push(channel);
        _changed();
    }

    public bool GetMute(Channel channel) =>
        channel == Channel.Mic ? _sonar.GetMute(channel) : _config().ForChannel(channel).Muted;

    public void SetMute(Channel channel, bool muted)
    {
        if (channel == Channel.Mic)
        {
            _sonar.SetMute(channel, muted);
            return;
        }
        _config().ForChannel(channel).Muted = muted;
        Push(channel);
        _changed();
    }

    public void ApplySound(Channel channel, SoundSettings settings, bool force = false)
    {
        if (channel == Channel.Mic)
        {
            // The mic's processing runs in the engine now; Sonar's is switched off while it does.
            _engine.SetVoiceSound(settings.Clone());
            return;
        }
        // A private copy: the window keeps editing its own object while the audio thread reads this one.
        lock (_lock)
            _sounds[channel] = settings.Clone();
        Push(channel);
    }

    public void SetChatMixBalance(float balance)
    {
        lock (_lock)
            _chatMix = SonarEngine.ChatMixGains(balance);
        Push(Channel.Game);
        Push(Channel.Chat);
    }

    void Push(Channel channel)
    {
        var c = _config().ForChannel(channel);
        ChannelMix mix;
        lock (_lock)
        {
            var chatMixGain = channel switch
            {
                Channel.Game => _chatMix.Game,
                Channel.Chat => _chatMix.Chat,
                _ => 1f, // like Sonar, ChatMix only balances Game against Chat
            };
            mix = new ChannelMix(_sounds.GetValueOrDefault(channel), c.Volume ?? 1, c.Muted, chatMixGain);
        }
        _engine.SetMix(channel, mix);
    }

    static T Try<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch (Exception e) when (e is TimeoutException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return fallback;
        }
    }
}
