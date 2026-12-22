using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ultax;

public partial class MainWindow
{
    private Edge edge;
    private EdgeMap edgeMap = EdgeMap.Empty;
    private string edgePath = "", secondPath = "";
    private Crossing? LocalRule => edge == Edge.Off || paused ? null :
        new(edge, edgeDelay, 0, guardSize, zoneFrom, zoneTo);
    private void ReloadEdgeMap()
    {
        if (hwnd != 0) edgeMap = new(DesktopEdge.Inventory(), edgePath, secondPath);
    }
    private int edgeDelay = 200;
    private readonly EdgeGate gate = new();
    private readonly EdgeGate otherGate = new();
    private readonly DispatcherTimer watchEdge = new() { Interval = TimeSpan.FromMilliseconds(25) };
    private Window? prompt;
    private long promptUntil;

    private void ConnectEdges(Link session)
    {
        session.EdgeChanged += () => Dispatcher.InvokeAsync(() =>
        {
            if (link != session) return;
            RefreshEdgeTimer();
            if (current == View.Edges && controller) updateMapStatus?.Invoke();
            else if (current is View.Edges or View.Home) Switch(current);
        });
        session.ReturnOffered += (id, offset, side) => Dispatcher.InvokeAsync(() =>
        {
            if (link == session && control?.RequestId == id && session.Current.Id == id && DesktopEdge.Free)
                control.ReturnAt(offset, side);
        });
        session.Declined += id => Dispatcher.InvokeAsync(() =>
        {
            if (link != session || control?.RequestId != id) return;
            control.Close();
            Footer.Text = "Переход отклонён. Проверьте выбранные экраны и отпустите клавиши на втором ПК.";
        });
        RefreshEdgeTimer();
    }

    private void RefreshEdgeTimer()
    {
        gate.Reset();
        otherGate.Reset();
        ClosePrompt();
        if (link != null && !DisplayPending)
            link.ConfigureEdges(edgeMap, controller ? LocalRule : null);
        watchEdge.IsEnabled = link != null && !link.Video.Busy && !DisplayPending && (controller
            ? control == null && LocalRule != null && (!edgeMap.HasPair || link.SupportsPairs) &&
                (link.MappedEdges ? link.Edges.Ready : DesktopEdge.Single && edgeMap.Selected != null)
            : link.Current.Route != null);
    }

    private void WatchEdge(object? sender, EventArgs args)
    {
        var session = link;
        if (session == null || starting || control != null || session.Video.Busy || DisplayPending ||
            monitorLabels.Count != 0) return;
        long now = Environment.TickCount64;
        if (prompt != null)
        {
            if (now >= promptUntil) ClosePrompt();
            return;
        }
        var (id, route) = session.Current;
        var state = session.Edges;
        if (session.MappedEdges && !state.Ready) { gate.Reset(); otherGate.Reset(); return; }
        if (state.Paired && state.Rule is Crossing rule && state.Routes is { First: { } first, Second: { } second })
        {
            if (controller ? id != 0 : route == null) return;
            var points = DesktopEdge.ReadPair(first, second);
            var near = gate.Sample(points.First, first.Side, rule.Delay, now, mapped: first);
            var far = otherGate.Sample(points.Second, second.Side, rule.Delay, now, mapped: second);
            if ((near ?? far) is not int offset || !DesktopEdge.Free) return;
            var exit = near != null ? first : second;
            if (controller)
            {
                if (BlockedByApp()) Footer.Text = "Переход отключён для активной программы.";
                else _ = StartControl(rule with { Side = exit.Side, Offset = offset });
            }
            else if (route is Crossing from) session.OfferReturn(id, offset, exit.Side == from.Side);
            return;
        }
        var track = state.Track;
        if (controller && id == 0)
        {
            var position = gate.Sample(DesktopEdge.Read(track), edge, edgeDelay, now, guardSize, zoneFrom, zoneTo, track);
            if (position is int offset && DesktopEdge.Free)
            {
                if (BlockedByApp()) Footer.Text = "Переход отключён для активной программы.";
                else _ = StartControl(new Crossing(edge, edgeDelay, offset, guardSize, zoneFrom, zoneTo));
            }
        }
        else if (!controller && route is Crossing entry)
        {
            var position = gate.Sample(DesktopEdge.Read(track), entry.Reverse, entry.Delay, now,
                entry.Guard, entry.From, entry.To, track);
            if (position is int offset && DesktopEdge.Free) session.OfferReturn(id, offset);
        }
    }

