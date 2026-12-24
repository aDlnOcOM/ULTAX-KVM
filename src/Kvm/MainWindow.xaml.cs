using System.IO;
using System.Net;
using System.Net.NetworkInformation;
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
    private IPEndPoint? controlEndpoint, localEndpoint;
    private int CurrentPort => controlEndpoint?.Port ?? Selected?.Plan.Primary ?? Lan.Port;
    private string LocalAddress => localEndpoint?.Address.ToString() ?? address;
    private string LocalTarget => $"{LocalAddress}:{CurrentPort}";
    private string peerName = "", protocol = "", status = "";
    private string? code;
    private TaskCompletionSource<bool>? approval;
    private PairTrust? pendingTrust;
    private bool WaitingInBackground => pendingTrust?.RequireKnown == true && link == null;
    private CancellationTokenSource? connecting;
    private bool controller;
    private Link? link;
    private ControlWindow? control;
    private nint hwnd;
    private bool exiting, starting;
    private readonly bool previewOnly;
    private readonly Hotkeys hotkeys;
    private double speed = 1;
    private static readonly string SettingsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ULTAXKVM", "settings.txt");
    private readonly DispatcherTimer check = new() { Interval = TimeSpan.FromMilliseconds(350) };

    public MainWindow() : this(false) { }
    internal MainWindow(bool preview)
    {
        previewOnly = preview;
        hotkeys = preview ? new((_,_,_) => true, _ => { }) :
            new((id, mask, vk) => DesktopInput.RegisterHotKey(hwnd, id, mask, vk),
            id => DesktopInput.UnregisterHotKey(hwnd, id));
        InitializeComponent();
        var assembly = typeof(MainWindow).Assembly;
        var version = Attribute.GetCustomAttribute(assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute))
            as System.Reflection.AssemblyInformationalVersionAttribute;
        BuildLabel.Text = "v" + (version?.InformationalVersion.Split('+')[0] ?? assembly.GetName().Version!.ToString(3));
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
        if (preview) Switch(View.Home);
        else OpenProfilePicker();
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
        StateChanged += (_,_) => RecordWindowState();
        IsVisibleChanged += (_,_) => RecordWindowState();
        check.Tick += (_,_) =>
        {
            RefreshTray();
            RenderActivePorts();
            UpdateFileStatus();
            if (link != null && DesktopInput.UltaxDesktopReady() == 0) Cancel("Рабочий стол недоступен. Подключитесь заново.");
            // Missing or delayed WM_CLIPBOARDUPDATE while minimized must not
            // lose a copy. Only inspect the sequence number until it changes.
            if (watching != null) LocalCopy(false);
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
            if (fileWorker is { IsCompleted: false } worker)
            {
                try { worker.Wait(TimeSpan.FromSeconds(3)); }
                catch (AggregateException) { }
            }
            hotkeys.Clear();
        };
    }

    private void SessionChanged(object sender, SessionSwitchEventArgs e) =>
        Dispatcher.InvokeAsync(() => Cancel("Сеанс Windows изменился."));
    private void DisplayChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(() =>
    {
        if (exiting) return;
        parkedCursor.Clear();
        if (link is { } connected)
            handoffs.Record(HandoffStep.InventoryChanged, connected, connected.Current.Id, Edge.Off);
        if (link?.SupportsMappedReturn != true && (link?.Current.Route != null || control != null))
            Cancel("Конфигурация экрана изменилась. Подключитесь заново.");
        else
        {
            if (control != null)
            {
                link?.Return();
                control.Close();
            }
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
            if (link?.VideoBlocksInput == true) StopVideo();
            else if (DisplayBlocksInput) StopTransition();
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
        try { Clipboard.SetText(controlEndpoint?.ToString() ?? LocalTarget); Footer.Text = "Адрес и порт скопированы."; }
        catch (COMException) { Footer.Text = "Буфер обмена занят."; }
    }

    private async void ActionClick(object sender, RoutedEventArgs e)
    {
        if (link?.VideoBlocksInput == true || DisplayBlocksInput) Switch(View.Video);
        else if (link is { Controller: true }) await StartControl();
        else Switch(View.Connection);
    }

    private void Switch(View next)
    {
        stopRecorder?.Invoke();
        if (next != View.Options) shortcutDraft = null;
        bool preserveScroll = next == current && next is View.Options or View.Clipboard or View.Sound or View.Video;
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
        bool exclusive = link?.VideoBlocksInput == true;
        ActionText.Text = exclusive || DisplayBlocksInput ? "К трансляции" : connected ? (controller ? "Управлять ПК" : "Открыть сеанс") :
            connecting != null ? "К подключению" : "Подключить ПК";
        ActionGlyph.Data = Geometry.Parse(connected || connecting != null ? "M2,8 H14 M9,3 L14,8 9,13" : "M8,2 V14 M2,8 H14");
        AutomationProperties.SetName(Action, ActionText.Text);
        AutomationProperties.SetName(OtherMonitor, ActionText.Text);
        Ip.Text = LocalAddress;
        Port.Text = CurrentPort.ToString();
        ShortcutText.Text = Shortcut;
        bool receiving = connected && !controller;
        UpdateDiagram(receiving);
        ShortcutAction.Text = exclusive ? "Остановить показ" : CheckingLayout ? "К проверке" :
            DisplayBlocksInput ? "Отменить переход" :
            receiving ? "Отключить ПК" : "Переключить ПК";
        ReturnKey.Text = quickSource != null ? ModeShortcut : presenting && receiving ? "F11" : receiving ? "Alt + F4" : ReturnLabel;
        ReturnAction.Text = quickSource != null ? (CheckingLayout ? "К проверке" : presenting ? "Остановить показ" :
            DisplayPending ? "Отменить переход" : "Начать показ") :
            presenting && receiving ? "Полный экран в просмотре" :
            receiving ? "Скрыть в трей" : "Вернуть управление";
        RightMonitor.Number = connected ? 2 : 0;
        RightMonitor.InvalidateVisual();
        Wire.Linked = connected;
        Wire.InvalidateVisual();
        ModeText.Text = CheckingLayout ? (checking == null ? "Проверьте экраны" : "Проверка экранов") :
            presenting && active ? "Управление и показ" :
            presenting ? (videoReady ? "Трансляция экрана" : "Подготовка показа") :
            DisplayBlocksInput ? "Подготовка экрана" :
            connected ? (active ? "Удалённое управление" : "Соединение активно") :
            connecting != null ? "Подключение" : "Локальный режим";
        var alias = Selected?.Label;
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
        updateVideoFormat = null;
        metricLabels = [];
        clipFeedback = null;
        fileStatus = null;
        portInfo = null;
        if (next is View.Options or View.Edges) Footer.Text = "Профиль · " + ProfileName;
        selectedSide = selectedDelay = null;
        Body.Children.Clear();
        if (!preserveScroll) Page.ScrollToTop();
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
        if (link == null && savedDesk == null) RenderShortcutFields();
        RenderSensitivity();
        if (link != null || savedDesk != null) RenderShortcutFields();
        Section("Остановка сеанса", "При потере фокуса окно управления закрывается. Если второй ПК перестаёт отвечать, соединение автоматически завершается.");
        RenderHandoffTrace();
        RenderTrayOptions();
    }

    private void RenderConnection()
    {
        if (link != null)
        {
            var box = Section(peerName + "   ·   " + protocol, link.VideoBlocksInput ?
                $"Для возврата в режим KVM нажмите {Shortcut}. Для разрыва соединения нажмите «Отключить»." : controller ?
                "Этот компьютер управляет вторым ПК. Ввод передаётся только из активного окна управления." :
                $"Вы разрешили этому ПК управление. Для немедленного отключения нажмите {Shortcut} или кнопку ниже.");
            if (controlEndpoint != null)
            {
                box.Children.Add(Text($"Профиль {ProfileName}    ·    Этот ПК {LocalAddress}    ·    Управление {controlEndpoint}"));
                portInfo = Text("");
                box.Children.Add(portInfo);
                RenderActivePorts();
                if (controller && Selected is { } saved &&
                    (controlEndpoint.Port != saved.Plan.Primary || controlEndpoint.Port != saved.LastPort))
                {
                    var activeLink = link;
                    AddButton(Row(box), $"Сохранить порт {controlEndpoint.Port} в профиле", () => SaveConnectedPort(activeLink));
                }
            }
            var buttons = Row(box);
            if (controller && link.SupportsDesk && !link.SupportsMappedReturn)
                box.Children.Add(Text("Чтобы возвращать мышь через край после ручного входа, обновите оба ПК до 0.1.4."));
            bool inputAvailable = !link.VideoBlocksInput && !DisplayBlocksInput;
            if (controller && inputAvailable) AddButton(buttons, "Управлять ПК", () => _ = StartControl(), true);
            if (link.Video.Busy || DisplayPending) AddButton(buttons, "К трансляции", () => Switch(View.Video), !inputAvailable);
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
                if (pendingTrust is { } trust) RenderTrustChoice(box, trust);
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
                var waiting = Section(status, WaitingInBackground ?
                    "Ожидание одного доверенного ПК. При смене сети приём остановится. Для остановки нажмите «Отменить»." :
                    controller || approval != null ? "Для завершения подключения нужны оба подтверждения." :
                    $"На управляющем ПК введите адрес {LocalTarget}. Ожидание подключения длится две минуты.");
                var buttons = Row(waiting);
                if (!controller && approval == null) AddButton(buttons,"Скопировать адрес", () => CopyIp(this, new()));
                AddButton(buttons,"Отменить", () => Cancel("Подключение отменено."));
            }
            return;
        }
        var connect = Section("Управлять вторым ПК", $"Профиль «{ProfileName}». Основной порт {CurrentPort}. Введите IPv4 второго ПК. Порт после адреса действует один раз. Его можно сохранить после подключения.");
        if (Selected != null)
        {
            var selection = Row(connect);
            AddButton(selection, "Другой профиль", () => Switch(View.Profiles));
            AddButton(selection, "Новый ПК", () => { SelectProfile(Guid.Empty); status = ""; Switch(View.Connection); });
        }
        var row = Row(connect);
        var field = new TextBox {Text = destination, Tag = "IP-адрес второго ПК", MaxLength = 21, Width = 229, Margin = new(0,0,12,0), ToolTip = "Например, 192.168.1.21:24830"};
        AutomationProperties.SetName(field,"IP-адрес второго ПК");
        field.TextChanged += (_,_) => destination = field.Text;
        row.Children.Add(field);
        void Dial()
        {
            string value = field.Text.Trim();
            var target = PortPlan.ParseDestination(value, CurrentPort);
            if (target == null || addresses.Contains(target.Address))
            {
                Footer.Text = "Проверьте локальный IPv4 второго ПК и порт от 1024 до 65535.";
                field.Focus();
                field.SelectAll();
                return;
            }
            _ = Connect(target.Address, true, value.Contains(':') ? target.Port : 0);
        }
        bool Reconnect() => selectedId != Guid.Empty && book.LastId == selectedId &&
            Selected is { Controller: true } saved && saved.Address == field.Text;
        var dial = AddButton(row, Reconnect() ? "Подключиться снова" : "Подключиться", Dial, true);
        field.TextChanged += (_,_) => dial.Content = Reconnect() ? "Подключиться снова" : "Подключиться";
        field.KeyDown += (_,e) => { if (e.Key == Key.Enter) { e.Handled = true; Dial(); } };
        var client = Section("Принимать управление", addresses.Length == 0
            ? "Локальный IPv4-адрес не найден. Проверьте сеть Windows и нажмите «Обновить адреса»."
            : "Выберите адрес этого ПК и включите приём. Подключение потребует вашего подтверждения.");
        var second = Row(client);
        bool pinned = Selected is { LocalAddress.Length: > 0 };
        bool unavailable = pinned && Selected!.InterfaceIndex(addresses) < 0;
        var addr = Text(unavailable ? "Адрес недоступен" : address, "Title");
        addr.Width = 190;
        second.Children.Add(addr);
        var resume = Selected is { Controller: false } listener && book.LastId == selectedId && listener.InterfaceIndex(addresses) == selectedIp;
        AddButton(second, resume ? "Возобновить приём" : "Принимать управление",
            () => _ = Connect(addresses[selectedIp], false), resume).IsEnabled = addresses.Length != 0 && !unavailable;
        if (pinned) AddButton(second, "Изменить сеть", () => { Switch(View.Profiles); EditLocation(selectedId, Selected!); });
        else if (addresses.Length > 1) AddButton(second,"Другой IP", () => { selectedIp = (selectedIp + 1) % addresses.Length; Switch(View.Connection); });
        var refresh = Row(client);
        AddButton(refresh,"Обновить адреса", () =>
        {
            var previous = address;
            addresses = Lan.Addresses();
            int index = Array.FindIndex(addresses, ip => ip.ToString() == previous);
            selectedIp = index >= 0 && !pinned ? index : Math.Max(0, Selected?.InterfaceIndex(addresses) ?? -1);
            Switch(View.Connection);
        });
        if (addresses.Length != 0 && !unavailable) AddButton(refresh,"Скопировать адрес", () => CopyIp(this,new()));
        var info = Text(Selected?.ProtectedPair != null ?
            "В профиле сохранено доверие. Если оба ПК подтвердят друг друга, новая сверка кода не потребуется." :
            "Сверьте код при подключении. Для повторного входа без кода включите доверие на обоих ПК.");
        info.Margin = new(2,3,0,0);
        Body.Children.Add(info);
    }

    private async Task Connect(IPAddress ip, bool initiating, int explicitPort = 0, bool background = false,
        bool fromProfile = false)
    {
        if (connecting != null || link != null) return;
        var profile = Selected;
        var plan = profile?.Plan ?? new PortPlan();
        int preferred = explicitPort != 0 ? explicitPort : profile?.LastPort ?? 0;
        // An explicit destination is exact. Keep the profile's media reserves separate.
        var dialPlan = explicitPort == 0 ? plan : new PortPlan(explicitPort, "");
        IPAddress? local = null;
        if (initiating && profile is { LocalAddress.Length: > 0 })
        {
            local = IPAddress.Parse(profile.LocalAddress);
            if (!addresses.Contains(local))
            {
                Footer.Text = "Адрес этого ПК недоступен. Измените сетевой интерфейс в профиле.";
                return;
            }
        }
        controller = initiating;
        using var attempt = new CancellationTokenSource();
        connecting = attempt;
        var ct = attempt.Token;
        var selection = selectedId;
        var trust = new PairTrust(selection == Guid.Empty ? Guid.NewGuid() : selection, profile?.ProtectedPair, background);
        pendingTrust = trust;
        void NetworkChanged(object? sender, EventArgs args) => Dispatcher.InvokeAsync(() =>
        {
            if (connecting != attempt || !WaitingInBackground) return;
            const string notice = "Сеть изменилась. Фоновый приём остановлен. Выберите профиль заново.";
            Cancel(notice);
            tray?.Notify(notice);
        });
        status = initiating ? "Подключение к " + ip + "…" : "Ожидание на " + ip;
        Switch(View.Connection);
        string result = "Соединение закрыто.";
        try
        {
            if (background) NetworkChange.NetworkAddressChanged += NetworkChanged;
            void Progress(IPEndPoint endpoint) => Dispatcher.InvokeAsync(() =>
            {
                if (attempt != connecting || approval != null || link != null) return;
                controlEndpoint = endpoint;
                status = initiating ? $"Подключение к {endpoint}…" : $"Ожидание на {endpoint}";
                Switch(View.Connection);
                if (background && IsVisible) HideInTray();
            });
            async Task<bool> Confirm(string fingerprint)
            {
                var decision = await Dispatcher.InvokeAsync(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    code = fingerprint;
                    pendingTrust = trust;
                    approval = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    status = "Подтвердите подключение";
                    Switch(View.Connection);
                    if (!IsVisible) tray?.Notify("Запрос подключения. Откройте ULTAX KVM и сверьте код на обоих ПК.");
                    return approval.Task;
                });
                return await decision;
            }
            using var connected = await Task.Run(() => Lan.Establish(ip, initiating, local, dialPlan, preferred,
                book.LocalId, profile?.DeviceId ?? Guid.Empty, Confirm, Progress, ct, trust), ct);
            var pair = connected.Pair;
            var stream = pair.Stream;
            ct.ThrowIfCancellationRequested();
            code = null;
            approval = null;
            pendingTrust = null;
            status = trust.Automatic ? "Доверенный ПК. Подключение подтверждено на обоих устройствах." :
                trust.FailedToSave ? "Windows не сохранила доверие. При следующем подключении сверьте код." :
                trust.Result != null ? "ПК добавлен в доверенные для этого профиля." :
                trust.Requested ? "Второй ПК не включил доверие. При следующем подключении сверьте код." : "";
            peerName = pair.Name;
            protocol = stream.SslProtocol == SslProtocols.Tls13 ? "TLS 1.3" : "TLS 1.2";
            localEndpoint = connected.Local;
            controlEndpoint = initiating ? connected.Remote : connected.Local;
            var key = book.Confirm(selection, pair.Device, peerName, connected.Remote, connected.Local, initiating, plan, trust, explicitPort);
            SelectProfile(key);
            if (!Persist())
            {
                book.Items[key] = book.Items[key] with { ProtectedPair = null };
                status = "Не удалось обновить настройки на диске. Проверьте доверие после перезапуска.";
            }
            using var session = new Link(initiating, new DesktopInput(), NativeClip.GetClipboardSequenceNumber,
                pair.SupportsEdgeMap, pair.SupportsPairs, pair.SupportsV8)
                { SupportsDesk = pair.SupportsDesk, SupportsFiles = pair.SupportsFiles,
                    SupportsAdaptive = pair.SupportsAdaptive, SupportsMappedReturn = pair.SupportsMappedReturn, Trace = handoffs,
                    SessionId = pair.SessionId, SupportsMediaRetry = pair.SupportsMediaRetry,
                    SupportsParallelMedia = pair.SupportsParallelMedia,
                    ControlPort = controlEndpoint.Port, MediaPorts = pair.SupportsPorts ? plan : null };
            link = session;
            RecordWindowState();
            if (background) tray?.Notify("Доверенный ПК подключён · " + ProfileName);
            ConnectSound(session, pair, connected.Local.Address, connected.Remote.Address);
            ConnectVideo(session, pair, connected.Local.Address, connected.Remote.Address);
            ConnectClipboard(session);
            ConnectFiles(session, pair, connected.Local.Address, connected.Remote.Address);
            ConnectEdges(session);
            session.InputOverloaded += () => Dispatcher.InvokeAsync(() =>
            {
                if (link != session || session.Active) return;
                const string message = "Сеть не успела передать ввод. Управление вернулось на этот ПК. Повторите переход.";
                Footer.Text = message;
                if (!IsVisible) tray?.Notify(message);
            });
            session.Changed += on => Dispatcher.InvokeAsync(() =>
            {
                if (link != session || session.Active != on) return;
                if (initiating && !on) control?.Close();
                if (!initiating) parkedCursor.OnGrantChanged(session, on);
                if (!on && watching != null) LocalCopy(false);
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
                TimeoutException when link != null => "Второй ПК перестал отвечать. Ввод на этом ПК. Проверьте сеть и повторите подключение.",
                UnexpectedDevice when background => "Доверие не подтверждено. Фоновый приём остановлен. Активируйте профиль и сверьте код.",
                UnexpectedDevice => "По этому адресу ответил другой ПК. Проверьте профиль или выберите «Новый ПК».",
                PairingRejected => "Соединение отклонено.",
                TimeoutException when initiating => $"ПК {ip} не ответил. Запустите приём на втором ПК и проверьте порты профиля.",
                SocketException { SocketErrorCode: SocketError.ConnectionRefused } when initiating =>
                    $"ПК {ip} отклонил подключение. Откройте профиль приёма на втором ПК и проверьте порты.",
                OperationCanceledException or TimeoutException => "Время ожидания истекло. Проверьте соединение.",
                SocketException se => PortFailure(se, "управление"),
                AuthenticationException or System.Security.Cryptography.CryptographicException => "Не удалось установить защищённое соединение.",
                InvalidDataException => "Несовместимая версия протокола.",
                IOException or ObjectDisposedException => "Соединение прервано. Ввод на этом ПК.",
                _ => "Сеанс остановлен. " + e.GetType().Name
            };
        }
        finally
        {
            if (background) NetworkChange.NetworkAddressChanged -= NetworkChanged;
            if (connecting == attempt)
            {
                if (link?.ControlOverflow == true)
                    result = "Очередь связи переполнена. Ввод на этом ПК. Подключитесь заново.";
                if (background && !IsVisible) tray?.Notify(result);
                var retry = link != null && explicitPort == 0 ? selectedId : fromProfile ? selection : Guid.Empty;
                Cancel(result);
                if (!background && retry != Guid.Empty && !exiting) ProfileIssue(retry, result);
            }
        }
    }

    private void Cancel(string result)
    {
        parkedCursor.Clear();
        var old = connecting;
        connecting = null;
        controlEndpoint = localEndpoint = null;
        var session = link;
        link = null;
        deskDraft = null;
        pendingDesk = null;
        legacyEditor = false;
        ClearVideo();
        ClearAudio();
        DisconnectFiles();
        StopSharing();
        RefreshEdgeTimer();
        approval?.TrySetCanceled();
        approval = null;
        pendingTrust = null;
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
        if (starting || session is not { Controller: true } || session.VideoBlocksInput || control != null ||
            sendingDrag != null || receivingDrag != 0) return;
        if (DisplayBlocksInput)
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
            if (passage is { } origin && !DesktopEdge.Free)
            {
                handoffs.Record(HandoffStep.InputBusy, session, existingGrant, origin.Side);
                return;
            }
            for (int i = 0; i < 30 && DesktopInput.ModifiersHeld(); ++i) await Task.Delay(40);
            if (link != session || session.VideoBlocksInput || DisplayBlocksInput) return;
            if (DesktopInput.ModifiersHeld())
            {
                handoffs.Record(HandoffStep.InputBusy, session, existingGrant, passage?.Side ?? Edge.Off);
                Footer.Text = "Отпустите клавиши и повторите переключение.";
                return;
            }
            var state = session.Edges;
            var track = passage is Crossing path ? state.Routes.At(path.Side, path.RouteId) : null;
            var monitors = DesktopEdge.CurrentLayout(edgeMap.Screens)
                ? edgeMap.Screens.ToArray() : DesktopEdge.Inventory();
            if (passage != null && session.MappedEdges &&
                (track == null || !session.Edges.Ready || !track.Matches(monitors)))
            {
                handoffs.Record(HandoffStep.StaleMap, session, existingGrant, passage.Value.Side);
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
                if (session.Current.Id != existingGrant || session.VideoBlocksInput || DisplayBlocksInput) return;
                bool lostFocus = foreground != DesktopInput.GetForegroundWindow();
                if (lostFocus || (passage != null ? !DesktopEdge.Free : DesktopInput.ModifiersHeld()))
                {
                    handoffs.Record(lostFocus ? HandoffStep.FocusChanged : HandoffStep.InputBusy,
                        session, existingGrant, passage?.Side ?? Edge.Off, started);
                    return;
                }
                if (passage is Crossing crossing)
                {
                    var point = DesktopEdge.Read(track);
                    if (!point.Valid || point.Distance(crossing.Side) >= (track?.Depth ?? 1) ||
                        track?.Segment(point.Along(crossing.Side)) < 0)
                    {
                        handoffs.Record(HandoffStep.LeftEdge, session, existingGrant, crossing.Side, started);
                        return;
                    }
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
        if (page == 60) { PreviewPage(12); OpenProfilePicker(); }
        else if (page == 61) OpenProfilePicker();
        else if (page == 62) { PreviewPage(12); ProfileIssue(selectedId, "Второй ПК не отвечает. Проверьте адрес и порт управления."); }
        else if (page == 63)
        {
            PreviewDesk(47);
            monitorNames[1] = new string('Ш', Settings.MaxMonitorName);
            Switch(View.Edges);
        }
        else if (page is 58 or 59) PreviewSound(page);
        else if (page is 56 or 57)
        {
            PreviewPage(12);
            var saved = Selected! with { LastPort = 24835 };
            book.Items[selectedId] = saved;
            controller = true;
            controlEndpoint = new(IPAddress.Parse(saved.Address), 25991);
            peerName = "LAPTOP-B";
            protocol = "TLS 1.3";
            link = new Link(true, new DesktopInput())
                { ControlPort = controlEndpoint.Port, MediaPorts = saved.Plan, SupportsMediaRetry = page == 57,
                    SupportsParallelMedia = page == 57 };
            if (page == 57)
            {
                link.EnableVideo(true);
                link.OfferVideo(1280, 720);
                link.Receive(link.Video.Hello);
            }
            Switch(View.Connection);
        }
        else if (page == 54) PreviewVideo(page);
        else if (page == 55) { PreviewDesk(page); Switch(View.Options); }
        else if (page == 53) { PreviewPage(12); Switch(View.Clipboard); }
        else if (page >= 47) PreviewDesk(page);
        else if (page is 45 or 46)
        {
            PreviewPage(12);
            book.Items[selectedId] = Selected! with { Controller = false, LocalAddress = address, ProtectedPair = "preview" };
            if (page == 45) Switch(View.Profiles);
            else
            {
                pendingTrust = new PairTrust(selectedId, "preview", true);
                connecting = new();
                status = $"Ожидание на {LocalTarget}";
                Switch(View.Connection);
            }
        }
        else if (page is 43 or 44)
        {
            PreviewPage(12);
            var profile = Selected!;
            EditLocation(selectedId, profile with { Controller = page == 43, LocalAddress = address });
        }
        else if (page >= 31)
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
            pendingTrust = new PairTrust(Guid.NewGuid()) { CanOffer = true };
            approval = new(TaskCreationOptions.RunContinuationsAsynchronously);
            connecting = new();
            Switch(View.Connection);
        }
        else if (page == 11 || page == 12 || page == 13)
        {
            var device = Guid.NewGuid();
            book.Hosts[device] = "LAPTOP-B";
            var key = book.Add(new("Дом", new(Side: Edge.Right), "192.168.1.21", DeviceId: device));
            book.Add(new("Работа", new(Side: Edge.Left), "192.168.1.28", DeviceId: device));
            SelectProfile(key);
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
        Section("1. Подготовьте второй ПК", "Запустите ULTAX KVM на обоих ПК в одной локальной сети. На ПК B откройте профиль приёма. При первом запуске задайте имя профиля, выберите «Принимать управление» и нажмите «Сохранить и открыть».");
        Section("2. Подключитесь с этого ПК", "На ПК A откройте профиль управления или создайте его с IP-адресом ПК B. Сверьте все пять групп кода на двух экранах. Для входа без кода в будущем включите «Доверять этому ПК» на обеих сторонах. Подтвердите совпадение кода.");
        Section("3. Передайте ввод", $"Нажмите «Управлять ПК» или {Shortcut}. Для возврата нажмите {ReturnLabel}. Изображение остаётся на каждом ПК.");
        Section("4. Включите переход через край", $"На ПК A откройте «Экраны». Совместите края экранов. Программа сохранит согласованную карту. Если подходит начальная схема, нажмите «Применить карту». Для переименования экрана нажмите F2. Для возврата подведите курсор к зелёному участку или нажмите {ReturnLabel}.");
        Section("5. Настройте общий буфер", "На обоих ПК откройте «Буфер обмена». Обмен включён по умолчанию. Для крупных файлов задайте лимит приёма. Перетащите файл к стыку и отпустите в области передачи. Перетащите готовую карточку в нужное окно. Вернуть скрытую карточку можно из трея.");
        Section("6. Объедините звук", "Откройте «Звук» на обоих ПК. На ПК с наушниками выберите их и нажмите «Слушать второй ПК». На другом ПК выберите выход приложения и нажмите «Передавать звук». По умолчанию передаётся звук текущего выхода Windows. Микрофон не используется.");
        Section("7. Покажите экран", $"Откройте «Трансляция» на обоих ПК. На ПК A выберите источник и нажмите «Начать показ». На ПК B местной мышью выберите «В окне» или «На весь экран». На новых версиях {Shortcut} переключает управление независимо от показа. Для завершения нажмите «Остановить показ». При перегрузке программа снизит качество.");
        Section("8. Переключайте режимы", $"На ПК A назначьте источник для {ModeShortcut}. Нажмите сочетание и отпустите все клавиши. Подтвердите показ на ПК B. Повторное нажатие на ПК A завершит показ. При отключении ПК назначение сбрасывается.");
        Section("Чувствительность мыши", "На ПК A откройте «Управление». У каждого экрана свой ползунок. Для сброса одного экрана нажмите «Сбросить» в его строке. Настройки сохраняются в выбранном профиле.");
        Section("Работа в фоне", "Крестик скрывает окно в трей. Повторный запуск откроет его снова. Для полного выхода нажмите правой кнопкой на значок ULTAX KVM и выберите «Выйти».");
        Section("Профили и доступ", "Создайте отдельный профиль для каждой сети. Выберите «Активировать», чтобы начать подключение или приём. «Принимать в фоне» ожидает одного доверенного ПК. В профиле можно отозвать доверие.");
        Section("Если соединения нет", $"Проверьте адрес и TCP-порт {CurrentPort} в частной сети. Первые порты звука, видео и передачи файлов — {Pairing.AudioPort}, {Pairing.VideoPort} и {Pairing.FilePort}. Сверьте резервные порты в обоих профилях. Для новой попытки запустите приём заново.");
    }
}
