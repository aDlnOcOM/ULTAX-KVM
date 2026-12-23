using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Ultax;

public partial class MainWindow
{
    private readonly List<Window> monitorLabels = [];
    private readonly DispatcherTimer hideLabels = new() { Interval = TimeSpan.FromSeconds(3) };
    private Action? updateMapStatus;

    private void CloseMonitorLabels()
    {
        hideLabels.Stop();
        foreach (var label in monitorLabels) label.Close();
        monitorLabels.Clear();
    }

    private void IdentifyMonitors()
    {
        if (hwnd == 0 || link?.Active == true || DisplayBlocksInput || link?.VideoBlocksInput == true) return;
        CloseMonitorLabels();
        var currentScreens = DesktopEdge.Inventory();
        if (currentScreens.Length != edgeMap.Screens.Count || !edgeMap.Screens.All(currentScreens.Contains))
        {
            EdgesClick(this, new());
            return;
        }
        gate.Reset();
        otherGate.Reset();
        foreach (var screen in currentScreens)
        {
            var block = new StackPanel();
            var name = Text(MonitorCaption(screen.Name.Replace(@"\\.\", ""), VideoToken(screen)), "Heading");
            name.MaxWidth = 440;
            name.TextWrapping = TextWrapping.Wrap;
            name.Foreground = Paint.B("#F2C681");
            block.Children.Add(name);
            block.Children.Add(Text($"ULTAX KVM    ·    {screen.Width} × {screen.Height}"));
            var label = new Window
            {
                Title = "ULTAX KVM · Экран", ShowActivated = false, ShowInTaskbar = false, Topmost = true,
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.WidthAndHeight, Background = Paint.B("#15181D"),
                Content = new Border { Child = block, BorderThickness = new(1), BorderBrush = Paint.B("#F2C681"),
                    Padding = new(28,18,28,18) }
            };
            label.MouseLeftButtonUp += (_,_) => CloseMonitorLabels();
            monitorLabels.Add(label);
            label.Show();
            ControlWindow.Position(new WindowInteropHelper(label).Handle, screen,
                (screen.X + screen.Width / 2, screen.Y + screen.Height / 2));
        }
        hideLabels.Start();
    }

    private static string EdgeProblem(EdgeStatus status, bool peer) => (status, peer) switch
    {
        (EdgeStatus.Choose, true) => "На ПК B выберите монитор в разделе «Экраны».",
        (EdgeStatus.Missing, true) => "На ПК B недоступен сохранённый монитор.",
        (EdgeStatus.Blocked, true) => "На ПК B нет свободного участка встречного края.",
        (EdgeStatus.Ambiguous, true) => "Проверьте расположение мониторов на ПК B.",
        (EdgeStatus.Waiting, _) => "Ждём подтверждения схемы от ПК B.",
        (EdgeStatus.Choose, _) => "Выберите один монитор на схеме.",
        (EdgeStatus.Missing, _) => "Сохранённый монитор отключён. Выберите другой.",
        (EdgeStatus.Blocked, _) => "Край закрыт соседним монитором или настройками участка. Выберите другой край или измените границы.",
        (EdgeStatus.Ambiguous, _) => "Проверьте список экранов и отключите дублирование в Windows.",
        _ => ""
    };

    private void ChooseMonitor(string path, string next = "", Edge? direction = null)
    {
        if (link?.Active == true || DisplayBlocksInput || link?.VideoBlocksInput == true) return;
        var map = new EdgeMap(edgeMap.Screens.ToArray(), path, next);
        if (path.Length > 0 && (!map.Valid || map.Selected == null)) return;
        Edge side = direction ?? (edgeMap.HasPair ? Edge.Off : edge);
        if (map.HasPair && (map.Selected is not { } first || map.Second is not { } second ||
            side == Edge.Off || EdgeMap.SharedSide(first, second) != side)) return;
        Crossing? plan = side == Edge.Off || paused && direction == null ? null :
            new(side, Crossing.EffectiveDelay(edgeDelay, map.HasPair, link?.SupportsV8 != false), 0, guardSize, zoneFrom, zoneTo);
        if (link is { } session && !session.ConfigureEdges(map, controller ? plan : null))
        {
            Footer.Text = "Верните управление на ПК A перед сменой монитора.";
            return;
        }
        edgePath = path;
        secondPath = next;
        edge = side;
        if (direction != null) paused = false;
        edgeMap = map;
        RefreshEdgeTimer();
        Switch(View.Edges);
        SaveOptions();
    }

    private void RenderPairChoice(Panel panel, bool locked)
    {
        if (edgeMap.Screens.Count < 2 && !edgeMap.HasPair) return;
        var label = Text("Положение ПК B");
        label.Margin = new(0,9,0,0);
        panel.Children.Add(label);
        var choices = new WrapPanel { Margin = new(0,7,0,0) };
        panel.Children.Add(choices);
        var first = edgeMap.Selected;
        AddButton(choices, "У внешнего края", () => ChooseMonitor(first?.Path ?? "", "", Edge.Off),
            !edgeMap.HasPair).IsEnabled = !locked && edgeMap.HasPair;
        if (first != null && edgeMap.Valid && link?.SupportsPairs != false)
        {
            foreach (var screen in edgeMap.Screens)
            {
                var side = EdgeMap.SharedSide(first, screen);
                if (side == Edge.Off) continue;
                string name = first.Name.Replace(@"\\.\", ""), other = screen.Name.Replace(@"\\.\", "");
                if (side is Edge.Left or Edge.Top) (name, other) = (other, name);
                string arrow = side is Edge.Top or Edge.Bottom ? " ↕ " : " ↔ ";
                bool selected = edgeMap.Second == screen && side == edge;
                var option = AddButton(choices, name + arrow + "ПК B" + arrow + other,
                    () => ChooseMonitor(first.Path, screen.Path, side), selected);
                AutomationProperties.SetName(option, $"ПК B между {name} и {other}" + (selected ? ", выбрано" : ""));
                option.IsEnabled = !locked;
            }
        }
        foreach (Button b in choices.Children) b.Margin = new(0,0,8,4);
    }

    private void RenderMonitorMap(bool receiving)
    {
        if (link is { MappedEdges: false })
        {
            Section("Режим совместимости", "Для перехода с несколькими мониторами установите 0.1.0 на оба ПК. " +
                "С прежними версиями доступен переход при одном мониторе на каждом ПК. Горячая клавиша работает отдельно.");
            if (!receiving && edgeMap.HasPair)
                AddButton(Row(Body), "Сбросить выбор", () => ChooseMonitor("", "", Edge.Off));
            return;
        }
        var state = link?.Edges ?? default;
        var rule = receiving ? state.Rule : LocalRule;
        bool paired = receiving ? state.Paired : edgeMap.HasPair;
        var routes = edgeMap.Routes(rule, receiving, paired);
        var status = routes.Status;
        var track = routes.First;
        bool locked = link?.Active == true || link?.VideoBlocksInput == true || DisplayBlocksInput;
        string hint = paired ? receiving
            ? "Оба зелёных края возвращают управление на ПК A. Каждый край ведёт на свой монитор."
            : "ПК B находится между выбранными мониторами. Зелёные полосы показывают место перехода."
            : receiving
            ? "Выберите монитор для приёма и возврата. Сторону, задержку и границы задаёт ПК A."
            : "Выберите монитор для перехода и возврата. Зелёная линия отмечает доступный участок края.";
        var panel = Section(receiving ? "Монитор приёма" : "Монитор перехода", hint);
        if (edgeMap.Valid)
        {
            Edge blocked = status == EdgeStatus.Blocked && rule is Crossing plan
                ? receiving ? plan.Reverse : plan.Side : Edge.Off;
            var diagram = new MonitorMapView(edgeMap, routes, blocked, d =>
            {
                if (d != edgeMap.Selected) ChooseMonitor(d.Path);
            }) { IsEnabled = !locked };
            AutomationProperties.SetName(diagram, "Схема мониторов этого ПК. Для выбора доступны кнопки под схемой.");
            panel.Children.Add(diagram);
        }
        var buttons = new WrapPanel { Margin = new(0,14,0,0) };
        panel.Children.Add(buttons);
        foreach (var screen in edgeMap.Screens)
        {
            bool chosen = edgeMap.Selected == screen;
            var option = AddButton(buttons, screen.Name.Replace(@"\\.\", ""), () =>
            {
                if (!chosen || !paired) ChooseMonitor(screen.Path);
            }, chosen);
            option.IsEnabled = !locked && edgeMap.Valid;
            option.ToolTip = $"{DisplayCaption(screen)}    ·    {screen.Width} × {screen.Height}    ·    X {screen.X}  Y {screen.Y}";
            AutomationProperties.SetName(option, $"{option.ToolTip}" + (chosen ? ", выбрано" : ""));
        }
        if (edgeMap.Screens.Count > 1 && edgeMap.Valid)
            AddButton(buttons, "Показать номера", IdentifyMonitors).IsEnabled = !locked;
        if (edgePath.Length > 0)
            AddButton(buttons, "Сбросить выбор", () => ChooseMonitor("")).IsEnabled = !locked;
        if (edgeMap.Screens.Count == 0)
            AddButton(buttons, "Обновить", () => EdgesClick(this, new())).IsEnabled = !locked;
        foreach (Button button in buttons.Children)
        {
            button.Margin = new(0,0,8,6);
            button.Padding = new(9,8,9,8);
        }
        if (!receiving) RenderPairChoice(panel, locked);
        var text = Text("");
        text.Margin = new(0,7,0,0);
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        updateMapStatus = () =>
        {
            var latest = link?.Edges ?? default;
            text.Text = locked ? "Для настройки верните ввод на этот ПК и дождитесь готовности экранов." :
                paired && link?.SupportsPairs == false ? "Для режима между мониторами обновите оба ПК до 0.1.0." :
                !edgeMap.Valid ? EdgeProblem(EdgeStatus.Ambiguous, false) :
                edgeMap.Selected == null ? EdgeProblem(edgePath.Length == 0 ? EdgeStatus.Choose : EdgeStatus.Missing, false) :
                rule == null ? receiving ? "На ПК A переход выключен." : paused ? "Переходы на паузе." : "Выберите сторону второго ПК." :
                paired && status == EdgeStatus.Blocked ? receiving ?
                    "Выберите монитор с двумя свободными краями." :
                    "Проверьте общую границу мониторов, зону и защиту углов." :
                status != EdgeStatus.Ready ? EdgeProblem(status, false) :
                !receiving && paired && latest.Peer == EdgeStatus.Blocked ? "На ПК B выберите монитор с двумя свободными краями." :
                !receiving && link != null && latest.Peer != EdgeStatus.Ready ? EdgeProblem(latest.Peer, true) :
                (paired ? "Два направления" : SideLabel(track!.Side)) +
                $"    ·    {track!.Length} пкс    ·    {rule.Value.Delay} мс    ·    " +
                    (link == null ? "Проверка второго ПК после подключения" : receiving ? "Встречный край доступен" : "Оба ПК готовы");
            text.Foreground = Paint.B(!locked && status == EdgeStatus.Ready && latest.Ready ? "#72DCB6" : "#F2C681");
        };
        updateMapStatus();
        panel.Children.Add(text);
        if (receiving)
            Section("Возврат управления", "Задержите курсор на зелёном участке края, чтобы вернуть ввод на ПК A. " +
                $"Для отключения ПК в режиме KVM нажмите {Shortcut}.");
    }

    private void PreviewEdgeMap(int page)
    {
        var first = new Display(1, 2560, 1440, 1, "DISPLAY1", "", "first");
        var second = new Display(2, 1920, 1080, 0, "DISPLAY2", "", "second", -1920, 360);
        var portrait = new Display(3, 1080, 1920, 0, "DISPLAY3", "", "portrait", 2560, -480);
        Display[] layout = page == 32 ? [first, second] : [first, second, portrait];
        edgePath = page switch { 32 or 33 => "first", 34 => "", 35 => "gone", _ => "portrait" };
        edge = page == 32 ? Edge.Left : Edge.Right;
        if (page >= 38)
        {
            layout = page == 39 ? [first, second with { X = 320, Y = 1440 }] :
                page == 40 ? [first] : [first, portrait];
            edgePath = "first";
            secondPath = page switch { 39 => "second", 40 => "", 41 => "disconnected", _ => "portrait" };
            edge = page == 39 ? Edge.Bottom : Edge.Right;
        }
        edgeMap = new(layout, edgePath, secondPath);
        peerName = "STUDIO-PC";
        controller = page is not (36 or 40);
        protocol = "TLS 1.3";
        link = new Link(controller, new SelfTest.FakeInput(), mappedEdges: true, edgePairs: page != 42);
        link.ConfigureEdges(edgeMap, controller ? LocalRule : null);
        if (controller && page != 42)
            link.Receive(new(Op.EdgeReply, 1, (int)(page == 37 ? EdgeStatus.Choose : EdgeStatus.Ready)));
        else if (!controller)
            link.Receive(new Crossing(Edge.Left, 350, 0, 32, 10, 90).Request(1) with
                { Kind = page == 40 ? Op.EdgePairPlan : Op.EdgePlan });
        Switch(View.Edges);
    }
}
