using AudioMixer.Core.Sonar;

namespace AudioMixer.Core.Engine;

/// <summary>
/// What the router and the channel controls need from an audio engine: <see cref="AudioEngine"/> running in this process
/// (the CLI tools), or <see cref="Hosting.EngineSupervisor"/>, which runs it in its own process and restarts it.
/// </summary>
public interface IAudioEngine : IDisposable
{
    /// <summary>Noise cancelling's model is installed.</summary>
    bool CanCancelNoise { get; }

    /// <summary>Steam Audio is installed.</summary>
    bool CanSpatialize { get; }

    /// <summary>False while the engine is being restarted, or after it gave up: the channels belong on Sonar's APO then.</summary>
    bool IsAvailable { get; }

    /// <summary>A device went away; the engine dropped its routes, so apply them again.</summary>
    event EventHandler? Faulted;

    /// <summary><see cref="IsAvailable"/> changed. Raised on a worker thread, and must be acted on quickly.</summary>
    event EventHandler? AvailabilityChanged;

    /// <summary>Sets every channel's route at once. Returns what couldn't be done.</summary>
    IReadOnlyList<string> Apply(IEnumerable<ChannelRoute> routes);

    void SetMix(Channel channel, ChannelMix mix);

    void SetVoiceSound(SoundSettings sound);

    IReadOnlyList<string> Describe();

    IReadOnlyList<ChannelStats> Stats();
}
