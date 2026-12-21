using AudioMixer.Core.Diagnostics;

namespace AudioMixer.Tests;

/// <summary>The log is static and other tests write to it too, so these run on their own.</summary>
[CollectionDefinition(nameof(LogTests), DisableParallelization = true)]
public sealed class LogTestsCollection;

[Collection(nameof(LogTests))]
public sealed class LogTests : IDisposable
{
    readonly string _folder = Directory.CreateTempSubdirectory("AudioMixerLog").FullName;

    public LogTests() => Log.UseFolder(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Writes_message_and_error()
    {
        Log.Warn("first " + Guid.NewGuid(), new InvalidOperationException("boom"));

        var text = File.ReadAllText(Log.FilePath);
        Assert.Contains("WARN", text);
        Assert.Contains("InvalidOperationException: boom", text);
    }

    [Fact]
    public void Repeated_message_is_written_once()
    {
        var message = "repeat " + Guid.NewGuid();
        for (var i = 0; i < 5; i++)
            Log.Warn(message);

        Assert.Single(File.ReadAllLines(Log.FilePath), l => l.Contains(message));
    }

    [Fact]
    public void Nothing_is_written_while_disabled()
    {
        Log.Enabled = false;
        try { Log.Error("hidden " + Guid.NewGuid()); }
        finally { Log.Enabled = true; }

        Assert.False(File.Exists(Log.FilePath));
    }
}
