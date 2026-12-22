using System.Windows.Media;
using AudioMixer.Core.Routing;
using AudioMixer.Core.Sonar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AudioMixer.App.ViewModels;

/// <summary>One app in a channel strip: click it for where it can go, or drag it to another strip.</summary>
public sealed partial class AppChipViewModel : ObservableObject
{
    public AppChipViewModel(AppAudio app, ImageSource? icon) => (App, Icon) = (app, icon);

    /// <summary>What the router knows about it; replaced on each refresh.</summary>
    public AppAudio App { get; private set; }

    public string Key => App.Key;
    public string Name => App.Name;
    public ImageSource? Icon { get; }

    [ObservableProperty] bool _playing;
    [ObservableProperty] bool _didNotMove;
    [ObservableProperty] string _toolTip = "";

    /// <summary>The menu: every channel it can go to, and following the default.</summary>
    [ObservableProperty] IReadOnlyList<RouteChoice> _choices = [];

    public void Update(AppAudio app)
    {
        App = app;
        Playing = app.Playing;
        DidNotMove = app.DidNotMove;
        ToolTip = app.DidNotMove
            ? $"{app.Name} didn't move last time: it switches when it restarts its sound, or it picks its own output in its settings."
            : app.Pinned ? $"{app.Name}: sent here. Click to move it, or drag it to another channel." : $"{app.Name}: follows the default. Click to move it, or drag it to another channel.";
    }
}

/// <summary>One line of an app's menu.</summary>
public sealed partial class RouteChoice(string label, Channel? channel, bool isCurrent, Action<Channel?>? route)
{
    public string Label { get; } = label;
    public Channel? Channel { get; } = channel;
    public bool IsCurrent { get; } = isCurrent;

    /// <summary>The app's name at the top of its menu: not a choice.</summary>
    public bool IsHeader => route is null;

    [RelayCommand]
    void Choose() => route?.Invoke(Channel);
}
