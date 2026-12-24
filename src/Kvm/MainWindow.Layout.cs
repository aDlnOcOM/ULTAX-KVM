using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Ultax;

public partial class MainWindow
{
    // WPF reports the available client area in logical pixels, including after
    // a move between monitors with different Windows scaling settings.
    internal void AdaptLayout(Size area)
    {
        bool icons = area.Width < 940;
        bool narrow = area.Width < 784;
        bool shortWindow = area.Height < 600;
        Sidebar.Width = new(icons ? 66 : 205);
        Navigation.Margin = new(icons ? 7 : 13, shortWindow ? 6 : 24, icons ? 7 : 13, shortWindow ? 4 : 14);
        Button[] items = [HomeNav, ConnectNav, ProfilesNav, EdgesNav, OptionsNav,
            ClipboardNav, AudioNav, VideoNav, UpdatesNav, HelpNav];
        foreach (var item in items)
        {
            item.Height = shortWindow ? (area.Height < 500 ? 29 : 32) : 46;
            item.Margin = new(0,0,0,shortWindow ? 2 : 5);
            item.Padding = new(icons ? 0 : 15,0,icons ? 0 : 15,0);
            item.HorizontalContentAlignment = icons ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            item.ToolTip = icons ? AutomationProperties.GetName(item) : null;
            if (item.Content is StackPanel panel && panel.Children[1] is TextBlock label)
                label.Visibility = icons ? Visibility.Collapsed : Visibility.Visible;
        }

        Workspace.Margin = narrow || shortWindow ? new(14,10,14,10) : new(32,25,32,26);
        TitleGap.Height = new(narrow || shortWindow ? 10 : 23);
        PageTitle.FontSize = narrow ? 21 : 29;
        DiagramTitle.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        EdgeLink.Margin = new(narrow ? 0 : 12,-3,0,-3);
        PeerName.FontSize = LocalName.FontSize = narrow ? 14 : 16;
        MonitorGrid.Margin = new(narrow ? 8 : 35,49,narrow ? 8 : 35,6);

        // Keep both cards readable in a Windows 11 snap zone. A short window
        // scrolls the overview independently of the page title and navigation.
        Overview.MinHeight = narrow ? 614 : 418;
        DetailsHeight.Height = new(narrow ? 358 : 170);
        Details.ColumnDefinitions[1].Width = new(narrow ? 0 : 18);
        Details.ColumnDefinitions[2].Width = new(narrow ? 0 : 1, GridUnitType.Star);
        Details.RowDefinitions[1].Height = new(narrow ? 18 : 0);
        Details.RowDefinitions[2].Height = new(narrow ? 1 : 0, GridUnitType.Star);
        Grid.SetRow(NetworkCard, narrow ? 2 : 0);
        Grid.SetColumn(NetworkCard, narrow ? 0 : 2);

        StatusBar.Margin = narrow ? new(12,4,12,4) : new(22,0,22,0);
        DockPanel.SetDock(SecurityStatus, narrow ? Dock.Top : Dock.Right);
        DockPanel.SetDock(Badges, narrow ? Dock.Top : Dock.Right);
    }

    internal void CheckNavigation()
    {
        foreach (var item in new[] { HomeNav, ConnectNav, ProfilesNav, EdgesNav, OptionsNav,
            ClipboardNav, AudioNav, VideoNav, UpdatesNav, HelpNav })
        {
            var panel = (StackPanel)item.Content;
            var icon = (FrameworkElement)panel.Children[0];
            var rect = icon.TransformToAncestor(item).TransformBounds(new Rect(icon.RenderSize));
            if (rect.Left < 0 || rect.Right > item.ActualWidth || rect.Width < 20 ||
                rect.Top < 0 || rect.Bottom > item.ActualHeight || rect.Height < 20)
                throw new InvalidOperationException("Clipped navigation icon: " + item.Name);
        }
    }

    // WM_NCHITTEST carries two signed physical coordinates. PointFromScreen
    // converts to local WPF units using the DPI of this window.
    internal static Point ScreenPointFromMessage(nint value) =>
        new(unchecked((short)value), unchecked((short)(value >> 16)));

    internal static bool OnMaximizeButton(Point local, Size bounds) =>
        local.X >= 0 && local.X < bounds.Width && local.Y >= 5 && local.Y < bounds.Height;
}
