using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ultax;

public partial class MainWindow
{
    private DeskLayout? savedDesk;
    private Crossing DeskRule => new(Edge.Right, edgeDelay, 0, guardSize, zoneFrom, zoneTo);
    private Edge edge;
    private EdgeMap edgeMap = EdgeMap.Empty;
    private string edgePath = "", secondPath = "";
    private Crossing? LocalRule => edge == Edge.Off || paused ? null :
        new(edge, EffectiveDelay, 0, guardSize, zoneFrom, zoneTo);
    private void ReloadEdgeMap()
    {
        if (hwnd == 0) return;
        var screens = DesktopEdge.Inventory().OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        bool changed = !edgeMap.Screens.SequenceEqual(screens);
        edgeMap = new(screens, edgePath, secondPath);
        if (link is { SupportsDesk: true } session)
        {
            var desk = session.Desk;
            var known = controller ? desk.A : desk.B;
            if (changed || known is { Length: > 0 } && screens.Length == known.Length &&
                screens.Where((s, i) => ScreenInventory.Scale(s) != known[i].Scale).Any())
                ReadScreens(session);
        }
    }
    private int screenRead;
    private async void ReadScreens(Link session)
    {
        int revision = ++screenRead;
        var screens = edgeMap.Screens.ToArray();
        var device = book.LocalId;
        if (session.Desk.Complete) session.PublishScreens([], []);
        RefreshPointer();
        ScreenSpec[] info;
        try
        {
            info = await Task.Run(() => ScreenInventory.Read(screens, device, true)).WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException) { info = ScreenInventory.Read(screens, device, false); }
        if (link != session || revision != screenRead || session.IsClosed) return;
        session.PublishScreens(screens, info);
        RefreshEdgeTimer();
        if (current is View.Edges or View.Home or View.Options) Switch(current);
    }
    private int edgeDelay;
    private int EffectiveDelay => Crossing.EffectiveDelay(edgeDelay, edgeMap.HasPair, link?.SupportsV8 != false);
    private readonly EdgeGate gate = new();
    private readonly EdgeGate otherGate = new();
    private EdgeReturn? pendingReturn;
    private readonly DispatcherTimer watchEdge = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(8) };

    private void ConnectEdges(Link session)
    {
        session.EdgeChanged += () => Dispatcher.InvokeAsync(() =>
        {
            if (link != session) return;
            RefreshEdgeTimer();
            if (current == View.Edges && controller && !session.SupportsDesk) updateMapStatus?.Invoke();
            else if (current is View.Edges or View.Home or View.Options) Switch(current);
        });
        session.ReturnOffered += (id, offset, side, routeId) => Dispatcher.InvokeAsync(() =>
        {
            if (link != session || session.Current.Id != id || routeId != 0 && !session.CanReturnViaMap) return;
            if (control?.RequestId != id || !DesktopEdge.Free)
            {
                session.DeferReturn(id, routeId, offset);
                return;
            }
            control.ReturnAt(offset, side, routeId);
        });
        session.ReturnDeferred += (id, routeId, offset) => Dispatcher.InvokeAsync(() =>
        {
            if (link == session) pendingReturn?.Busy(id, routeId, offset, Environment.TickCount64);
        });
        session.Declined += id => Dispatcher.InvokeAsync(() =>
        {
            if (link != session || control?.RequestId != id) return;
            control.Close();
            Footer.Text = "Переход отклонён. Проверьте выбранные экраны и отпустите клавиши на втором ПК.";
        });
        if (session.SupportsDesk) ReadScreens(session);
        RefreshEdgeTimer();
    }

    private void RefreshEdgeTimer()
    {
        RefreshPointer();
        if (sendingDrag is { } drag && (link != drag.Session || !controller && !drag.Session.Active))
            FinishDrag(drag);
        if (sendingDrag == null) CloseDropZone();
        gate.Reset();
        otherGate.Reset();
        pendingReturn = null;
        if (link is { SupportsDesk: true } desk)
        {
            if (!DisplayBlocksInput && controller) desk.ConfigureDesk(savedDesk, DeskRule, !paused);
            var state = desk.Edges;
            if (state.Routes.Mapped is { } tracks) foreach (var track in tracks) track.Gate.Reset();
            watchEdge.IsEnabled = !desk.VideoBlocksInput && !DisplayBlocksInput && state.Ready &&
                (controller ? control == null && !paused : desk.CanReturnViaMap || desk.SupportsFiles && desk.Access.Send);
            return;
        }
        if (link != null && !DisplayBlocksInput)
            link.ConfigureEdges(edgeMap, controller ? LocalRule : null);
        watchEdge.IsEnabled = link != null && !link.VideoBlocksInput && !DisplayBlocksInput && (controller
            ? control == null && LocalRule != null && (!edgeMap.HasPair || link.SupportsPairs) &&
                (link.MappedEdges ? link.Edges.Ready : DesktopEdge.Single && edgeMap.Selected != null)
            : link.Current.Route != null);
    }

    private void WatchEdge(object? sender, EventArgs args)
    {
        var session = link;
        if (session == null || starting || control != null || session.VideoBlocksInput || DisplayBlocksInput ||
            monitorLabels.Count != 0) return;
        long now = Environment.TickCount64;
        var (id, route) = session.Current;
        var state = session.Edges;
        if (WatchDrag(session, state)) { pendingReturn = null; return; }
        if (session.MappedEdges && !state.Ready) { gate.Reset(); otherGate.Reset(); return; }
        if (state.Routes.Mapped is { } tracks && state.Rule is Crossing deskRule)
        {
            if (controller ? id != 0 : !session.CanReturnViaMap) return;
            var cursor = DesktopEdge.CursorState();
            if (pendingReturn is { } attempt)
            {
                var seam = attempt.Track;
                var sample = cursor is { Flags: 1 } pos ? seam.Point(pos.X, pos.Y) : default;
                if (!attempt.Valid(id, state.Routes.ById(seam.RouteId), sample, DesktopInput.GetForegroundWindow(), now))
                    pendingReturn = null;
                else
                {
                    if (attempt.Due(now) && DesktopEdge.Free && attempt.Take(sample, now) is int retry)
                        OfferReturn(session, id, retry, seam.Side, routeId: seam.RouteId);
                    return;
                }
            }
            foreach (var exit in tracks)
            {
                var point = cursor is { Flags: 1 } c ? exit.Point(c.X, c.Y) : default;
                int delay = Crossing.EffectiveDelay(deskRule.Delay, exit.Depth > 1, true);
                if (exit.Gate.Sample(point, exit.Side, delay, now, mapped: exit) is not int pos) continue;
                if (!controller && session.SupportsMappedReturn)
                {
                    var visit = new EdgeReturn(id, exit, point.Along(exit.Side), DesktopInput.GetForegroundWindow(), now);
                    pendingReturn = visit;
                    if (!DesktopEdge.Free)
                    {
                        handoffs.Record(HandoffStep.ReturnBusy, session, id, exit.Side);
                        return;
                    }
                    if (visit.Take(point, now) is int initial)
                        OfferReturn(session, id, initial, exit.Side, routeId: exit.RouteId);
                }
                else if (!DesktopEdge.Free) return;
                else if (!controller) OfferReturn(session, id, pos, exit.Side, routeId: exit.RouteId);
                else if (BlockedByApp()) Footer.Text = "Переход отключён для активной программы.";
                else _ = StartControl(deskRule with { Side = exit.Side, Offset = pos, RouteId = exit.RouteId });
                return;
            }
            return;
        }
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
            else if (route is Crossing from) OfferReturn(session, id, offset, exit.Side, exit.Side == from.Side);
            return;
        }
        var track = state.Track;
        if (controller && id == 0)
        {
            var position = gate.Sample(DesktopEdge.Read(track), edge, EffectiveDelay, now, guardSize, zoneFrom, zoneTo, track);
            if (position is int offset && DesktopEdge.Free)
            {
                if (BlockedByApp()) Footer.Text = "Переход отключён для активной программы.";
                else _ = StartControl(new Crossing(edge, EffectiveDelay, offset, guardSize, zoneFrom, zoneTo));
            }
        }
        else if (!controller && route is Crossing entry)
        {
            var position = gate.Sample(DesktopEdge.Read(track), entry.Reverse, entry.Delay, now,
                entry.Guard, entry.From, entry.To, track);
            if (position is int offset && DesktopEdge.Free) OfferReturn(session, id, offset, entry.Reverse);
        }
    }

    private static string SideLabel(Edge side) => side switch
    {
        Edge.Left => "Слева", Edge.Right => "Справа", Edge.Top => "Сверху", Edge.Bottom => "Снизу",
        _ => "Выкл."
    };

    private void UpdateDiagram(bool receiving)
    {
        var side = link is { SupportsDesk: true } connected
            ? connected.Edges.Track?.Side ?? Edge.Off : receiving ? Edge.Off : edge;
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
            link?.SupportsDesk == true ? state.Ready ? "Карта активна" : "Настроить карту" :
            link == null && savedDesk != null ? "Карта экранов" :
            link?.MappedEdges == true && state.Rule != null && !state.Ready ? "Проверить экраны" :
            receiving ? "Монитор приёма" : edgeMap.HasPair ? "Между экранами" :
            side == Edge.Off ? "Настроить переход" : $"{SideLabel(side)}  ·  {EffectiveDelay} мс";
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
        if (link is { SupportsDesk: true } session)
        {
            RenderDesk(session);
            return;
        }
        if (link == null)
        {
            if (savedDesk != null && !legacyEditor) { RenderDesk(null); return; }
            var offline = legacyEditor ?
                Section("Прежние версии", "Эти параметры действуют при подключении ПК без поддержки общей карты.") :
                Section("Карта экранов", "Сначала подключите второй ПК. На карте появятся мониторы обоих компьютеров. Сохранённую карту можно изменять без подключения.");
            OfflineControls(offline);
            if (!legacyEditor) return;
        }
        bool receiving = link is { Controller: false };
        bool mapFirst = receiving || edgeMap.Screens.Count != 1 || edgePath.Length > 0;
        if (mapFirst) RenderMonitorMap(receiving);
        if (receiving) return;
        if (edgeMap.HasPair)
        {
            var info = Section("Как перейти на ПК B",
                "На любом из двух мониторов задержите курсор в полосе шириной 8 пкс у общей границы. " +
                $"Быстрое пересечение оставит ввод на ПК A. На ПК B выберите край возврата. {ReturnLabel} вернёт курсор на исходный монитор.");
            if (link != null) AddPauseButton(info);
        }
        else RenderSideChoice();
        if (!mapFirst) RenderMonitorMap(false);
        RenderTiming();
        RenderEdgeRules();
        if (!edgeMap.HasPair)
            Section("Возврат на этот ПК", $"Подведите курсор к встречному краю монитора на ПК B или нажмите {ReturnLabel}. Для обычного перехода отпустите клавиши и кнопки мыши.");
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
        var timing = Section("Задержка у края", "0 мс — переход сразу. На общей границе двух мониторов и для старых версий минимум 50 мс.");
        var row = Row(timing);
        foreach (int delay in new[] { 0, 50, 100, 200, 350, 500, 750 })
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
