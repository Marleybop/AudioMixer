using AudioMixer.Core.Config;

namespace AudioMixer.Tests;

public sealed class AppConfigTests : IDisposable
{
    readonly string _folder = Directory.CreateTempSubdirectory("AudioMixerTests").FullName;
    string ConfigPath => Path.Combine(_folder, "config.json");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Missing_file_gives_defaults() =>
        Assert.Equal(25, AppConfig.Load(ConfigPath).Headset.LowBatteryWarningPercent);

    [Fact]
    public void Settings_survive_a_save_and_load()
    {
        var config = new AppConfig();
        config.Headset.Screen = "Clock";
        config.Headset.ClockFormat = "24";
        config.Headset.ClockSeconds = true;
        config.Save(ConfigPath);

        var loaded = AppConfig.Load(ConfigPath);

        Assert.Equal("Clock", loaded.Headset.Screen);
        Assert.Equal("24", loaded.Headset.ClockFormat);
        Assert.True(loaded.Headset.ClockSeconds);
        Assert.False(File.Exists(ConfigPath + ".tmp"));
    }

    [Fact]
    public void Corrupt_file_is_kept_aside_and_defaults_are_used()
    {
        File.WriteAllText(ConfigPath, "{ not json");

        var loaded = AppConfig.Load(ConfigPath);

        Assert.Equal("BaseStation", loaded.Headset.Screen);
        Assert.Equal("{ not json", File.ReadAllText(ConfigPath + ".bad"));
    }
}
