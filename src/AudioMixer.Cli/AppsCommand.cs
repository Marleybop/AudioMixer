using AudioMixer.Core.Audio;
using AudioMixer.Core.Routing;
using AudioMixer.Core.Sonar;

/// <summary>
/// apps — every app with sound open, and the channel it plays on.
/// route &lt;app&gt; &lt;game|chat|media|aux|default&gt; — send an app (by name, program or process id) to a channel, or back to the
/// default. Windows remembers it for that program.
/// </summary>
static class AppsCommand
{
    public static int List(AudioEndpoints endpoints)
    {
        using var policy = AppOutputPolicy.TryCreate(out var error);
        if (policy is null)
        {
            Console.WriteLine(error);
            return 1;
        }
        foreach (var app in new AppRouting(endpoints, policy).List())
            Console.WriteLine($"{(app.Playing ? "*" : " ")} {app.Name,-32} {Where(app),-38} {(app.Pinned ? "routed" : "default")}{(app.DidNotMove ? ", didn't move last time" : "")}");
        return 0;
    }

    public static int Route(AudioEndpoints endpoints, string[] args)
    {
        if (args.Length < 3 || !TryChannel(args[2], out var channel))
        {
            Console.WriteLine("route <app name, program or process id> <game|chat|media|aux|default>");
            return 2;
        }
        using var policy = AppOutputPolicy.TryCreate(out var error);
        if (policy is null)
        {
            Console.WriteLine(error);
            return 1;
        }
        var routing = new AppRouting(endpoints, policy);
        var wanted = args[1];
        var matches = routing.List().Where(a => Matches(a, wanted)).ToList();
        if (matches.Count != 1)
        {
            Console.WriteLine(matches.Count == 0 ? $"No app with sound open matches '{wanted}' (see: apps)" : $"'{wanted}' matches {string.Join(", ", matches.Select(a => a.Name))}");
            return 1;
        }
        var outcome = routing.Route(matches[0], channel);
        Console.WriteLine(outcome switch
        {
            AppRouteOutcome.Moved => $"{matches[0].Name} -> {channel?.ToString() ?? "default"}",
            AppRouteOutcome.KeptPlayingWhereItWas => $"Set, but {matches[0].Name} kept playing where it was: it plays there from its next start. If it still doesn't, it picks its own output in its settings (like Discord).",
            AppRouteOutcome.NotSaved => $"Windows didn't take the setting for {matches[0].Name} (it may have just closed). Try again.",
            _ => $"The {channel} channel isn't available (add it to the mixer first).",
        });
        return outcome == AppRouteOutcome.Moved ? 0 : 1;
    }

    static string Where(AppAudio app) => app.Channel is { } c ? c.ToString() : app.DeviceName ?? "?";

    static bool Matches(AppAudio app, string wanted) =>
        (int.TryParse(wanted, out var pid) && app.ProcessIds.Contains(pid))
        || app.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)
        || Path.GetFileNameWithoutExtension(app.Key).Equals(wanted, StringComparison.OrdinalIgnoreCase);

    static bool TryChannel(string text, out Channel? channel)
    {
        channel = null;
        if (text.Equals("default", StringComparison.OrdinalIgnoreCase))
            return true;
        if (Enum.TryParse<Channel>(text, true, out var c) && c != Channel.Mic)
        {
            channel = c;
            return true;
        }
        return false;
    }
}
