using System.IO;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Ultax;

public partial class MainWindow
{
    private Display[] screens = [];
    private Display? chosenScreen;
    private VirtualDisplay? displayLease;
    private CancellationTokenSource? addingDisplay;
    private CancellationTokenSource? sourceCheck;
    private bool DisplayPending => displayLease != null || addingDisplay != null || waitingKeys != null || CheckingLayout;
    private bool DisplayBlocksInput => addingDisplay != null || waitingKeys != null || CheckingLayout ||
        displayLease != null && link?.SupportsParallelMedia != true;
    private int resolution, videoMbps = -1;
    private VideoState? activeFormat;
    private VideoLimit? liveLimit;
    private bool videoSupported, adapterPresent, videoReady;
    private string videoNotice = "";
    private VideoRoute currentVideo;
    private Window? presentingBar, viewer;
    private Image? picture;
    private Action? updateVideoFormat;
    private string[] metricValues = ["—", "—", "—"];
    private TextBlock[] metricLabels = [];

    private void VideoClick(object sender, RoutedEventArgs e)
    {
        if (link?.Video.Busy != true && !DisplayPending)
        {
            LoadScreens();
            RestoreVideoSource();
        }
        Switch(View.Video);
    }

    private void LoadScreens()
    {
        try
        {
            adapterPresent = VideoDevice.UltaxHasAdapter() == 1;
            screens = VideoDevice.List();
            if (chosenScreen != Display.Pattern && !screens.Contains(chosenScreen)) chosenScreen = null;
        }
        catch (Exception e) when (e is IOException or DllNotFoundException or EntryPointNotFoundException)
        {
            screens = [];
            adapterPresent = false;
            chosenScreen = null;
            videoNotice = "Не удалось найти экраны. Проверьте файл UltaxVideo.dll.";
        }
        if (displayLease == null && !CheckingLayout && quickSource != null && !quickSource.Available(screens, adapterPresent))
        {
            UnbindMode();
            videoNotice = "Источник недоступен. Назначьте клавишу показа заново.";
        }
    }

    private void VideoDisplaysChanged()
    {
        sourceCheck?.Cancel();
        if (addingDisplay != null || checking != null) return;
        if (CheckingLayout)
        {
            LoadScreens();
            if (current == View.Video) Switch(View.Video);
            return;
        }
        if (quickSource?.Screen is { Test: false }) UnbindMode();
        waitingKeys?.Cancel();
        if (link?.Video.Busy == true)
        {
            videoNotice = "Набор экранов изменился. Выберите экран и начните показ заново.";
            link.StopVideo(link.Video.Id);
        }
        else if (displayLease != null) ReleaseDisplay();
        chosenScreen = null;
        if (current == View.Video) { LoadScreens(); Switch(View.Video); }
    }

    private void ReleaseDisplay()
    {
        addingDisplay?.Cancel();
        addingDisplay = null;
        var plan = displayLease;
        displayLease = null;
        chosenScreen = null;
        if (plan == null) return;
        if (link is { Controller: true } session)
        {
            session.Return();
            control?.Close();
        }
        try { if (plan.Attached) DesktopEdge.ReturnCursor(plan); }
        catch (Exception e) when (e is IOException or DllNotFoundException or EntryPointNotFoundException) { }
        finally { plan.Detach(); }
        if (link != null) _ = CheckLayout(plan);
    }

    private void CancelDisplay()
    {
        videoNotice = addingDisplay == null ? "Виртуальный экран отключён." : "Подключение отменено.";
        ReleaseDisplay();
        RefreshEdgeTimer();
        Switch(View.Video);
    }

