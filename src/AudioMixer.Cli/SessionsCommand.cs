using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

/// <summary>
/// sessions — every active playback and recording device: whether it's a Windows default, its current peak, and the
/// apps with an audio session on it (with each app's peak). Shows where sound is really going. Read-only, plays nothing.
/// </summary>
static class SessionsCommand
{
    public static void Run()
    {
        using var enumerator = new MMDeviceEnumerator();
        foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
        {
            var defaults = new[] { Role.Multimedia, Role.Communications }
                .Select(role => enumerator.HasDefaultAudioEndpoint(flow, role) ? (role, id: enumerator.GetDefaultAudioEndpoint(flow, role).ID) : (role, id: ""))
                .ToList();
            Console.WriteLine(flow == DataFlow.Render ? "Playback devices:" : "Recording devices:");
            foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                var tags = defaults.Where(d => d.id == device.ID).Select(d => d.role == Role.Multimedia ? "DEFAULT" : "DEFAULT-COMMS");
                Console.WriteLine($"  {device.FriendlyName}  peak {device.AudioMeterInformation.MasterPeakValue:0.000}  {string.Join(" ", tags)}");
                var sessions = device.AudioSessionManager.Sessions;
                for (var i = 0; i < sessions.Count; i++)
                {
                    var s = sessions[i];
                    if (s.State != AudioSessionState.AudioSessionStateActive)
                        continue;
                    string name;
                    try { name = s.IsSystemSoundsSession ? "System sounds" : Process.GetProcessById((int)s.GetProcessID).ProcessName; }
                    catch (ArgumentException) { name = $"pid {s.GetProcessID}"; }
                    Console.WriteLine($"      {name,-28} peak {s.AudioMeterInformation.MasterPeakValue:0.000}");
                }
            }
        }
    }
}
