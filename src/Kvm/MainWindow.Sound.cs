using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ultax;

internal sealed class LevelMeter : FrameworkElement
{
    internal int Level { get; set; }
    protected override void OnRender(DrawingContext dc)
    {
        const int bars = 44;
        double step = ActualWidth / bars;
        if (step < 3) return;
        var dim = Paint.B("#3D4651");
        var normal = Paint.B("#72DCB6");
        var high = Paint.B("#F2C681");
        for (int i = 0; i < bars; i++)
        {
            var brush = i * 100 >= Level * bars ? dim : i < 35 ? normal : high;
            dc.DrawRoundedRectangle(brush, null, new(i * step, 0, step - 2, ActualHeight), 1, 1);
        }
    }
}

public partial class MainWindow
{
    private int volume = 70;
    private bool soundCapable, muted, loadingDevices, pickingDevice, demoSound;
    private SoundDevice[] devices = [];
    private SoundDevice? device;
    private string? pinnedOutput;
    private bool testingOutput;
    private string audioNotice = "", deviceNotice = "";
    private Window? transmitting;
    private AudioStream? sound;
    private AudioRoute currentRoute;
    private LevelMeter? soundMeter;
    private TextBlock? soundStats;
    private readonly DispatcherTimer soundTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };

    private void ConnectSound(Link session, PairedConnection pair, IPAddress local, IPAddress peer)
    {
        soundCapable = pair.SupportsAudio;
        session.EnableAudio(soundCapable);
        session.AudioChanged += () => Dispatcher.InvokeAsync(() =>
        {
            if (session != link) return;
            var next = session.Audio;
            if (next == currentRoute) return;
            if (next.Peer != AudioMode.Off && next.Local == AudioMode.Off)
            {
                audioNotice = "";
                if (device != null && !loadingDevices && !testingOutput && session.ResumeAudio(next)) return;
                if (!IsVisible) tray?.Notify("Запрос системного звука. Откройте раздел «Звук» на этом ПК.");
            }
            else if (currentRoute.Live && audioNotice.Length == 0) audioNotice = "Передача остановлена.";
            else if (currentRoute.Waiting && next.Local == AudioMode.Off && audioNotice.Length == 0)
                audioNotice = "Время ожидания истекло. Включите звук ещё раз.";
            currentRoute = next;
            sound = null;
            ShowTransmitting(false);
            soundTimer.Stop();
            if (next.Live && device == null)
            {
                audioNotice = "Звуковой выход недоступен. Выберите выход и повторите запрос.";
                session.ChooseAudio(AudioMode.Off);
                return;
            }
            if (next.Live && device != null)
            {
                audioNotice = "";
                var audio = new AudioStream { Volume = volume, Muted = muted };
                sound = audio;
                if (next.Local == AudioMode.Send) ShowTransmitting(true);
                soundTimer.Start();
                _ = StartAudio(session, pair, local, peer, next, device, pinnedOutput == null, audio);
            }
            UpdateAudioBadge();
            if (current == View.Sound) Switch(View.Sound);
        });
    }

    private async Task StartAudio(Link session, PairedConnection pair, IPAddress local, IPAddress peer,
        AudioRoute route, SoundDevice endpoint, bool follow, AudioStream audio)
    {
        var ct = session.AudioToken(route);
        try
        {
            await Task.Run(async () =>
            {
                using var stream = await Pairing.OpenAudio(pair, session.Controller, route, local, peer, ct, session: session);
                await audio.Run(stream, endpoint, follow, route.Local == AudioMode.Send, ct);
            }, ct);
        }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested || link != session || sound != audio) return;
            audioNotice = error switch
            {
                AudioFailure e => e.Message,
                ChannelPortError e => e.Message,
                AuthenticationException => "Не удалось проверить звуковое соединение.",
                SocketException se => PortFailure(se, "звук"),
                TimeoutException or OperationCanceledException => "Звуковой канал открыт. Истекло время ожидания аудиоданных. Повторите передачу.",
                DllNotFoundException or EntryPointNotFoundException => "Проверьте файл UltaxAudio.dll в папке приложения.",
                _ => "Звуковое соединение прервано. Включите его повторно."
            };
            Footer.Text = audioNotice;
            session.ChooseAudio(AudioMode.Off);
        }
    }

    private void ShowTransmitting(bool show)
    {
        var previous = transmitting;
        transmitting = null;
        previous?.Close();
        if (!show) return;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(14,6,0,6) };
        row.Children.Add(new TextBlock { Text = "Звук → " + peerName, MaxWidth = 260, FontSize = 14,
            Margin = new(0,0,12,0), Foreground = Paint.B("#F2C681") });
        AddButton(row, "Остановить", StopAudio);
        var panel = new Window { Title = "ULTAX KVM · Звук", Content = row, ShowInTaskbar = false,
            WindowStyle = WindowStyle.None, Background = Paint.B("#191C21"), FontFamily = FontFamily,
            ResizeMode = ResizeMode.NoResize, Topmost = true, ShowActivated = false,
            SizeToContent = SizeToContent.WidthAndHeight, Top = SystemParameters.WorkArea.Top + 8 };
        panel.Loaded += (_,_) => panel.Left = SystemParameters.WorkArea.Right - panel.ActualWidth - 8;
        panel.Closed += (_,_) =>
        {
            if (transmitting != panel) return;
            transmitting = null;
            StopAudio();
        };
        transmitting = panel;
        panel.Show();
    }

    private void ClearAudio()
    {
        soundTimer.Stop();
        ShowTransmitting(false);
        soundCapable = false;
        currentRoute = default;
        audioNotice = "";
        muted = false;
        sound = null;
    }

    private void StopAudio()
    {
        audioNotice = "Обмен звуком остановлен на этом ПК.";
        link?.ChooseAudio(AudioMode.Off);
    }

    private void BeginSound(AudioMode mode, AudioRoute expected)
    {
        if (link == null || device == null) return;
        pickingDevice = false;
        audioNotice = "";
        if (!link.ChooseAudio(mode, localApproval: true, expected: expected))
            Footer.Text = !link.SupportsParallelMedia && !controller && link.Active
                ? "Для запуска звука во время управления обновите ULTAX на обоих ПК."
                : "Запрос звука изменился. Проверьте направление и повторите выбор.";
    }

    private void UpdateAudioBadge()
    {
        var state = link?.Audio ?? default;
        AudioBadge.Visibility = state.Local == AudioMode.Off && state.Peer == AudioMode.Off ? Visibility.Collapsed : Visibility.Visible;
        AudioBadge.Content = state.Local == AudioMode.Off ? "Запрос звука" : state.Waiting ? "Звук · ожидание" :
            state.Local == AudioMode.Send ? "Звук →" : muted ? "Без звука" : "Звук ←";
        AutomationProperties.SetName(AudioBadge, state.Local == AudioMode.Off ? "Запрос звука" :
            state.Local == AudioMode.Send ? "Передача звука" : "Приём звука");
    }

    private void UpdateSoundMeter()
    {
        if (sound?.ActiveOutput is { } active && active != device)
        {
            device = active;
            if (current == View.Sound) { Switch(View.Sound); return; }
        }
        if (soundMeter == null || soundStats == null) return;
        var value = demoSound ? 61 : sound?.Peak ?? 0;
        soundMeter.Level = value;
        soundMeter.InvalidateVisual();
        string status = sound is { Started: true } || demoSound
            ? currentRoute.Local == AudioMode.Send ? "Системный звук" : "Приём до регулировки громкости"
            : "Подключение…";
        string buffer = currentRoute.Local == AudioMode.Listen ? $"   ·   Буфер {sound?.BufferMs ?? 20} мс" : "";
        soundStats.Text = $"{status}   ·   Пик {value} %{buffer}   ·   Пропуски {sound?.Drops ?? 0}";
    }

    private void AudioClick(object sender, RoutedEventArgs args)
    {
        Switch(View.Sound);
        if (currentRoute.Local == AudioMode.Off && !loadingDevices) _ = LoadDevices();
    }

    private async Task LoadDevices()
    {
        if (loadingDevices || currentRoute.Local != AudioMode.Off) return;
        loadingDevices = true;
        pickingDevice = false;
        if (current == View.Sound) Switch(View.Sound);
        try
        {
            var result = await Task.Run(Wasapi.List);
            if (exiting) return;
            devices = result;
            device = SoundDevice.Resolve(devices, pinnedOutput);
            deviceNotice = devices.Length == 0 ? "Нет активных выходов Windows. Подключите наушники или колонки." :
                device != null ? "" : pinnedOutput == null ? "У Windows нет выхода по умолчанию. Выберите устройство." :
                "Закреплённый выход отключён. Подключите его или выберите другой.";
        }
        catch (Exception e) when (e is AudioFailure or DllNotFoundException or EntryPointNotFoundException)
        {
            devices = [];
            device = null;
            deviceNotice = "Список выходов недоступен. Проверьте службу звука Windows и файл UltaxAudio.dll.";
        }
        finally
        {
            loadingDevices = false;
            if (!exiting && current == View.Sound) Switch(View.Sound);
        }
    }

    private string AudioDescription(AudioRoute route)
    {
        if (audioNotice.Length != 0) return audioNotice;
        if (link == null) return "Подключите второй ПК. Звук можно слушать на любом из двух компьютеров.";
        if (!soundCapable) return "Второй ПК использует старый протокол. Для звука обновите оба ПК до версии 0.0.4.";
        if (route.Live) return route.Local == AudioMode.Send
            ? "Передаётся весь звук выбранного выхода. Он также остаётся слышен на этом ПК."
            : "Windows смешивает звук второго ПК с местным звуком на выбранном выходе.";
        if (route.Waiting)
        {
            if (route.Local == route.Peer) return "Оба ПК выбрали одну роль. Отмените ожидание на одном ПК и выберите другую роль.";
            return route.Local == AudioMode.Send ? "На втором ПК нажмите «Слушать второй ПК». Ожидание до 90 секунд."
                : "На втором ПК нажмите «Передавать звук». Ожидание до 90 секунд.";
        }
        if (route.Peer == AudioMode.Send) return "Второй ПК предлагает передать звук. Выберите выход и нажмите «Слушать второй ПК».";
        if (route.Peer == AudioMode.Listen) return "Второй ПК запрашивает звук. Нажмите «Передавать звук», чтобы передать все звуки выбранного выхода.";
        return "При передаче второй ПК слышит все звуки выбранного выхода, включая звонки и уведомления. Микрофон не используется.";
    }

    private void RenderAudio()
    {
        var state = link?.Audio ?? default;
        bool busy = state.Local != AudioMode.Off;
        bool canStart = soundCapable && device != null && !loadingDevices && !testingOutput;
        var title = state.Live ? (state.Local == AudioMode.Send ? "Этот ПК   →   " + peerName : peerName + "   →   Этот ПК")
            : state.Waiting ? "Ожидание второго ПК" : "Системный звук";
        var route = Section(title, AudioDescription(state));
        if (state.Live)
        {
            soundMeter = new LevelMeter { Height = 13, Margin = new(0,16,0,0) };
            route.Children.Add(soundMeter);
            soundStats = Text("");
            soundStats.Margin = new(0,7,0,0);
            route.Children.Add(soundStats);
            UpdateSoundMeter();
        }
        var choices = Row(route);
        if (busy) AddButton(choices, state.Live ? "Остановить звук" : "Отменить ожидание", StopAudio, true);
        else if (link == null) AddButton(choices, "Подключить ПК", () => Switch(View.Connection), true);
        else
        {
            bool sendRequested = state.Peer == AudioMode.Listen;
            AddMediaButton(choices, "Слушать второй ПК", () => BeginSound(AudioMode.Listen, state), !sendRequested).IsEnabled = canStart;
            AddMediaButton(choices, "Передавать звук", () => BeginSound(AudioMode.Send, state), sendRequested).IsEnabled = canStart;
            if (!controller && link.SupportsParallelMedia)
                AddMediaHint(route, "Подтвердите направление мышью или клавиатурой этого ПК. Управление останется активным.");
        }

        if (link is { Controller: false, SupportsParallelMedia: true } session)
        {
            if (session.RepeatAudio != AudioMode.Off)
            {
                string direction = session.RepeatAudio == AudioMode.Send ? "передачу" : "приём";
                AddMediaHint(route, $"До отключения второй ПК может повторно включать {direction} звука. Остановка на этом ПК отменит разрешение.");
                AddButton(Row(route), "Отозвать разрешение на повтор", () =>
                {
                    session.RevokeAudioRepeat();
                    Switch(View.Sound);
                });
            }
            else if (state.Live)
            {
                AddMediaHint(route, "Можно разрешить второму ПК повторно включать звук в этом направлении до отключения.");
                AddMediaButton(Row(route), "Разрешить повтор до отключения", () =>
                {
                    if (session.PermitAudioRepeat(state, true)) Switch(View.Sound);
                });
            }
        }

        if (busy)
        {
            var activeOutput = Section("Выход на этом ПК  ·  " + device?.Name,
                pinnedOutput == null ? "При смене выхода Windows звук переключится автоматически." :
                "Выход закреплён. При его отключении передача остановится.");
            var format = Text("PCM    ·    48 кГц    ·    16 бит    ·    Стерео");
            format.Foreground = Paint.B("#F2C681");
            format.Margin = new(0,8,0,0);
            activeOutput.Children.Add(format);
        }
        else RenderDevicePicker();
        if (state.Local == AudioMode.Send)
        {
            Section("Если слышен микрофон", "Проверьте «Прослушивать с данного устройства» в свойствах микрофона и настройки виртуального микшера. В передачу входит всё, что воспроизводит выбранный выход.");
            return;
        }
        RenderMixer();
    }

    private async Task TestOutput()
    {
        if (testingOutput || device == null || currentRoute.Local != AudioMode.Off) return;
        testingOutput = true;
        string? pinned = pinnedOutput;
        Switch(View.Sound);
        try
        {
            await Task.Run(() => Wasapi.PlayTone(pinned));
            deviceNotice = "Сигнал воспроизведён на этом ПК.";
        }
        catch (Exception error) when (error is AudioFailure or DllNotFoundException or EntryPointNotFoundException)
        {
            deviceNotice = "Не удалось воспроизвести сигнал. Обновите список выходов.";
        }
        finally
        {
            testingOutput = false;
            if (!exiting && current == View.Sound) Switch(View.Sound);
        }
    }

    private void RenderDevicePicker()
    {
        var output = Section("Выход на этом ПК", deviceNotice.Length > 0 ? deviceNotice :
            "Выберите выход с местным звуком или наушники для прослушивания двух ПК.");
        var row = Row(output);
        string name = loadingDevices ? "Поиск устройств…" : device == null ? "Выбрать выход" :
            pinnedOutput == null ? "Windows  ·  " + device.Name : device.Name;
        var select = AddButton(row, name, () => { pickingDevice = !pickingDevice; Switch(View.Sound); });
        select.Width = 410;
        row.SizeChanged += (_, e) => select.MaxWidth = Math.Max(120, e.NewSize.Width - 12);
        select.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var dock = new DockPanel();
        var arrow = new TextBlock { Text = pickingDevice ? "⌃" : "⌄", Margin = new(12,0,0,0) };
        DockPanel.SetDock(arrow, Dock.Right);
        dock.Children.Add(arrow);
        dock.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis });
        select.Content = dock;
        select.ToolTip = name;
        AutomationProperties.SetName(select, "Выход. " + name);
        select.IsEnabled = !loadingDevices && !testingOutput && devices.Length > 0;
        AddButton(row, "Обновить", () => _ = LoadDevices()).IsEnabled = !loadingDevices && !testingOutput;
        AddButton(row, testingOutput ? "Проверка…" : "Проверить звук", () => _ = TestOutput()).IsEnabled =
            !loadingDevices && !testingOutput && !pickingDevice && device != null;
        if (pickingDevice)
        {
            void SelectOutput(string? pinned)
            {
                if (pinned != pinnedOutput) link?.RevokeAudioRepeat();
                pinnedOutput = pinned;
                device = SoundDevice.Resolve(devices, pinned);
                SaveOptions();
                pickingDevice = false;
                deviceNotice = "";
                Switch(View.Sound);
            }
            AddButton(output, "Текущий выход Windows", () => SelectOutput(null), pinnedOutput == null)
                .IsEnabled = devices.Any(item => item.Default);
            foreach (var candidate in devices)
            {
                var item = AddButton(output, candidate.Name + (candidate.Default ? "   ·   По умолчанию" : ""),
                    () => SelectOutput(candidate.Id), candidate.Id == pinnedOutput);
                item.Margin = new(0,6,0,0);
                item.HorizontalContentAlignment = HorizontalAlignment.Left;
                item.ToolTip = candidate.Name;
            }
        }

    }

    private void RenderMixer()
    {
        var mix = Section("Громкость второго ПК", "Меняется только входящий поток. Громкость Windows и местных программ сохраняется.");
        var controls = Row(mix);
        var percent = Text(volume + " %", "Title");
        percent.Width = 70;
        controls.Children.Add(percent);
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = volume, Width = 310, SmallChange = 1,
            LargeChange = 10, TickFrequency = 1, IsSnapToTickEnabled = true, Margin = new(0,0,20,0),
            VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(slider, "Громкость второго ПК в процентах");
        slider.ValueChanged += (_,_) =>
        {
            volume = (int)slider.Value;
            percent.Text = volume + " %";
            if (sound != null) sound.Volume = volume;
            SaveOptions();
        };
        controls.Children.Add(slider);
        Button? toggle = null;
        toggle = AddButton(controls, muted ? "Включить звук" : "Без звука", () =>
        {
            muted = !muted;
            if (sound != null) sound.Muted = muted;
            toggle!.Content = muted ? "Включить звук" : "Без звука";
            UpdateAudioBadge();
        });
    }

    private void PreviewSound(int page)
    {
        controller = page < 58;
        peerName = "LAPTOP-B";
        protocol = "TLS 1.3";
        device = new SoundDevice("example", "Наушники (USB Audio)", true);
        devices = [device, new("second", "Динамики (HD Audio)", false)];
        link = new Link(controller, new DesktopInput()) { SupportsParallelMedia = true };
        soundCapable = true;
        link.EnableAudio(true);
        if (page >= 58)
        {
            link.Receive(new(Op.AudioChoice, 1, (int)AudioMode.Listen));
            if (page == 59)
            {
                link.ChooseAudio(AudioMode.Send, true);
                demoSound = true;
            }
        }
        else if (page != 16) link.ChooseAudio(page == 17 ? AudioMode.Send : AudioMode.Listen);
        if (page is 14 or 17)
        {
            link.Receive(new(Op.AudioChoice, 1, page == 14 ? 1 : 2));
            demoSound = true;
        }
        currentRoute = link.Audio;
        Switch(View.Sound);
    }
}