    private async Task AddDisplay(bool show)
    {
        var session = link;
        if (session is not { Controller: true, Active: false } || session.Video.Busy || !videoSupported ||
            control != null || starting || DisplayPending) return;
        LoadScreens();
        var plan = new VirtualDisplay(screens);
        if (!adapterPresent || !plan.Available)
        {
            videoNotice = "Проверьте драйвер ULTAX и отключите дублирование экранов в Windows.";
            Switch(View.Video);
            return;
        }
        using var operation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        addingDisplay = operation;
        displayLease = plan;
        chosenScreen = null;
        RefreshEdgeTimer();
        Switch(View.Video);
        try
        {
            await plan.Attach(Task.Run(VideoDevice.UltaxAttach, operation.Token), operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            var target = await plan.WaitForTarget(VideoDevice.List, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (addingDisplay != operation || link != session) return;
            LoadScreens();
            if (plan.Observe(screens) != target || session.Video.Busy || session.Active)
                throw new VideoFailure("Расположение экранов изменилось. Повторите подключение.");
            chosenScreen = target;
            if (show)
            {
                var size = target.Fit(VideoQuality.Ceiling(resolution, session.SupportsAdaptive));
                if (!session.OfferVideo(size.Width, size.Height))
                    throw new VideoFailure("Не удалось запросить показ. Верните управление на этот ПК.");
            }
            videoNotice = show ? "" : "Виртуальный экран готов. Выберите «Начать показ».";
        }
        catch (Exception error) when (error is VideoFailure or OperationCanceledException or IOException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            if (addingDisplay != operation) return;
            videoNotice = error is VideoFailure ? error.Message :
                "Виртуальный экран недоступен. Проверьте режим расширения в Windows и повторите попытку.";
            ReleaseDisplay();
        }
        finally
        {
            if (session == link && (addingDisplay == operation || recovery == plan))
            {
                addingDisplay = null;
                RefreshEdgeTimer();
                if (current is View.Video or View.Home or View.Connection or View.Edges) Switch(current);
            }
        }
    }

    private void ConnectVideo(Link session, PairedConnection pair, IPAddress local, IPAddress peer)
    {
        videoSupported = pair.SupportsVideo;
        session.EnableVideo(videoSupported);
        session.VideoChanged += () => Dispatcher.InvokeAsync(() =>
        {
            if (session != link) return;
            var next = session.Video;
            // An immediate rejection may arrive before the dispatcher has
            // processed the pending offer. Always restore the idle UI then.
            if (currentVideo == next && next.Busy) return;
            currentVideo = next;
            CloseVideoWindows();
            if (!next.Busy)
            {
                fullScreenOffer = default;
                if (videoNotice.Length == 0) videoNotice = "Показ завершён или запрос отменён.";
                if (displayLease != null) ReleaseDisplay();
            }
            if (next.Busy) videoNotice = "";
            if (next.Accepted)
            {
                if (session.Controller)
                {
                    LoadScreens();
                    if (chosenScreen == null || displayLease != null && displayLease.OwnedTarget(screens) == null)
                    {
                        videoNotice = "Экран изменился во время ожидания. Выберите источник заново.";
                        session.StopVideo(next.Id);
                        return;
                    }
                    ShowPresenting(session, next);
                }
                _ = StartVideo(session, pair, local, peer, next, chosenScreen);
            }
            // RefreshEdgeTimer clears pending returns and drop targets. An
            // independent video transition must leave both untouched.
            if (!session.SupportsParallelMedia || DisplayPending) RefreshEdgeTimer();
            UpdateVideoBadge();
            if (current is View.Video or View.Home or View.Connection or View.Edges) Switch(current);
            if (current == View.Video) Page.ScrollToTop();
            if (next.Busy && !controller && !next.Accepted)
            {
                Footer.Text = "Запрос на показ экрана. Откройте «Трансляция».";
                if (!IsActive || WindowState == WindowState.Minimized) ShowVideoRequest(session, next);
            }
        });
    }

    private async Task CheckSource()
    {
        if (sourceCheck != null || link?.Video.Busy == true || link?.Controller == false ||
            chosenScreen is not { Available: true } display || DisplayBlocksInput) return;
        using var attempt = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        sourceCheck = attempt;
        Switch(View.Video);
        string result;
        try
        {
            int ceiling = VideoQuality.Ceiling(resolution, link?.SupportsAdaptive != false);
            var sample = await ScreenCapture.Check(display, ceiling, videoMbps, attempt.Token);
            result = sample.Description;
        }
        catch (Exception error)
        {
            result = error switch
            {
                OperationCanceledException => "Проверка отменена или истекло время ожидания.",
                VideoFailure failure => failure.Message,
                DllNotFoundException or EntryPointNotFoundException => "Проверьте файл UltaxVideo.dll.",
                _ => $"Не удалось проверить источник (0x{error.HResult:X8})."
            };
        }
        if (sourceCheck != attempt) return;
        sourceCheck = null;
        if (exiting) return;
        if (display == chosenScreen && link?.Video.Busy != true) videoNotice = result;
        if (current == View.Video) Switch(current);
    }

    private void BeginVideo()
    {
        if (sourceCheck != null || link == null || starting || control != null && !link.SupportsParallelMedia || link.Video.Busy || chosenScreen == null ||
            addingDisplay != null || waitingKeys != null || CheckingLayout) return;
        LoadScreens();
        if (chosenScreen is not { Available: true } || displayLease != null && displayLease.OwnedTarget(screens) == null)
            videoNotice = "Выберите доступный экран.";
        else
        {
            var size = chosenScreen.Fit(VideoQuality.Ceiling(resolution, link.SupportsAdaptive));
            videoNotice = link.OfferVideo(size.Width, size.Height) ? "" :
                !link.SupportsParallelMedia && link.Active ? "Для совместной работы показа и KVM обновите оба ПК." :
                "Не удалось запросить показ. Проверьте подключение и выбранный экран.";
        }
        Switch(View.Video);
    }

    private async Task StartVideo(Link session, PairedConnection pair, IPAddress local, IPAddress peer,
        VideoRoute route, Display? display)
    {
        var ct = session.VideoToken(route);
        int targetRate = videoMbps;
        var limit = liveLimit = session.Controller && session.SupportsAdaptive ? new VideoLimit() : null;
        var interval = new Stopwatch();
        int frames = 0;
        long bytes = 0;
        double totalMs = 0;
        void FormatChanged(VideoState state)
        {
            interval.Reset();
            frames = 0;
            bytes = 0;
            totalMs = 0;
            Dispatcher.InvokeAsync(() =>
            {
                if (session != link || currentVideo != route || ct.IsCancellationRequested) return;
                activeFormat = state;
                metricValues = ["—", "—", "—"];
                foreach (var label in metricLabels) label.Text = "—";
                updateVideoFormat?.Invoke();
            });
        }
        void Report(VideoSample sample)
        {
            if (!interval.IsRunning) { interval.Start(); return; }
            if (sample.Bytes > 0)
            {
                frames++;
                bytes += sample.Bytes;
                totalMs += sample.Milliseconds;
            }
            double seconds = interval.Elapsed.TotalSeconds;
            if (seconds < 1) return;
            string[] values = [$"{frames / seconds:F1}", $"{bytes * 8 / seconds / 1e6:F2}",
                frames > 0 ? $"{totalMs / frames:F1}" : "—"];
            frames = 0;
            bytes = 0;
            totalMs = 0;
            interval.Restart();
            Dispatcher.InvokeAsync(() =>
            {
                if (session != link || currentVideo != route || ct.IsCancellationRequested) return;
                metricValues = values;
                for (int i = 0; i < metricLabels.Length; ++i) metricLabels[i].Text = values[i];
            });
        }
        void Ready()
        {
            if (ct.IsCancellationRequested || link != session || currentVideo != route) return;
            videoReady = true;
            UpdateVideoBadge();
            if (current is View.Home or View.Video) Switch(current);
        }
        async Task Present(BitmapSource frame)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (session != link || currentVideo != route) throw new OperationCanceledException();
                if (viewer == null) ShowViewer(session, route, frame);
                else picture!.Source = frame;
                if (!videoReady) Ready();
            }, DispatcherPriority.Normal, ct);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, ct);
        }
        try
        {
            await Task.Run(async () =>
            {
                using var stream = await Pairing.OpenVideo(pair, session.Controller, route, local, peer, ct, session: session);
                if (session.Controller && display != null)
                    await VideoStream.Send(stream, display, route, () => Dispatcher.InvokeAsync(Ready), ct, targetRate, Report, FormatChanged, limit);
                else if (!session.Controller) await VideoStream.Receive(stream, route, Present, ct, changed: FormatChanged, report: Report);
                else throw new VideoFailure("Выбранный экран недоступен.");
            }, ct);
        }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested || link != session || currentVideo != route) return;
            videoNotice = error switch
            {
                VideoFailure e => e.Message,
                ChannelPortError e => e.Message,
                SocketException se => PortFailure(se, "видео"),
                VideoFrameTimeout e => e.Message,
                OperationCanceledException => "Видеоканал открыт. Истекло время ожидания формата или кадра. Повторите показ.",
                AuthenticationException => "Не удалось подтвердить видеосоединение.",
                DllNotFoundException or EntryPointNotFoundException => "Проверьте файл UltaxVideo.dll.",
                _ => "Видеоканал закрыт. Запустите показ повторно."
            };
            session.StopVideo(route.Id);
        }
    }

    private VideoRoute fullScreenOffer;

    private void AcceptShow(VideoRoute route, bool fullscreen)
    {
        if (link?.AcceptVideo(route, localApproval: true) == true) fullScreenOffer = fullscreen ? route : default;
    }

    private void ShowViewer(Link session, VideoRoute route, BitmapSource first)
    {
        picture = new Image { Stretch = Stretch.Uniform, Source = first };
        AutomationProperties.SetName(picture, "Экран от " + peerName);
        var window = new Window
        {
            Title = $"ULTAX KVM   ·   {peerName}   ·   F11 — полный экран   ·   Esc — остановить показ",
            Width = Math.Min(1120, SystemParameters.WorkArea.Width),
            Height = Math.Min(700, SystemParameters.WorkArea.Height),
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = Brushes.Black, Content = picture, ShowActivated = !session.Active
        };
        void SetFullScreen(bool enter)
        {
            window.WindowState = WindowState.Normal;
            window.WindowStyle = enter ? WindowStyle.None : WindowStyle.SingleBorderWindow;
            window.ResizeMode = enter ? ResizeMode.NoResize : ResizeMode.CanResize;
            if (enter) window.WindowState = WindowState.Maximized;
        }
        window.PreviewKeyDown += (_, args) =>
        {
            if (session.Active && !MediaConsent.FromLocalDevice()) return;
            if (args.Key == Key.Escape) { session.StopVideo(route.Id); args.Handled = true; }
            if (args.Key != Key.F11 || args.IsRepeat) return;
            args.Handled = true;
            SetFullScreen(window.WindowStyle != WindowStyle.None);
        };
        window.Closed += (_,_) =>
        {
            if (viewer != window) return;
            viewer = null;
            session.StopVideo(route.Id);
        };
        viewer = window;
        if (route == (fullScreenOffer with { Accepted = true })) SetFullScreen(true);
        window.Show();
    }

    private void ShowVideoRequest(Link session, VideoRoute route)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(14,6,0,6) };
        row.Children.Add(new TextBlock { Text = $"{peerName} предлагает показ", MaxWidth = 320,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0,0,14,0), Foreground = Paint.B("#F2C681") });
        AddButton(row, "К запросу", () =>
        {
            if (session != link || session.Video != route) return;
            var panel = presentingBar;
            presentingBar = null;
            panel?.Close();
            Reopen();
            Switch(View.Video);
        });
        AddButton(row, "Отклонить", () => session.StopVideo(route.Id));
        ShowVideoBar(session, route, row);
    }

    private void ShowPresenting(Link session, VideoRoute route)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(14,6,0,6) };
        row.Children.Add(new TextBlock { Text = $"{chosenScreen?.Label}  →  {peerName}", MaxWidth = 360,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0,0,14,0), Foreground = Paint.B("#F2C681") });
        AddButton(row, "Остановить показ", () => session.StopVideo(route.Id));
        ShowVideoBar(session, route, row);
    }

    private void ShowVideoBar(Link session, VideoRoute route, StackPanel row)
    {
        var panel = new Window { Title = "ULTAX KVM · Трансляция", Content = row, ShowInTaskbar = false,
            WindowStyle = WindowStyle.None, Background = Paint.B("#191C21"), FontFamily = FontFamily,
            ResizeMode = ResizeMode.NoResize, Topmost = true, ShowActivated = false,
            SizeToContent = SizeToContent.WidthAndHeight };
        panel.Loaded += (_,_) =>
        {
            panel.Left = SystemParameters.WorkArea.Right - panel.ActualWidth - 8;
            panel.Top = SystemParameters.WorkArea.Bottom - panel.ActualHeight - 8;
        };
        panel.Closed += (_,_) =>
        {
            if (presentingBar != panel) return;
            presentingBar = null;
            session.StopVideo(route.Id);
        };
        presentingBar = panel;
        panel.Show();
    }

    private void CloseVideoWindows()
    {
        var old = viewer;
        viewer = null;
        picture = null;
        old?.Close();
        old = presentingBar;
        presentingBar = null;
        old?.Close();
        videoReady = false;
        updateVideoFormat = null;
        activeFormat = null;
        liveLimit = null;
        metricLabels = [];
        metricValues = ["—", "—", "—"];
    }

    private void ClearVideo()
    {
        sourceCheck?.Cancel();
        sourceCheck = null;
        CloseVideoWindows();
        UnbindMode();
        fullScreenOffer = default;
        checking?.Cancel();
        checking = null;
        recovery = null;
        ReleaseDisplay();
        videoSupported = false;
        currentVideo = default;
        videoNotice = "";
    }

    private void StopVideo()
    {
        if (link != null) link.StopVideo(link.Video.Id);
    }

    private void UpdateVideoBadge()
    {
        var state = link?.Video ?? default;
        VideoBadge.Visibility = state.Busy || DisplayPending ? Visibility.Visible : Visibility.Collapsed;
        VideoBadge.Content = CheckingLayout ? checking == null ? "Проверьте экраны" : "Проверка экранов" :
            !state.Busy ? "Подготовка экрана" :
            !state.Accepted ? (controller ? "Показ · ожидание" : "Принять показ?") :
            !videoReady ? "Видео · запуск" : controller ? "Экран →" : "Экран ←";
        AutomationProperties.SetName(VideoBadge, "Трансляция. " + VideoBadge.Content);
    }

    private void RenderVideo()
    {
        metricLabels = [];
        if (RenderTransition()) return;
        if (addingDisplay != null)
        {
            var wait = Section("Подключение экрана ULTAX",
                "Если Windows запросит режим, выберите «Расширить эти экраны». Ожидание длится до 20 секунд.");
            AddButton(Row(wait), "Отменить", CancelDisplay, true);
            Section("Проверка экрана", "Программа проверит, что появился отдельный экран ULTAX и основной монитор остался прежним. Для показа потребуется подтверждение на втором ПК.");
            return;
        }
        var route = link?.Video ?? default;
        if (sourceCheck is { } check && !route.Busy)
        {
            var test = Section("Локальная проверка", $"Получаем и кодируем один кадр · {chosenScreen?.Label}. Кадр не сохраняется и не передаётся.");
            AddButton(Row(test), "Отменить проверку", check.Cancel);
            return;
        }
        if (route.Busy)
        {
            string title = !route.Accepted ? controller ? "Ожидание второго ПК" : "Запрос от " + peerName :
                !videoReady ? "Подключение видео…" : controller ? "Показ на " + peerName : "Экран от " + peerName;
            bool parallel = link?.SupportsParallelMedia == true && !DisplayBlocksInput;
            string description = !route.Accepted ? controller
                ? "На втором ПК откройте «Трансляция» и выберите режим просмотра. Запрос действует 90 секунд."
                : "Выберите режим просмотра мышью или клавиатурой этого ПК. Ваш экран останется доступен только на этом ПК."
                : "Для завершения нажмите «Остановить показ».";
            var state = Section(title, description + (parallel ? " Управление и переходы между ПК доступны." :
                DisplayPending ? " Переходы приостановлены на время изменения экранов." :
                " Для совместной работы показа и KVM обновите ULTAX на обоих ПК."));
            var line = Text("");
            line.Foreground = Paint.B("#F2C681");
            line.Margin = new(0,15,0,0);
            state.Children.Add(line);
            var reason = Text("");
            state.Children.Add(reason);
            updateVideoFormat = () =>
            {
                string format = activeFormat?.Mode switch
                {
                    VideoMode.Hardware => "H.264    ·    GPU отправителя    ·    до 30 кадров/с",
                    VideoMode.Software => "H.264    ·    CPU отправителя    ·    до 30 кадров/с",
                    VideoMode.Jpeg => "JPEG    ·    до 15 кадров/с",
                    _ => route.Accepted ? "Проверка кодека" : "Ожидание согласия"
                };
                var actual = activeFormat?.Size ?? route;
                line.Text = $"{(controller ? chosenScreen?.Label + "    ·    " : "")}{actual.Width} × {actual.Height}    ·    {format}";
                reason.Text = activeFormat?.Explanation ?? "";
                reason.Visibility = reason.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            };
            updateVideoFormat();
            var buttons = Row(state);
            if (!controller && !route.Accepted)
            {
                AddMediaButton(buttons, "В окне", () => AcceptShow(route, false), true);
                AddMediaButton(buttons, "На весь экран", () => AcceptShow(route, true));
            }
            AddButton(buttons, route.Accepted ? "Остановить показ" : controller ? "Отменить запрос" : "Отклонить",
                () => link?.StopVideo(route.Id), route.Accepted);
            if (displayLease != null)
                RenderWindowReturn(displayLease);
            if (videoReady && liveLimit is { } live) RenderLiveQuality(route, live);
            if (videoReady) RenderVideoMetrics();
            Section("Просмотр на втором ПК", "F11 включает и выключает полный экран. Esc в окне просмотра завершает показ. Звук и буфер обмена работают независимо.");
            return;
        }

        if (link != null && (!controller || !videoSupported))
        {
            Section(videoSupported ? "Приём изображения" : "Требуется обновление",
                !videoSupported ? "Для трансляции нужна версия 0.0.5 или новее на обоих ПК." :
                videoNotice.Length > 0 ? videoNotice : "На управляющем ПК выберите источник и нажмите «Начать показ». Здесь появится запрос.");
            return;
        }

        var source = Section("Источник изображения", videoNotice.Length > 0 ? videoNotice :
            "Выберите один экран. Второй ПК увидит всё на этом экране, включая уведомления.");
        var choices = new WrapPanel { Margin = new(0,14,0,0) };
        source.Children.Add(choices);
        foreach (var screen in screens.Append(Display.Pattern)) AddDisplayChoice(choices, screen);
        bool modern = link?.SupportsAdaptive != false;
        int ceiling = VideoQuality.Ceiling(resolution, modern);
        string detail = modern ?
            "Авто использует разрешение источника до 4K. Выберите предел вручную, чтобы ограничить качество. При перегрузке оно снизится, затем восстановится до этого предела." :
            "Второй ПК поддерживает до 1080p. Для 4K и автоматической смены качества обновите оба ПК.";
        if (chosenScreen is { Available: true } selected)
        {
            var size = selected.Fit(ceiling);
            detail += $" Для этого источника доступно до {size.Width} × {size.Height}.";
        }
        var limits = Section("Качество трансляции", detail);
        var choicesRow = Row(limits);
        foreach (int limit in VideoQuality.Levels.Prepend(0))
        {
            string title = VideoQuality.Label(limit);
            bool active = resolution == limit;
            var button = AddButton(choicesRow, title, () => { resolution = limit; Switch(View.Video); SaveOptions(); }, active);
            button.IsEnabled = modern || limit <= 1080;
            button.Padding = new(11, 6, 11, 6);
            AutomationProperties.SetName(button, (limit == 0 ? title : $"До {title}") + (active ? ", выбрано" : ""));
        }
        var options = Row(limits);
        AddButton(options, "Обновить", () => { videoNotice = ""; LoadScreens(); Switch(View.Video); });
        AddButton(options, "Проверить источник", () => _ = CheckSource()).IsEnabled = chosenScreen?.Available == true;
        if (link == null) AddButton(options, "Подключить ПК", () => Switch(View.Connection), true);
        else AddButton(options, "Начать показ", BeginVideo, true).IsEnabled = chosenScreen?.Available == true;
        AddMediaHint(limits, "«Проверить источник» кодирует один кадр на этом ПК без сохранения и отправки.");

        if (link != null && displayLease == null) RenderQuickMode();

        var quality = Section("Кодирование", videoMbps == 0 ?
            "JPEG передаёт до 15 кадров/с. Размер каждого кадра зависит от изображения." :
            "H.264 передаёт до 30 кадров/с. Авто подбирает битрейт по размеру кадра. Можно ограничить его вручную. Если кодек недоступен, программа выберет JPEG.");
        var rates = Row(quality);
        foreach (int value in new[] { -1, 4, 8, 16, 32, 48, 0 })
        {
            string label = value == -1 ? "Авто" : value == 0 ? "JPEG" : value + " Мбит/с";
            var option = AddButton(rates, label, () => { videoMbps = value; Switch(View.Video); SaveOptions(); },
                value == videoMbps);
            option.IsEnabled = modern || value <= 16;
            AutomationProperties.SetName(option, (value > 0 ? "H.264, " : "") + label +
                (value == videoMbps ? ", выбрано" : ""));
        }

        var virtualScreen = screens.FirstOrDefault(s => s.Ultax);
        var extension = Section("Виртуальный экран", displayLease != null ?
            "После показа виртуальный экран отключится. Перед остановкой переместите нужные окна на основной экран." :
            virtualScreen != null ? "Windows обнаружила экран ULTAX. Выберите его в списке источников." :
            adapterPresent ? "Для расширения рабочего стола добавьте экран ULTAX. Показ начнётся после подтверждения на втором ПК."
            : "Драйвер ULTAX не обнаружен. Для расширения рабочего стола нужен активный дополнительный монитор.");
        if (displayLease != null)
        {
            AddButton(Row(extension), "Отключить экран", CancelDisplay);
            RenderWindowReturn(displayLease);
        }
        else if (adapterPresent && virtualScreen == null)
        {
            var actions = Row(extension);
            AddButton(actions, "Добавить и показать", () => _ = AddDisplay(true), true).IsEnabled = link != null;
            AddButton(actions, "Только добавить", () => _ = AddDisplay(false)).IsEnabled = link != null;
        }
        var note = Text($"Активных экранов в Windows — {screens.Length}. " +
            (virtualScreen != null ? $"Монитор ULTAX — {virtualScreen.Width} × {virtualScreen.Height}." :
            "Тестовый сигнал не захватывает рабочий стол."));
        note.Margin = new(0,12,0,0);
        extension.Children.Add(note);
    }

    private void RenderLiveQuality(VideoRoute route, VideoLimit live)
    {
        var steps = new VideoQuality(route).Steps;
        if (steps.Length == 1) return;
        var card = Section("Предел на время показа",
            $"Авто — до {route.Width} × {route.Height}. При перегрузке качество может снизиться. Профиль сохранит исходный предел.");
        var row = Row(card);
        void Highlight()
        {
            for (int i = 0; i < row.Children.Count; ++i)
            {
                var button = (Button)row.Children[i];
                button.Style = (Style)FindResource(i == live.Step ? "Primary" : typeof(Button));
                AutomationProperties.SetName(button, $"Предел показа, {button.Content}" + (i == live.Step ? ", выбрано" : ""));
            }
        }
        for (int i = 0; i < steps.Length; ++i)
        {
            int index = i;
            string label = i == 0 ? "Авто" : $"{steps[i].Width} × {steps[i].Height}";
            var option = AddButton(row, label, () =>
            {
                if (live != liveLimit) return;
                live.Step = index;
                Highlight();
            }, i == live.Step);
            option.Padding = new(11, 6, 11, 6);
        }
        Highlight();
    }

    private void RenderVideoMetrics()
    {
        var panel = Section("Передача за последнюю секунду",
            !controller ? "Время обработки включает приём данных, декодирование и передачу кадра в окно просмотра." :
            "Время до подтверждения включает обработку кадра и обмен по сети. Вывод на панель монитора не учитывается.");
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new(0,15,0,0) };
        string[] captions = ["Кадров/с", "Поток, Мбит/с", controller ? "До подтверждения, мс" : "Обработка, мс"];
        metricLabels = new TextBlock[3];
        for (int i = 0; i < 3; ++i)
        {
            var cell = new StackPanel();
            cell.Children.Add(Text(captions[i]));
            var value = Text(metricValues[i], "Heading");
            value.Foreground = Paint.B("#72DCB6");
            value.Margin = new(0,4,0,0);
            cell.Children.Add(value);
            metricLabels[i] = value;
            grid.Children.Add(cell);
        }
        panel.Children.Add(grid);
    }

    private void AddDisplayChoice(Panel parent, Display display)
    {
        bool selected = chosenScreen == display;
        var stack = new StackPanel();
        var title = Text(DisplayCaption(display), "Title");
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.FontSize = 14;
        stack.Children.Add(title);
        var detail = Text(!display.Available ? "Захват недоступен" :
            display.Test ? "Без захвата экрана" : $"{display.Width} × {display.Height}");
        detail.Margin = new(0,5,0,0);
        stack.Children.Add(detail);
        var button = new Button { Content = stack, Width = 191, MinHeight = 80, Padding = new(12,8,12,8),
            HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new(0,0,10,5),
            ToolTip = DisplayCaption(display) + (display.Title.Length > 0 ? " · " + display.Title : ""), IsEnabled = display.Available };
        if (selected)
        {
            button.BorderBrush = title.Foreground = Paint.B("#F2C681");
            button.Background = Paint.B("#30291F");
        }
        AutomationProperties.SetName(button, title.Text + ", " + detail.Text + (selected ? ", выбрано" : ""));
        button.Click += (_,_) =>
        {
            chosenScreen = display;
            videoSource = VideoToken(display);
            videoNotice = display.Test ? "Цветовые полосы и движущаяся метка. Захват экрана отключён." : "";
            Switch(View.Video);
            SaveOptions();
        };
        parent.Children.Add(button);
    }

    private void PreviewVideo(int page)
    {
        controller = page != 19;
        peerName = controller ? "LAPTOP-B" : "DESKTOP-A";
        protocol = "TLS 1.3";
        link = new Link(controller, new DesktopInput()) { SupportsAdaptive = page != 24, SupportsParallelMedia = page != 24 };
        link.EnableVideo(true);
        videoSupported = true;
        screens = [new(1, 2560, 1440, 1, "DISPLAY1", "Основной монитор", "1"),
            new(2, 1920, 1080, 10, "DISPLAY2", "ULTAX Virtual Display", "2", 2560)];
        chosenScreen = screens[1];
        adapterPresent = true;
        if (page == 19) link.Receive(new(Op.VideoOffer, 1, 1920, 1080));
        if (page is 20 or 21 or 30) link.OfferVideo(1920, 1080);
        if (page == 30) displayLease = new([screens[0]]);
        if (page is >= 22 and < 30)
        {
            screens = [screens[0]];
            chosenScreen = Display.Pattern;
            if (page == 23) addingDisplay = new();
            if (page == 24) { videoMbps = 0; adapterPresent = false; }
            if (page == 25) quickSource = new(null);
            if (page == 26) waitingKeys = new();
            if (page is 27 or 28) recovery = new([screens[0] with { Width = 1920, Height = 1080 }]);
            if (page == 27) checking = new();
            if (page == 29) { quickSource = new(Display.Pattern); Switch(View.Home); return; }
        }
        if (page == 54)
        {
            chosenScreen = Display.Pattern;
            resolution = 2160;
        }
        if (page == 21)
        {
            link.Receive(new(Op.VideoAccept, 1, 1920, 1080));
            videoReady = true;
            activeFormat = new(link.Video with { Width = 1280, Height = 720 }, VideoMode.Hardware, VideoReason.Throughput);
            liveLimit = new();
            metricValues = ["29,6", "3,57", "12,6"];
        }
        currentVideo = link.Video;
        Switch(View.Video);
    }
}
