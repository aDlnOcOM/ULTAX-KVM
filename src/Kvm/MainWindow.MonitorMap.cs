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
        if (hwnd == 0 || link?.Active == true || DisplayPending || link?.Video.Busy == true) return;
        CloseMonitorLabels();
        var currentScreens = DesktopEdge.Inventory();
        if (currentScreens.Length != edgeMap.Screens.Count || !edgeMap.Screens.All(currentScreens.Contains))
        {
            EdgesClick(this, new());
            return;
        }
        gate.Reset();
        ClosePrompt();
        foreach (var screen in currentScreens)
        {
            var block = new StackPanel();
            var name = Text(screen.Name.Replace(@"\\.\", ""), "Heading");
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

    private void ChooseMonitor(string path)
    {
        if (link?.Active == true || DisplayPending || link?.Video.Busy == true) return;
        var map = new EdgeMap(edgeMap.Screens.ToArray(), path);
        if (path.Length > 0 && (!map.Valid || map.Selected == null)) return;
        if (link is { MappedEdges: true } session && !session.ConfigureEdges(map, controller ? LocalRule : null))
        {
            Footer.Text = "Верните управление на ПК A перед сменой монитора.";
            return;
        }
        edgePath = path;
        edgeMap = map;
        RefreshEdgeTimer();
        Switch(View.Edges);
        SaveOptions();
    }

    private void RenderMonitorMap(bool receiving)
    {
        if (link is { MappedEdges: false })
        {
            Section("Режим совместимости", "Для перехода с несколькими мониторами обновите оба ПК до 0.0.8. " +
                "С прежними версиями доступен переход при одном мониторе на каждом ПК. Горячая клавиша работает отдельно.");
            return;
        }
        var state = link?.Edges ?? default;
        var rule = receiving ? state.Rule : LocalRule;
        var (status, track) = edgeMap.Resolve(rule, receiving);
        bool locked = link?.Active == true || link?.Video.Busy == true || DisplayPending;
        string hint = receiving
            ? "Выберите монитор для приёма и возврата. Сторону, задержку и границы задаёт ПК A."
            : "Выберите монитор для перехода и возврата. Зелёная линия отмечает доступный участок края.";
        var panel = Section(receiving ? "Монитор приёма" : "Монитор перехода", hint);
        if (edgeMap.Valid)
        {
            Edge blocked = status == EdgeStatus.Blocked && rule is Crossing plan
                ? receiving ? plan.Reverse : plan.Side : Edge.Off;
            var diagram = new MonitorMapView(edgeMap, track, blocked, d => ChooseMonitor(d.Path)) { IsEnabled = !locked };
            AutomationProperties.SetName(diagram, "Схема мониторов этого ПК. Для выбора доступны кнопки под схемой.");
            panel.Children.Add(diagram);
        }
        var buttons = new WrapPanel { Margin = new(0,14,0,0) };
        panel.Children.Add(buttons);
        foreach (var screen in edgeMap.Screens)
        {
            bool chosen = edgeMap.Selected == screen;
            var option = AddButton(buttons, screen.Name.Replace(@"\\.\", ""), () => ChooseMonitor(screen.Path), chosen);
            option.IsEnabled = !locked && edgeMap.Valid;
            option.ToolTip = $"{screen.Label}    ·    {screen.Width} × {screen.Height}    ·    X {screen.X}  Y {screen.Y}";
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
        var text = Text("");
        text.Margin = new(0,7,0,0);
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        updateMapStatus = () =>
        {
            var latest = link?.Edges ?? default;
            text.Text = locked ? "Настройка доступна после возврата в KVM и остановки удалённого ввода." :
                !edgeMap.Valid ? EdgeProblem(EdgeStatus.Ambiguous, false) :
                edgeMap.Selected == null ? EdgeProblem(edgePath.Length == 0 ? EdgeStatus.Choose : EdgeStatus.Missing, false) :
                rule == null ? receiving ? "На ПК A переход выключен." : paused ? "Переходы на паузе." : "Выберите сторону второго ПК." :
                status != EdgeStatus.Ready ? EdgeProblem(status, false) :
                !receiving && link != null && latest.Peer != EdgeStatus.Ready ? EdgeProblem(latest.Peer, true) :
                $"{SideLabel(track!.Side)}    ·    {track.Length} пкс    ·    {rule.Value.Delay} мс    ·    " +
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
        edgeMap = new(layout, edgePath);
        peerName = "STUDIO-PC";
        controller = page != 36;
        protocol = "TLS 1.3";
        link = new Link(controller, new SelfTest.FakeInput(), mappedEdges: true);
        link.ConfigureEdges(edgeMap, controller ? LocalRule : null);
        if (controller)
            link.Receive(new(Op.EdgeReply, 1, (int)(page == 37 ? EdgeStatus.Choose : EdgeStatus.Ready)));
        else
            link.Receive(new Crossing(Edge.Left, 350, 0, 32, 10, 90).Request(1) with { Kind = Op.EdgePlan });
        Switch(View.Edges);
    }
}
