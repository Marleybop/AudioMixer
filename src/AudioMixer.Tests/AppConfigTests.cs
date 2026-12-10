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
    public void Clone_is_a_deep_copy_with_every_setting()
    {
        var config = new AppConfig { ChatMixEnabled = false, DefaultPlaybackChannel = Core.Sonar.Channel.Media };
        config.Blocked.Add(new DeviceRef("id", "Controller"));
        config.Headset.ScreenSleepMinutes = 15;

        var copy = config.Clone();
        copy.Blocked.Clear();
        copy.Headset.ScreenSleepMinutes = 0;

        Assert.False(copy.ChatMixEnabled);
        Assert.Equal(Core.Sonar.Channel.Media, copy.DefaultPlaybackChannel);
        Assert.Single(config.Blocked);
        Assert.Equal(15, config.Headset.ScreenSleepMinutes);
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
