using AudioMixer.Core.Audio;
using AudioMixer.Core.Config;

namespace AudioMixer.Core.Routing;

/// <summary>Finds a remembered device among the ones Windows knows now.</summary>
public static class DeviceMatch
{
    /// <summary>
    /// The endpoint <paramref name="wanted"/> refers to. Windows gives a device a new id when it's set up again (a
    /// driver reinstall, a replacement unit, sometimes another USB port), which would otherwise leave a channel with
    /// nowhere to play. So if no endpoint has the remembered id any more, an endpoint with the same name is used, as
    /// long as exactly one has it.
    /// </summary>
    public static AudioEndpoint? Find(DeviceRef wanted, IReadOnlyList<AudioEndpoint> all, EndpointFlow flow)
    {
        var byId = all.FirstOrDefault(e => e.Id == wanted.Id && e.Flow == flow);
        // Windows keeps a gone device's old id around as "not present", so that counts as gone too.
        if (byId is { State: not EndpointState.NotPresent })
            return byId;
        var byName = all.Where(e => e.Flow == flow && e.Id != wanted.Id && e.State != EndpointState.NotPresent
                                    && string.Equals(e.DisplayName, wanted.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        return byName.Count == 1 ? byName[0] : byId;
    }
}