    // Windows can deny foreground activation when another process owns focus.
    // Offer an explicit click instead of forwarding input from the background.
    private void ShowPrompt(Link session, Crossing crossing)
    {
        var button = new Button { Content = "Перейти на " + peerName, Style = (Style)FindResource("Primary") };
        var area = SystemParameters.WorkArea;
        var popup = new Window { Title = "ULTAX KVM", Content = button, ShowInTaskbar = false,
            FontFamily = FontFamily, WindowStyle = WindowStyle.None, ShowActivated = false, Topmost = true,
            ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.WidthAndHeight,
            Background = Paint.B("#15181D"), MaxWidth = area.Width * 0.75 };
        button.Click += (_,_) =>
        {
            if (session == link && prompt == popup) _ = StartControl(crossing);
        };
        popup.Closed += (_,_) => { if (prompt == popup) prompt = null; };
        popup.ContentRendered += (_,_) =>
        {
            if (prompt != popup) return;
            if (session.Edges.Routes.At(crossing.Side) is { } track)
            {
                ControlWindow.PlacePrompt(popup, track, crossing.Offset);
                return;
            }
            double x = area.Width - popup.ActualWidth, y = area.Height - popup.ActualHeight;
            popup.Left = area.Left + (crossing.Side switch
            {
                Edge.Left => 8, Edge.Right => x - 8, _ => x * crossing.Offset / 65535.0
            });
            popup.Top = area.Top + (crossing.Side switch
            {
                Edge.Top => 8, Edge.Bottom => y - 8, _ => y * crossing.Offset / 65535.0
            });
        };
        promptUntil = Environment.TickCount64 + 4000;
        prompt = popup;
        popup.Show();
    }

    private void ClosePrompt()
    {
        prompt?.Close();
        prompt = null;
    }

    private static string SideLabel(Edge side) => side switch
    {
        Edge.Left => "Слева", Edge.Right => "Справа", Edge.Top => "Сверху", Edge.Bottom => "Снизу",
        _ => "Выкл."
    };

    private void UpdateDiagram(bool receiving)
    {
        var side = receiving ? Edge.Off : edge;
        bool swap = side == Edge.Left;
        bool vertical = side is Edge.Top or Edge.Bottom;
        int localRow = side == Edge.Top ? 1 : 0;
        Wire.Vertical = vertical;
        MonitorGrid.MaxWidth = vertical ? 480 : 697;
        MonitorGrid.RowDefinitions[1].Height = vertical ? new GridLength(1, GridUnitType.Star) : new GridLength(64);
        MonitorGrid.ColumnDefinitions[0].Width = new GridLength(vertical ? 48 : 40, GridUnitType.Star);
        MonitorGrid.ColumnDefinitions[1].Width = new GridLength(vertical ? 4 : 20, GridUnitType.Star);
        MonitorGrid.ColumnDefinitions[2].Width = new GridLength(vertical ? 48 : 40, GridUnitType.Star);
        Grid.SetColumnSpan(Wire, vertical ? 1 : 3);
        Grid.SetRowSpan(Wire, vertical ? 2 : 1);
        Grid.SetRow(LeftMonitor, vertical ? localRow : 0);
        Grid.SetRow(OtherMonitor, vertical ? 1 - localRow : 0);
        Grid.SetRow(LocalCaption, vertical ? localRow : 1);
        Grid.SetRow(PeerCaption, vertical ? 1 - localRow : 1);
        LocalCaption.VerticalAlignment = PeerCaption.VerticalAlignment =
            vertical ? VerticalAlignment.Center : VerticalAlignment.Top;
        Grid.SetColumn(LeftMonitor, swap ? 2 : 0);
        Grid.SetColumn(LocalCaption, vertical || swap ? 2 : 0);
        Grid.SetColumn(OtherMonitor, vertical || swap ? 0 : 2);
        Grid.SetColumn(PeerCaption, swap ? 0 : 2);
        EdgeLink.Visibility = !receiving || link?.MappedEdges == true ? Visibility.Visible : Visibility.Collapsed;
        var state = link?.Edges ?? default;
        EdgeLink.Content = paused ? "Переход на паузе" :
            link?.MappedEdges == true && state.Rule != null && !state.Ready ? "Проверить экраны" :
            receiving ? "Монитор приёма" : edgeMap.HasPair ? "Между экранами" :
            side == Edge.Off ? "Настроить переход" : $"{SideLabel(side)}  ·  {edgeDelay} мс";
        EdgeLink.Foreground = Paint.B("#F2C681");
        AutomationProperties.SetName(EdgeLink, "Переход через край. " + EdgeLink.Content);
    }

