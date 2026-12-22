using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AudioMixer.App.ViewModels;

namespace AudioMixer.App;

/// <summary>The app chips in the channel strips: a click opens the channel menu, a drag moves the app to another strip.</summary>
public partial class MainWindow
{
    Point _chipPressedAt;
    bool _chipDragged;
    long _ignoreClicksUntil; // the mouse-up that ends a drag mustn't also open the menu

    void OnAppChipMouseDown(object sender, MouseButtonEventArgs e)
    {
        _chipPressedAt = e.GetPosition(this);
        _chipDragged = false;
    }

    void OnAppChipMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _chipDragged || sender is not Button { DataContext: AppChipViewModel chip } button)
            return;
        var moved = e.GetPosition(this) - _chipPressedAt;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        _chipDragged = true;
        DragDrop.DoDragDrop(button, new DataObject(typeof(AppChipViewModel), chip), DragDropEffects.Move);
        // The drag is over (dropped or cancelled): only the click that ended it is ignored; keys and screen readers still work.
        _chipDragged = false;
        _ignoreClicksUntil = Environment.TickCount64 + 300;
    }

    void OnAppChipClick(object sender, RoutedEventArgs e)
    {
        if (Environment.TickCount64 < _ignoreClicksUntil || sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    static AppChipViewModel? DraggedChip(DragEventArgs e) => e.Data.GetData(typeof(AppChipViewModel)) as AppChipViewModel;

    void OnStripDragOver(object sender, DragEventArgs e)
    {
        var target = sender is FrameworkElement { DataContext: ChannelStripViewModel strip } ? strip : null;
        var accepts = target is { IsMic: false } && DraggedChip(e) is { } chip && chip.App.Channel != target.Channel
                      && DataContext is MainViewModel vm && vm.CanRouteTo(target.Channel);
        e.Effects = accepts ? DragDropEffects.Move : DragDropEffects.None;
        if (target is not null)
            target.IsDropTarget = accepts;
        e.Handled = true;
    }

    void OnStripDragLeave(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChannelStripViewModel strip })
            strip.IsDropTarget = false;
    }

    void OnStripDrop(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ChannelStripViewModel strip })
            return;
        strip.IsDropTarget = false;
        if (!strip.IsMic && DraggedChip(e) is { } chip && chip.App.Channel != strip.Channel && DataContext is MainViewModel vm && vm.CanRouteTo(strip.Channel))
            vm.RouteApp(chip, strip.Channel);
        e.Handled = true;
    }
}
