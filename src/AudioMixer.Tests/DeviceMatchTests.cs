using AudioMixer.Core.Audio;
using AudioMixer.Core.Config;
using AudioMixer.Core.Routing;

namespace AudioMixer.Tests;

public class DeviceMatchTests
{
    static AudioEndpoint Headset(string id, EndpointState state = EndpointState.Active) =>
        new(id, "Headphones", "Arctis Nova Pro Wireless", EndpointFlow.Output, state);

    static readonly DeviceRef Saved = new("old", "Headphones (Arctis Nova Pro Wireless)");

    [Fact]
    public void Finds_by_id_first() =>
        Assert.Equal("old", DeviceMatch.Find(Saved, [Headset("new"), Headset("old")], EndpointFlow.Output)?.Id);

    [Fact]
    public void Falls_back_to_the_name_when_the_id_is_gone() =>
        Assert.Equal("new", DeviceMatch.Find(Saved, [Headset("new")], EndpointFlow.Output)?.Id);

    [Fact]
    public void Falls_back_to_the_name_when_the_old_id_is_only_a_leftover() =>
        Assert.Equal("new", DeviceMatch.Find(Saved, [Headset("old", EndpointState.NotPresent), Headset("new")], EndpointFlow.Output)?.Id);

    [Fact]
    public void Two_devices_with_the_name_is_too_ambiguous_to_guess() =>
        Assert.Null(DeviceMatch.Find(Saved, [Headset("a"), Headset("b")], EndpointFlow.Output));

    [Fact]
    public void A_microphone_never_matches_an_output() =>
        Assert.Null(DeviceMatch.Find(Saved, [Headset("new") with { Flow = EndpointFlow.Input }], EndpointFlow.Output));

    [Fact]
    public void An_unplugged_device_with_its_id_is_still_that_device() =>
        Assert.Equal("old", DeviceMatch.Find(Saved, [Headset("old", EndpointState.Unplugged), Headset("new")], EndpointFlow.Output)?.Id);
}
