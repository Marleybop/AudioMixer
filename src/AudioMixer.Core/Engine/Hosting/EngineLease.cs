using System.Text.Json;
using System.Text.Json.Serialization;
using AudioMixer.Core.Diagnostics;
using AudioMixer.Core.Sonar;

namespace AudioMixer.Core.Engine.Hosting;

/// <summary>The few Sonar APO settings a hand-back touches (<see cref="SonarEngine"/>; a fake in tests).</summary>
public interface ISonarRouting
{
    void SetOutputDevice(Channel channel, string? deviceId);
    bool GetBool(Channel channel, ApoSetting setting);
    void SetBool(Channel channel, ApoSetting setting, bool value);
}

/// <summary>
/// Written before AudioMixer's engine takes the channels from Sonar's APO, and removed once they're handed back. While it
/// exists, Sonar is sending the channels nowhere and our engine is playing them. If AudioMixer dies, whoever finds it
/// (the engine noticing its host is gone, or the next start, as after a reboot) gives the channels back to Sonar from it,
/// so sound is never left going nowhere.
/// </summary>
public sealed record EngineLease
{
    /// <summary>Where Sonar should play each channel once it has them back.</summary>
    public Dictionary<Channel, string?> Outputs { get; init; } = new();

    /// <summary>Whether Sonar's own mic processing was on before the engine took the mic; null if it hasn't taken it.</summary>
    public bool? SonarMicWasOn { get; init; }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioMixer", "engine-lease.json");

    static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    /// <summary>The lease at <paramref name="path"/>, or null if there's none (or it can't be read).</summary>
    public static EngineLease? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<EngineLease>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn("Couldn't read the engine lease", e);
            return null;
        }
    }

    /// <summary>Writes it in one step (a temp file moved over the old one), so a crash never leaves half a lease.</summary>
    public void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
        File.Move(temp, path, overwrite: true);
    }

    public static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("Couldn't remove the engine lease", e); }
    }

    /// <summary>
    /// Gives every channel, and the mic's processing, back to Sonar as the lease says, carrying on past failures.
    /// Returns what's still owed (null once everything went back), to keep as the lease and try again.
    /// </summary>
    public EngineLease? HandBack(ISonarRouting sonar)
    {
        var owed = new Dictionary<Channel, string?>();
        foreach (var (channel, output) in Outputs)
        {
            try { sonar.SetOutputDevice(channel, output); }
            catch (Exception e)
            {
                Log.Warn($"Couldn't give {channel} back to Sonar", e);
                owed[channel] = output;
            }
        }
        bool? micOwed = null;
        if (SonarMicWasOn is { } micWasOn)
        {
            try { sonar.SetBool(Channel.Mic, ApoSetting.CaptureState, micWasOn); }
            catch (Exception e)
            {
                Log.Warn("Couldn't give the mic's processing back to Sonar", e);
                micOwed = micWasOn;
            }
        }
        return owed.Count == 0 && micOwed is null ? null : new EngineLease { Outputs = owed, SonarMicWasOn = micOwed };
    }

    /// <summary>
    /// Hands back from <paramref name="lease"/> and then removes the file, or, if Sonar refused some of it, leaves what's
    /// still owed in it for the next try. Returns what's still owed.
    /// </summary>
    public static EngineLease? HandBackAndSettle(EngineLease lease, string path, ISonarRouting sonar)
    {
        var owed = lease.HandBack(sonar);
        if (owed is null)
            Delete(path);
        else
        {
            try { owed.Write(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("Couldn't update the engine lease", e); }
        }
        return owed;
    }

    /// <summary>
    /// If a lease was left behind, hands back from it (see <see cref="HandBackAndSettle"/>). Run at start-up, before anything
    /// else touches Sonar. True if there was one.
    /// </summary>
    public static bool RecoverStale(string path, ISonarRouting sonar)
    {
        if (Read(path) is not { } lease)
            return false;
        Log.Warn("AudioMixer's engine didn't hand the channels back last time; giving them to Sonar now");
        HandBackAndSettle(lease, path, sonar);
        return true;
    }
}