    private static Image SideIcon(Edge side)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 74, 46));
            bool vertical = side is Edge.Top or Edge.Bottom;
            double dx = side is Edge.Left ? -36 : side is Edge.Right ? 36 : 0;
            double dy = side is Edge.Top ? -24 : side is Edge.Bottom ? 24 : 0;
            double w = vertical ? 26 : 30, h = vertical ? 17 : 20;
            double x = (74 - w - dx) / 2, y = (46 - h - dy) / 2;
            dc.DrawRoundedRectangle(Paint.B("#574630"), Paint.P("#F2C681", 1.6), new(x,y,w,h), 2, 2);
            if (side != Edge.Off)
                dc.DrawRoundedRectangle(Paint.B("#193D33"), Paint.P("#72DCB6", 1.6), new(x+dx,y+dy,w,h), 2, 2);
        }
        return new Image { Source = new DrawingImage(drawing), Height = 46, Width = 74 };
    }

    private void RenderEdges()
    {
        bool receiving = link is { Controller: false };
        bool mapFirst = receiving || edgeMap.Screens.Count != 1 || edgePath.Length > 0;
        if (mapFirst) RenderMonitorMap(receiving);
        if (receiving) return;
        if (edgeMap.HasPair)
        {
            var info = Section("Как перейти на ПК B",
                "На любом из двух мониторов задержите курсор в полосе шириной 8 пкс у общей границы. " +
                "Быстрое пересечение оставит ввод на ПК A. На ПК B выберите край возврата. Esc вернёт курсор на исходный монитор.");
            if (link != null) AddPauseButton(info);
        }
        else RenderSideChoice();
        if (!mapFirst) RenderMonitorMap(false);
        RenderTiming();
        RenderEdgeRules();
        if (!edgeMap.HasPair)
            Section("Возврат на этот ПК", "Задержите курсор у встречного края выбранного монитора на ПК B или нажмите Esc. При удержании клавиш или кнопок мыши переход заблокирован.");
    }

    private void AddPauseButton(Panel setup)
    {
        AddButton(Row(setup), paused ? "Возобновить переходы" : "Приостановить переходы", () =>
        {
            paused = !paused;
            RefreshEdgeTimer();
            Switch(View.Edges);
        });
    }

    private void RenderSideChoice()
    {
        var setup = Section("Где находится второй ПК?",
            "Выберите сторону перехода с этого компьютера. Золотой экран обозначает этот ПК, зелёный — второй ПК.");
        var choices = new System.Windows.Controls.Primitives.UniformGrid { Columns = 5, Margin = new(-4,15,-4,0) };
        choices.SizeChanged += (_, e) => choices.Columns = e.NewSize.Width < 490 ? 3 : 5;
        setup.Children.Add(choices);
        if (link is { Controller: true } && edge != Edge.Off) AddPauseButton(setup);
        foreach (var side in Enum.GetValues<Edge>())
        {
            var stack = new StackPanel();
            stack.Children.Add(SideIcon(side));
            stack.Children.Add(new TextBlock { Text = SideLabel(side), TextAlignment = TextAlignment.Center,
                Margin = new(0,6,0,0) });
            var choice = new Button { Content = stack, Margin = new(4,0,4,6), Padding = new(3,11,3,12) };
            AutomationProperties.SetName(choice, SideLabel(side) + (edge == side ? ", выбрано" : ""));
            if (side == edge)
            {
                choice.BorderBrush = choice.Foreground = Paint.B("#F2C681");
                choice.Background = Paint.B("#30291F");
                choice.BorderThickness = new(2);
            }
            choice.Click += (_,_) =>
            {
                edge = side;
                paused = false;
                RefreshEdgeTimer();
                Switch(View.Edges);
                SaveOptions();
                selectedSide?.Focus();
            };
            if (side == edge) selectedSide = choice;
            choices.Children.Add(choice);
        }
    }

    private void RenderTiming()
    {
        var timing = Section("Задержка у края", "Курсор должен оставаться у края указанное время. Задержка действует в обе стороны.");
        var row = Row(timing);
        foreach (int delay in new[] { 50, 100, 200, 350, 500, 750 })
        {
            var b = AddButton(row, delay + " мс", () =>
            {
                edgeDelay = delay;
                RefreshEdgeTimer();
                Switch(View.Edges);
                SaveOptions();
                selectedDelay?.Focus();
            }, delay == edgeDelay);
            AutomationProperties.SetName(b, delay + " мс" + (delay == edgeDelay ? ", выбрано" : ""));
            if (delay == edgeDelay) selectedDelay = b;
        }
    }

    private Button? selectedSide, selectedDelay;
}
