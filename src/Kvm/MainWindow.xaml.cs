using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Ultax;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    private enum View { Home, Connection, Options, Help, Edges, Profiles, Clipboard, Sound, Video }
    private View current;
    private IPAddress[] addresses;
    private int selectedIp;
    private string address => addresses.ElementAtOrDefault(selectedIp)?.ToString() ?? "Нет локальной сети";
    private string destination = "";
    private string peerName = "", protocol = "", status = "";
    private string? code;
    private TaskCompletionSource<bool>? approval;
    private CancellationTokenSource? connecting;
    private bool controller;
    private Link? link;
    private ControlWindow? control;
    private nint hwnd;
    private bool exiting, starting;
    private readonly Hotkeys hotkeys;
    private double speed = 1;
    private static readonly string SettingsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ULTAXKVM", "settings.txt");
    private readonly DispatcherTimer check = new() { Interval = TimeSpan.FromMilliseconds(350) };

    public MainWindow() : this(false) { }
    internal MainWindow(bool preview)
    {
        hotkeys = preview ? new((_,_,_) => true, _ => { }) :
            new((id, mask, vk) => DesktopInput.RegisterHotKey(hwnd, id, mask, vk),
            id => DesktopInput.UnregisterHotKey(hwnd, id));
        InitializeComponent();
        Root.SizeChanged += (_, e) => AdaptLayout(e.NewSize);
        HomeNav.TabIndex = 0;
        ConnectNav.TabIndex = 1;
        ProfilesNav.TabIndex = 2;
        EdgesNav.TabIndex = 3;
        OptionsNav.TabIndex = 4;
        ClipboardNav.TabIndex = 5;
        AudioNav.TabIndex = 6;
        VideoNav.TabIndex = 7;
        HelpNav.TabIndex = 8;
        Action.TabIndex = 9;
        EdgeLink.TabIndex = 10;
        OtherMonitor.TabIndex = 11;
        addresses = preview ? [IPAddress.Parse("192.168.1.24")] : Lan.Addresses();
        if (!preview) LoadProfiles();
        LocalName.Text = preview ? "DESKTOP-A" : Environment.MachineName;
        Port.Text = Lan.Port.ToString();
        LeftMonitor.Number = 1;
        Switch(View.Home);
        if (preview) return;
        SourceInitialized += (_,_) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                const int cornerPreference = 33;
                int square = 1;
                DwmSetWindowAttribute(hwnd, cornerPreference, ref square, sizeof(int));
            }
            HwndSource.FromHwnd(hwnd)?.AddHook(Messages);
            Height = Math.Max(MinHeight, Math.Min(Height, SystemParameters.WorkArea.Height-20));
            Width = Math.Max(MinWidth, Math.Min(Width, SystemParameters.WorkArea.Width-20));
            ReloadEdgeMap();
            RefreshKey();
        };
        StateChanged += (_,_) => Root.Margin = WindowState == WindowState.Maximized ? new Thickness(6) : new Thickness(0);
        check.Tick += (_,_) =>
        {
            RefreshTray();
            if (link != null && DesktopInput.UltaxDesktopReady() == 0) Cancel("Рабочий стол недоступен. Подключитесь заново.");
            if (DesktopInput.NeedsCleanup && DesktopInput.UltaxDesktopReady() != 0) new DesktopInput().Release();
        };
        watchEdge.Tick += WatchEdge;
        hideLabels.Tick += (_,_) => CloseMonitorLabels();
        soundTimer.Tick += (_,_) => UpdateSoundMeter();
        check.Start();
        SystemEvents.SessionSwitch += SessionChanged;
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
        SystemEvents.PowerModeChanged += PowerChanged;
        Closing += (_,args) =>
        {
            if (!quitting && tray != null && !Dispatcher.HasShutdownStarted)
            {
                args.Cancel = true;
                Dispatcher.InvokeAsync(() =>
                {
                    if (!quitting && !exiting && IsVisible) HideInTray();
                });
                return;
            }
            exiting = true;
            if (tray != null)
            {
                Application.Current.SessionEnding -= EndSession;
                tray.Dispose();
                tray = null;
            }
            SystemEvents.SessionSwitch -= SessionChanged;
            SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            SystemEvents.PowerModeChanged -= PowerChanged;
            check.Stop();
            CloseMonitorLabels();
            Cancel("");
            hotkeys.Clear();
        };
    }

    private void SessionChanged(object sender, SessionSwitchEventArgs e) =>
        Dispatcher.InvokeAsync(() => Cancel("Сеанс Windows изменился."));
    private void DisplayChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(() =>
    {
        if (exiting) return;
        parkedCursor.Clear();
        if (link?.Current.Route != null || control != null)
            Cancel("Конфигурация экрана изменилась. Подключитесь заново.");
        else
        {
            VideoDisplaysChanged();
            ReloadEdgeMap();
            RefreshEdgeTimer();
            if (current == View.Edges) Switch(current);
        }
    });
    private void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) Dispatcher.InvokeAsync(() => Cancel("Переход в спящий режим."));
    }

    private nint Messages(nint win, int message, nint w, nint l, ref bool handled)
    {
        if (TrayMessage(message, w, l)) { handled = true; return 0; }
        const int wmNcHitTest = 0x84, htMaxButton = 9;
        if (message == wmNcHitTest && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
            MaximizeButton.IsVisible && OnMaximizeButton(
                MaximizeButton.PointFromScreen(ScreenPointFromMessage(l)), MaximizeButton.RenderSize))
        {
            // Let Windows 11 handle the caption button and show its snap menu.
            handled = true;
            return htMaxButton;
        }
        if (message == 0x031D && listening) LocalCopy(false);
        if (message == 0x312 && activeRecorder != null && (hotkeys.IsMode(w) || hotkeys.IsInput(w)))
        {
            handled = true;
            activeRecorder(hotkeys.IsMode(w) ? bindings.Show : bindings.Input);
            return 0;
        }
        if (message == 0x312 && hotkeys.IsMode(w))
        {
            handled = true;
            _ = ToggleMode(() => DesktopEdge.Free);
        }
        if (message == 0x312 && hotkeys.IsInput(w))
        {
            handled = true;
            if (link?.Video.Busy == true) StopVideo();
            else if (DisplayPending) StopTransition();
            else if (!controller) Cancel("Соединение закрыто на этом ПК.");
            else if (sendingDrag != null || receivingDrag != 0) CancelDrag();
            else if (control != null) control.Close();
            else _ = StartControl();
        }
        return 0;
    }

    private void RefreshKey()
    {
        if (link == null) hotkeys.Clear();
        else if (!hotkeys.TrySet(bindings.Input, quickSource == null ? default : bindings.Show))
            Footer.Text = "Сочетание занято. Выберите другую клавишу в разделе «Управление».";
    }

    private void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Exit(object sender, RoutedEventArgs e) => Close();
    private void HomeClick(object sender, RoutedEventArgs e) => Switch(View.Home);
    private void ConnectClick(object sender, RoutedEventArgs e) => Switch(View.Connection);
    private void OptionsClick(object sender, RoutedEventArgs e) => Switch(View.Options);
    private void EdgesClick(object sender, RoutedEventArgs e)
    {
        ReloadEdgeMap();
        RefreshEdgeTimer();
        Switch(View.Edges);
    }
    private void HelpClick(object sender, RoutedEventArgs e) => Switch(View.Help);
    private void ProfilesClick(object sender, RoutedEventArgs e) => Switch(View.Profiles);
    private void ClipboardClick(object sender, RoutedEventArgs e) => Switch(View.Clipboard);
    private void CopyIp(object sender, RoutedEventArgs e)
    {
        if (addresses.Length == 0) { Footer.Text = "Подключите ПК к локальной сети."; return; }
        try { Clipboard.SetText(address); Footer.Text = "IP-адрес скопирован"; }
        catch (COMException) { Footer.Text = "Буфер обмена занят."; }
    }

    private async void ActionClick(object sender, RoutedEventArgs e)
    {
        if (link?.Video.Busy == true || DisplayPending) Switch(View.Video);
        else if (link is { Controller: true }) await StartControl();
        else Switch(View.Connection);
    }

    private void Switch(View next)
    {
        CloseMonitorLabels();
        updateMapStatus = null;
        current = next;
        var pages = new[] {HomeNav, ConnectNav, OptionsNav, HelpNav, EdgesNav, ProfilesNav, ClipboardNav, AudioNav, VideoNav};
        for (int i = 0; i < pages.Length; ++i) pages[i].Tag = (int)next == i ? "Current" : null;
        PageTitle.Text = next switch
        {
            View.Connection => "Подключение", View.Options => "Управление",
            View.Profiles => "Профили устройств", View.Clipboard => "Буфер обмена", View.Sound => "Общий звук",
            View.Video => "Трансляция",
            View.Help => "Справка", View.Edges => "Расположение экранов", _ => "Рабочее место"
        };
        bool home = next == View.Home;
        bool connected = link != null;
        bool active = connected && link!.Active;
        Action.Visibility = Dashboard.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        if (home) Dashboard.ScrollToTop();
        Page.Visibility = home ? Visibility.Collapsed : Visibility.Visible;
        bool presenting = link?.Video.Busy == true;
        ActionText.Text = presenting || DisplayPending ? "К трансляции" : connected ? (controller ? "Управлять ПК" : "Открыть сеанс") :
            connecting != null ? "К подключению" : "Подключить ПК";
        ActionGlyph.Data = Geometry.Parse(connected || connecting != null ? "M2,8 H14 M9,3 L14,8 9,13" : "M8,2 V14 M2,8 H14");
        AutomationProperties.SetName(Action, ActionText.Text);
        AutomationProperties.SetName(OtherMonitor, ActionText.Text);
        Ip.Text = address;
        ShortcutText.Text = Shortcut;
        bool receiving = connected && !controller;
        UpdateDiagram(receiving);
        ShortcutAction.Text = presenting ? "Остановить показ" : CheckingLayout ? "К проверке" :
            DisplayPending ? "Отменить переход" :
            receiving ? "Отключить ПК" : "Переключить ПК";
        ReturnKey.Text = quickSource != null ? ModeShortcut : presenting ? (receiving ? "F11" : "Tab") : receiving ? "Alt + F4" : ReturnLabel;
        ReturnAction.Text = quickSource != null ? (CheckingLayout ? "К проверке" : presenting || DisplayPending ? "К режиму KVM" : "Начать показ") :
            presenting ? (receiving ? "Полный экран в просмотре" : "Следующий элемент") :
            receiving ? "Закрыть окно ULTAX KVM" : "Вернуть управление";
        RightMonitor.Number = connected ? 2 : 0;
        RightMonitor.InvalidateVisual();
        Wire.Linked = connected;
        Wire.InvalidateVisual();
        ModeText.Text = CheckingLayout ? (checking == null ? "Проверьте экраны" : "Проверка экранов") :
            presenting ? (videoReady ? "Трансляция экрана" : "Подготовка показа") :
            DisplayPending ? "Подготовка экрана" :
            connected ? (active ? "Удалённое управление" : "Соединение активно") :
            connecting != null ? "Подключение" : "Локальный режим";
        var alias = book.Devices.GetValueOrDefault(selectedId)?.Label;
        PeerName.Text = connected ? alias ?? peerName : "Второй компьютер";
        PeerName.ToolTip = connected ? peerName : null;
        PeerInfo.Text = connected ? (controller ? "Управляемый ПК" : "Управляющий ПК") :
            connecting != null ? "Ожидание" : "Не подключён";
        if (connected && alias != null && alias != peerName) PeerInfo.Text = peerName + "  ·  " + PeerInfo.Text;
        Footer.Text = active ? (controller ? "Ввод на " : "Ввод от ") + peerName :
            status.Length > 0 ? status : "Ввод на этом ПК";
        SecureText.Text = connected ? $"Защищено  ·  {protocol}" : "Нет соединения";
        UpdateSharingIndicator();
        UpdateAudioBadge();
        UpdateVideoBadge();
        soundMeter = null;
        soundStats = null;
        clipFeedback = null;
        if (next is View.Options or View.Edges) Footer.Text = "Профиль · " + ProfileName;
        selectedSide = selectedDelay = null;
        Body.Children.Clear();
        Page.ScrollToTop();
        if (next == View.Connection) RenderConnection();
        if (next == View.Options) RenderOptions();
        if (next == View.Edges) RenderEdges();
        if (next == View.Clipboard) RenderClipboard();
        if (next == View.Sound) RenderAudio();
        if (next == View.Video) RenderVideo();
        if (next == View.Profiles) RenderProfiles();
        if (next == View.Help) RenderHelp();
    }

    private TextBlock Text(string text, string style = "Note") =>
        new() { Text = text, Style = (Style)FindResource(style) };
    private StackPanel Section(string title, string body)
    {
        var panel = new StackPanel();
        var heading = Text(title, "Title");
        heading.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(heading);
        var note = Text(body);
        note.Margin = new(0,8,0,0);
        panel.Children.Add(note);
        Body.Children.Add(new Border {Style = (Style)FindResource("Card"), Margin = new(0,0,0,15),
            Padding = new(23,20,23,21), Child = panel});
        return panel;
    }

    private static WrapPanel Row(Panel panel)
    {
        var row = new WrapPanel { Margin = new(0,13,0,-4) };
        panel.Children.Add(row);
        return row;
    }

    private Button AddButton(Panel panel, string label, Action callback, bool primary = false)
    {
        var button = new Button {Content = label, Margin = new(0,4,12,4), MinHeight = 42,
            Style = (Style)FindResource(primary ? "Primary" : typeof(Button))};
        button.Click += (_,_) => callback();
        panel.Children.Add(button);
        return button;
    }

    private void RenderOptions()
    {
        RenderShortcutFields();
        var mouse = Section("Скорость указателя", link?.SupportsV8 == false ?
            "Для синхронизации указателя обновите оба ПК до версии 0.1.2." :
            "При 100 % повторяем движение указателя первого ПК в пикселях. Системные настройки Windows сохраняются.");
        var pointerChoices = Row(mouse);
        foreach (bool sync in new[] { true, false })
            AddButton(pointerChoices, sync ? "Как на ПК A" : "Чувствительность ПК B",
                () => { matchPointer = sync; Switch(View.Options); SaveOptions(); }, sync == matchPointer)
                .IsEnabled = link?.SupportsV8 != false;
        var line = Row(mouse);
        var label = Text($"{speed:P0}", "Title");
        label.Width = 77;
        var slider = new Slider {Minimum=25, Maximum=200, Value=Math.Round(speed*100), Width=315, SmallChange=5, LargeChange=25,
            IsSnapToTickEnabled=true, TickFrequency=5, VerticalAlignment=VerticalAlignment.Center, Margin = new(0,0,20,0)};
        AutomationProperties.SetName(slider,"Скорость указателя в процентах");
        slider.ValueChanged += (_,_) => { speed = slider.Value/100; label.Text = $"{speed:P0}"; SaveOptions(); };
        line.Children.Add(label);
        line.Children.Add(slider);
        AddButton(line,"Сбросить", () => slider.Value = 100);
        Section("Остановка сеанса", "При потере фокуса окно управления закрывается. Если второй ПК перестаёт отвечать, соединение автоматически завершается.");
        RenderHandoffTrace();
        RenderTrayOptions();
    }

    private void RenderConnection()
    {
        if (link != null)
        {
            var box = Section(peerName + "   ·   " + protocol, link.Video.Busy ?
                $"Для возврата в режим KVM нажмите {Shortcut}. Для разрыва соединения нажмите «Отключить»." : controller ?
                "Этот компьютер управляет вторым ПК. Ввод передаётся только из активного окна управления." :
                $"Вы разрешили этому ПК управление. Для немедленного отключения нажмите {Shortcut} или кнопку ниже.");
            var buttons = Row(box);
            if (link.Video.Busy || DisplayPending) AddButton(buttons, "К трансляции", () => Switch(View.Video), true);
            else if (controller) AddButton(buttons, "Управлять ПК", () => _ = StartControl(), true);
            AddButton(buttons, "Буфер обмена", () => Switch(View.Clipboard));
            AddButton(buttons, "Звук", () => AudioClick(this, new()));
            AddButton(buttons, "Отключить", () => Cancel("Соединение закрыто."));
            return;
        }
        if (connecting != null)
        {
            if (code != null && approval != null)
            {
                var box = Section("Сверьте код на обоих экранах", controller ?
                    "Подтвердите, что вы подключаетесь к нужному компьютеру. Все пять групп должны совпадать." :
                    "После подтверждения второй компьютер сможет управлять вашей мышью и клавиатурой до отключения. Проверьте все пять групп.");
                box.Children.Add(Text("После подтверждения включится обмен новыми копиями из буфера согласно профилю. По умолчанию — в обе стороны."));
                var display = Text(code, "Heading");
                display.TextWrapping = TextWrapping.Wrap;
                display.Margin = new(0,22,0,8);
                display.Foreground = Paint.B("#F2C681");
                box.Children.Add(display);
                var buttons = Row(box);
                AddButton(buttons,"Коды совпадают", () =>
                {
                    approval?.TrySetResult(true);
                    code = null;
                    status = "Ожидаем подтверждения на втором ПК…";
                    Switch(View.Connection);
                }, true);
                AddButton(buttons,"Отклонить", () => approval?.TrySetResult(false));
            }
            else
            {
                var waiting = Section(status, controller || approval != null ? "Для завершения подключения нужны оба подтверждения." :
                    $"На управляющем ПК введите адрес {address}. Ожидание подключения длится две минуты.");
                var buttons = Row(waiting);
                if (!controller && approval == null) AddButton(buttons,"Скопировать IP", () => CopyIp(this, new()));
                AddButton(buttons,"Отменить", () => Cancel("Подключение отменено."));
            }
            return;
        }
        var connect = Section("Управлять вторым ПК", "Сначала включите приём на втором компьютере. Затем укажите его локальный IPv4-адрес.");
        var row = Row(connect);
        var field = new TextBox {Text = destination, Tag = "IP-адрес второго ПК", MaxLength = 15, Width = 229, Margin = new(0,0,12,0), ToolTip = "Например, 192.168.1.21"};
        AutomationProperties.SetName(field,"IP-адрес второго ПК");
        field.TextChanged += (_,_) => destination = field.Text;
        row.Children.Add(field);
        void Dial()
        {
            string value = field.Text.Trim();
            if (!IPAddress.TryParse(value, out var ip) || !Lan.Private(ip) || ip.ToString() != value || addresses.Contains(ip))
            {
                Footer.Text = "Введите IPv4-адрес другого ПК в локальной сети.";
                field.Focus();
                field.SelectAll();
                return;
            }
            _ = Connect(ip, true);
        }
        var reconnect = book.Last is { Controller: true } last && last.DeviceId == selectedId &&
            last.Address == destination;
        var dial = AddButton(row, reconnect ? "Подключиться снова" : "Подключиться", Dial, true);
        field.TextChanged += (_,_) => dial.Content = book.Last is { Controller: true } saved &&
            saved.DeviceId == selectedId && saved.Address == field.Text ? "Подключиться снова" : "Подключиться";
        field.KeyDown += (_,e) => { if (e.Key == Key.Enter) { e.Handled = true; Dial(); } };
        var client = Section("Принимать управление", addresses.Length == 0
            ? "Локальный IPv4-адрес не найден. Проверьте сеть Windows и нажмите «Обновить адреса»."
            : "Выберите адрес этого ПК и включите приём. Подключение потребует вашего подтверждения.");
        var second = Row(client);
        var addr = Text(address, "Title");
        addr.Width = 190;
        second.Children.Add(addr);
        var resume = book.Last is { Controller: false } listener && listener.DeviceId == selectedId && listener.Address == address;
        AddButton(second, resume ? "Возобновить приём" : "Принимать управление",
            () => _ = Connect(addresses[selectedIp], false), resume).IsEnabled = addresses.Length != 0;
        if (addresses.Length > 1) AddButton(second,"Другой IP", () => { selectedIp = (selectedIp + 1) % addresses.Length; Switch(View.Connection); });
        var refresh = Row(client);
        AddButton(refresh,"Обновить адреса", () =>
        {
            var previous = address;
            addresses = Lan.Addresses();
            int index = Array.FindIndex(addresses, ip => ip.ToString() == previous);
            selectedIp = index >= 0 ? index : Math.Max(0, book.Last?.InterfaceIndex(addresses) ?? -1);
            Switch(View.Connection);
        });
        if (addresses.Length != 0) AddButton(refresh,"Скопировать IP", () => CopyIp(this,new()));
        var info = Text("После отключения разрешение сбрасывается. Новое соединение потребует повторной сверки кода.");
        info.Margin = new(2,3,0,0);
        Body.Children.Add(info);
    }

    private async Task Connect(IPAddress ip, bool initiating)
    {
        if (connecting != null || link != null) return;
        controller = initiating;
        using var attempt = new CancellationTokenSource();
        connecting = attempt;
        var ct = attempt.Token;
        status = initiating ? "Подключение к " + ip + "…" : "Ожидание на " + ip;
        Switch(View.Connection);
        string result = "Соединение закрыто.";
        try
        {
            attempt.CancelAfter(TimeSpan.FromSeconds(initiating ? 12 : 120));
            using var socket = await Lan.Open(ip, initiating, ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(70));
            using var pair = await Task.Run(() => Pairing.Authenticate(socket, initiating, book.LocalId, async fingerprint =>
            {
                var decision = await Dispatcher.InvokeAsync(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    code = fingerprint;
                    approval = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    status = "Подтвердите подключение";
                    Switch(View.Connection);
                    if (!IsVisible) tray?.Notify("Запрос подключения. Откройте ULTAX KVM и сверьте код на обоих ПК.");
                    return approval.Task;
                });
                return await decision;
            }, ct), ct);
            using var stream = pair.Stream;
            ct.ThrowIfCancellationRequested();
            attempt.CancelAfter(Timeout.InfiniteTimeSpan);
            code = null;
            approval = null;
            status = "";
            peerName = pair.Name;
            protocol = stream.SslProtocol == SslProtocols.Tls13 ? "TLS 1.3" : "TLS 1.2";
            book.Confirm(pair.Device, peerName, (IPEndPoint)socket.Client.RemoteEndPoint!,
                (IPEndPoint)socket.Client.LocalEndPoint!, initiating);
            SelectProfile(pair.Device);
            if (!Persist()) status = "Профиль действует только до выхода.";
            using var session = new Link(initiating, new DesktopInput(), NativeClip.GetClipboardSequenceNumber,
                pair.SupportsEdgeMap, pair.SupportsPairs, pair.SupportsV8) { Trace = handoffs };
            link = session;
            ConnectSound(session, pair, ((IPEndPoint)socket.Client.LocalEndPoint!).Address,
                ((IPEndPoint)socket.Client.RemoteEndPoint!).Address);
            ConnectVideo(session, pair, ((IPEndPoint)socket.Client.LocalEndPoint!).Address,
                ((IPEndPoint)socket.Client.RemoteEndPoint!).Address);
            ConnectClipboard(session);
            ConnectEdges(session);
            session.Changed += on => Dispatcher.InvokeAsync(() =>
            {
                if (link != session || session.Active != on) return;
                if (!initiating) parkedCursor.OnGrantChanged(session, on);
                Title = on ? "ULTAX KVM  ·  " + (initiating ? "Управление " : "Ввод от ") + peerName : "ULTAX KVM";
                RefreshEdgeTimer();
                if (initiating && on && (starting || control != null)) return;
                if (current is View.Home or View.Connection or View.Edges) Switch(current);
                else Footer.Text = on ? (initiating ? "Ввод на " : "Ввод от ") + peerName : "Ввод на этом ПК";
            });
            Switch(initiating ? View.Home : View.Connection);
            RefreshKey();
            await Task.Run(() => session.Run(stream, ct));
        }
        catch (Exception e)
        {
            result = e switch
            {
                PairingRejected => "Соединение отклонено.",
                OperationCanceledException or TimeoutException => "Время ожидания истекло. Проверьте соединение.",
                SocketException se when se.SocketErrorCode == SocketError.AddressAlreadyInUse => "Порт уже занят. Закройте второй экземпляр.",
                SocketException => "Нет подключения. Проверьте IP-адрес и приём на втором ПК.",
                AuthenticationException or System.Security.Cryptography.CryptographicException => "Не удалось установить защищённое соединение.",
                InvalidDataException => "Несовместимая версия протокола.",
                IOException or ObjectDisposedException => "Соединение прервано. Ввод на этом ПК.",
                _ => "Сеанс остановлен. " + e.GetType().Name
            };
        }
        finally
        {
            if (connecting == attempt) Cancel(result);
        }
    }

    private void Cancel(string result)
    {
        parkedCursor.Clear();
        var old = connecting;
        connecting = null;
        var session = link;
        link = null;
        ClearVideo();
        ClearAudio();
        StopSharing();
        RefreshEdgeTimer();
        approval?.TrySetCanceled();
        approval = null;
        code = null;
        old?.Cancel();
        session?.Dispose();
        control?.Close();
        Title = "ULTAX KVM";
        status = result;
        if (!exiting)
        {
            RefreshKey();
            Switch(current);
        }
    }

    private async Task StartControl(Crossing? passage = null, int existingGrant = 0)
    {
        var session = link;
        if (starting || session is not { Controller: true } || session.Video.Busy || control != null ||
            sendingDrag != null || receivingDrag != 0) return;
        if (DisplayPending)
        {
            Switch(View.Video);
            return;
        }
        starting = true;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        handoffs.Record(HandoffStep.Start, session, existingGrant, passage?.Side ?? Edge.Off);
        try
        {
            CloseMonitorLabels();
            if (passage != null && !DesktopEdge.Free) return;
            for (int i = 0; i < 30 && DesktopInput.ModifiersHeld(); ++i) await Task.Delay(40);
            if (link != session || session.Video.Busy || DisplayPending) return;
            if (DesktopInput.ModifiersHeld()) { Footer.Text = "Отпустите клавиши и повторите переключение."; return; }
            var state = session.Edges;
            var track = passage is Crossing path ? state.Routes.At(path.Side) : null;
            var monitors = DesktopEdge.CurrentLayout(edgeMap.Screens)
                ? edgeMap.Screens.ToArray() : DesktopEdge.Inventory();
            if (passage != null && session.MappedEdges &&
                (track == null || !session.Edges.Ready || !track.Matches(monitors)))
            {
                ReloadEdgeMap();
                RefreshEdgeTimer();
                Footer.Text = "Переход недоступен. Проверьте схему в разделе «Экраны».";
                return;
            }
            if (existingGrant == 0)
            {
                // Do not create a transparent foreground window while the peer
                // is still deciding. All input stays local until the grant.
                var foreground = DesktopInput.GetForegroundWindow();
                existingGrant = await session.RequestControl(passage, started);
                if (link != session || session.IsClosed) return;
                if (existingGrant == 0)
                {
                    Footer.Text = "Переход отклонён. Проверьте экраны и отпустите клавиши на втором ПК.";
                    return;
                }
                if (session.Current.Id != existingGrant || session.Video.Busy || DisplayPending ||
                    foreground != DesktopInput.GetForegroundWindow() ||
                    (passage != null ? !DesktopEdge.Free : DesktopInput.ModifiersHeld())) return;
                if (passage is Crossing crossing)
                {
                    var point = DesktopEdge.Read(track);
                    if (!point.Valid || point.Distance(crossing.Side) >= (track?.Depth ?? 1)) return;
                }
            }
            var capture = new ControlWindow(session, peerName, speed, passage, monitors,
                passage != null ? track?.Monitor : null, matchPointer, bindings.Return, existingGrant) { Started = started };
            control = capture;
            RefreshEdgeTimer();
            capture.Closed += (_,_) =>
            {
                control = null;
                if (link != session) return;
                Footer.Text = "Ввод на этом ПК";
                RefreshEdgeTimer();
                if (capture.LayoutDenied)
                    Footer.Text = "Не удалось открыть управление на всех экранах. Проверьте расположение мониторов.";
                else if (capture.FocusDenied)
                {
                    Footer.Text = $"Windows не передала фокус. Нажмите {Shortcut}.";
                }
                else if (capture.PointerUnavailable)
                    Footer.Text = "Windows ограничила движение указателя. Управление возвращено на этот ПК.";
                else if (capture.PlacementDenied)
                    Footer.Text = "Ввод на этом ПК. Windows не переместила курсор на выбранный монитор.";
            };
            capture.Show();
            if (capture.IsVisible) capture.Activate();
        }
        finally
        {
            starting = false;
            if (existingGrant != 0 && control == null && session.Current.Id == existingGrant)
                session.Return();
        }
    }

    internal void PreviewPage(int page)
    {
        if (page >= 31)
        {
            PreviewEdgeMap(page);
        }
        else if (page >= 18)
        {
            PreviewVideo(page);
        }
        else if (page >= 14)
        {
            PreviewSound(page);
        }
        else if (page == 4)
        {
            code = "50C4  B750  7F86  A532  9A2C";
            approval = new(TaskCreationOptions.RunContinuationsAsynchronously);
            connecting = new();
            Switch(View.Connection);
        }
        else if (page == 11 || page == 12 || page == 13)
        {
            var device = Guid.NewGuid();
            book.Remember(device, "LAPTOP-B", "192.168.1.21");
            book.Devices[device] = book.Devices[device] with { Label = "Рабочий ноутбук", Options = new(Side: Edge.Right) };
            book.Remember(Guid.NewGuid(), "STUDIO-PC", "192.168.1.28");
            SelectProfile(device);
            if (page != 12)
            {
                link = new Link(true, new DesktopInput());
                controller = true;
                peerName = "LAPTOP-B";
                protocol = "TLS 1.3";
                link.SetAccess(Share.Both);
                link.Receive(new(Op.ClipMode, 1, (int)Share.Both));
                clipNote = "Текст доставлен.";
            }
            Switch(page == 11 ? View.Clipboard : page == 12 ? View.Profiles : View.Home);
        }
        else if (page == 5 || page >= 7)
        {
            edge = page switch { 7 => Edge.Top, 8 => Edge.Bottom, 9 => Edge.Left, _ => Edge.Right };
            controller = page != 10;
            link = new Link(controller, new DesktopInput());
            peerName = "LAPTOP-B";
            protocol = "TLS 1.3";
            Switch(View.Home);
        }
        else if (page == 6)
        {
            edge = Edge.Right;
            edgeMap = new([new(1, 1920, 1080, 1, "DISPLAY1", "", "a")], "");
            Switch(View.Edges);
        }
        else Switch((View)page);
    }

    private void RenderHelp()
    {
        Section("1. Подготовьте второй ПК", "Запустите ULTAX KVM на обоих ПК в одной локальной сети. На втором ПК откройте «Подключение». Выберите «Принимать управление».");
        Section("2. Подключитесь с этого ПК", "Введите IP-адрес второго ПК. Сверьте все пять групп кода на двух экранах. Подтвердите совпадение на обоих ПК.");
        Section("3. Передайте ввод", $"Нажмите «Управлять ПК» или {Shortcut}. Для возврата нажмите {ReturnLabel}. Изображение остаётся на каждом ПК.");
        Section("4. Включите переход через край", $"Откройте «Экраны» на обоих ПК. На каждом ПК с несколькими мониторами выберите один. На ПК A задайте сторону ПК B. Задержите курсор на зелёном участке края. Для возврата используйте встречный край или {ReturnLabel}.");
        Section("5. Настройте общий буфер", "На обоих ПК откройте «Буфер обмена». Обмен включён по умолчанию. Скопируйте текст, изображение или файлы. Дождитесь доставки и нажмите Ctrl + V.");
        Section("6. Объедините звук", "Откройте «Звук» на обоих ПК. На ПК с наушниками выберите их и нажмите «Слушать второй ПК». На другом ПК выберите выход приложения и нажмите «Передавать звук». Для звука нужен TCP-порт 24831.");
        Section("7. Покажите экран", $"Откройте «Трансляция» на обоих ПК. На ПК A выберите источник и нажмите «Начать показ». На ПК B выберите «В окне» или «На весь экран». Для возврата к KVM нажмите {Shortcut}. Для видео нужен TCP-порт 24832.");
        Section("8. Переключайте режимы", $"На ПК A назначьте источник для {ModeShortcut}. Нажмите сочетание и отпустите все клавиши. Подтвердите показ на ПК B. Повторное нажатие на ПК A завершит показ. При отключении ПК назначение сбрасывается.");
        Section("Если соединения нет", $"Проверьте выбранный адрес и доступность TCP-порта {Lan.Port} в частной сети. Проверьте разрешение приложения в брандмауэре Windows. Для новой попытки запустите приём заново.");
    }
}
