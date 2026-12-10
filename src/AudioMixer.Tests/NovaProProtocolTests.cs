using AudioMixer.Core.Headset;

namespace AudioMixer.Tests;

public class NovaProProtocolTests
{
    [Theory]
    [InlineData(-10.0, 0)]
    [InlineData(0.0, 20)]
    [InlineData(0.5, 21)]
    [InlineData(10.0, 40)]
    [InlineData(-25.0, 0)]
    [InlineData(25.0, 40)]
    public void EqGainToByte_maps_and_clamps(double db, byte expected) =>
        Assert.Equal(expected, NovaProProtocol.EqGainToByte(db));

    [Fact]
    public void EqGain_round_trips_every_device_value()
    {
        for (byte value = 0; value <= 40; value++)
            Assert.Equal(value, NovaProProtocol.EqGainToByte(NovaProProtocol.EqByteToGain(value)));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(3, 10)]
    [InlineData(6, 60)]
    [InlineData(7, 0)]
    public void TimerStepToMinutes(byte step, int minutes) =>
        Assert.Equal(minutes, NovaProProtocol.TimerStepToMinutes(step));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(4, 2)]
    [InlineData(30, 5)]
    [InlineData(60, 6)]
    [InlineData(500, 6)]
    public void MinutesToTimerStep_rounds_up_to_the_next_step(int minutes, byte step) =>
        Assert.Equal(step, NovaProProtocol.MinutesToTimerStep(minutes));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(4, 50)]
    [InlineData(8, 100)]
    [InlineData(9, 0)]
    public void BatteryPercent(byte level, int percent) =>
        Assert.Equal(percent, NovaProProtocol.BatteryPercent(level));

    [Theory]
    [InlineData(0x01)] // reset MCU
    [InlineData(0xA1)] // flash firmware
    [InlineData(0xBB)] // bootloader handover
    [InlineData(0xEB)] // reboot to bootloader
    public void Firmware_and_bootloader_commands_are_never_allowed(byte command) =>
        Assert.DoesNotContain(command, NovaProProtocol.AllowedCommands);

    [Fact]
    public void Wireless_settings_report_is_decoded()
    {
        // Layout from the device spec's wireless_settings struct, values as seen live.
        var r = new byte[64];
        r[0] = 0x06; r[1] = 0xB0;
        r[2] = 1;    // BT on at startup
        r[3] = 0;    // BT call mode
        r[4] = 0;    // BT connection mode (1 = off)
        r[6] = 6;    // headset battery level
        r[7] = 8;    // spare battery level
        r[8] = 5;    // transparency level
        r[9] = 1;    // mic muted
        r[10] = 2;   // ANC
        r[11] = 6;   // mute light brightness
        r[12] = 4;   // sleep timer step (15 min)
        r[13] = 0;   // wireless mode
        r[14] = 8;   // radio connected
        r[15] = 8;   // discharging

        var status = HeadsetStatus.FromWirelessSettings(r);

        Assert.True(status.IsHeadsetOn);
        Assert.Equal(ChargeState.Discharging, status.Charge);
        Assert.Equal(75, status.HeadsetBatteryPercent);
        Assert.Equal(100, status.SpareBatteryPercent);
        Assert.True(status.MicMuted);
        Assert.Equal(NoiseControl.Anc, status.NoiseControl);
        Assert.Equal(5, status.TransparencyLevel);
        Assert.True(status.BluetoothOn);
        Assert.True(status.BluetoothOnAtStartup);
        Assert.Equal(6, status.MutedMicBrightness);
        Assert.Equal(15, status.SleepAfterMinutes);
        Assert.False(status.RangeMode);
    }

    [Fact]
    public void Headset_switched_off_is_not_on()
    {
        var r = new byte[64];
        r[14] = (byte)RadioState.PairedNotConnected;
        r[15] = (byte)ChargeState.Disconnected;
        Assert.False(HeadsetStatus.FromWirelessSettings(r).IsHeadsetOn);
    }
}
