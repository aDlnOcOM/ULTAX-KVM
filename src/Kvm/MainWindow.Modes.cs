using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Ultax;

public partial class MainWindow
{
    // Only the chord belongs to a profile. A source belongs to one connection.
    private QuickSource? quickSource;
    private CancellationTokenSource? waitingKeys, checking;
    private VirtualDisplay? recovery;
    private bool CheckingLayout => recovery != null;

    private void UnbindMode()
    {
        waitingKeys?.Cancel();
        waitingKeys = null;
        quickSource = null;
        hotkeys.ClearMode();
    }

    private void BindMode(QuickSource source)
    {
        if (link is not { Controller: true } || !videoSupported || DisplayPending || link.Video.Busy) return;
        LoadScreens();
        if (!source.Available(screens, adapterPresent))
            videoNotice = "Источник недоступен. Обновите список экранов.";
        else if (!hotkeys.TrySet(bindings.Input, bindings.Show))
            videoNotice = "Сочетание занято. Откройте «Управление» и выберите другую клавишу.";
        else
        {
            quickSource = source;
            videoNotice = $"Для показа нажмите {ModeShortcut}. Источник — {source.Label}.";
        }
        Switch(View.Video);
    }

    private void StopTransition()
    {
        if (waitingKeys != null) waitingKeys.Cancel();
        else if (recovery != null)
        {
            if (checking == null) _ = CheckLayout(recovery);
            Switch(View.Video);
        }
        else if (displayLease != null || addingDisplay != null) CancelDisplay();
    }

    private async Task ToggleMode(Func<bool> released)
    {
        var session = link;
        var source = quickSource;
        if (session is not { Controller: true } || source == null || !videoSupported) return;
        if (session.Video.Busy) { StopVideo(); return; }
        if (DisplayPending) { StopTransition(); return; }
        if (starting || currentVideo.Busy || sourceCheck != null) return;

        // A normal screen or test pattern does not change desktop geometry.
        // Keep the existing foreground input surface and its held keys.
        if (session.SupportsParallelMedia && source.Screen != null)
        {
            chosenScreen = source.Screen;
            BeginVideo();
            return;
        }

        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        waitingKeys = wait;
        RefreshEdgeTimer();
        // Closing the foreground input window queues Release before VideoOffer.
        control?.Close();
        Switch(View.Video);
        try { await QuickSource.WaitForRelease(released, wait.Token); }
        catch (OperationCanceledException) { }
        if (waitingKeys != wait || link != session) return;
        waitingKeys = null;
        if (wait.IsCancellationRequested || session.Video.Busy || control != null || session.Active)
        {
            videoNotice = "Переход отменён. Для новой попытки нажмите сочетание и отпустите все клавиши и кнопки мыши.";
            RefreshEdgeTimer();
            Switch(View.Video);
            return;
        }

        LoadScreens();
        if (quickSource != source || !source.Available(screens, adapterPresent))
        {
            UnbindMode();
            videoNotice = "Источник изменился. Назначьте клавишу показа заново.";
            Switch(View.Video);
        }
        else if (source.Screen == null) await AddDisplay(true);
        else
        {
            chosenScreen = source.Screen;
            BeginVideo();
        }
        RefreshEdgeTimer();
    }

    private async Task CheckLayout(VirtualDisplay plan, bool acceptCurrent = false)
    {
        if (checking != null || link == null) return;
        using var operation = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        recovery = plan;
        checking = operation;
        RefreshEdgeTimer();
        UpdateVideoBadge();
        if (current is View.Video or View.Home or View.Connection or View.Edges) Switch(current);
        bool restored = false;
        try
        {
            var expected = acceptCurrent ? new VirtualDisplay(screens) : plan;
            // DeviceIoControl can still be in progress after a canceled attach.
            await plan.Detached.WaitAsync(operation.Token);
            await expected.WaitForRecovery(VideoDevice.List, operation.Token);
            if (checking != operation) return;
            LoadScreens();
            restored = expected.Restored(screens);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or DllNotFoundException or EntryPointNotFoundException) { }
        if (checking != operation) return;
        checking = null;
        if (restored)
        {
            recovery = null;
            if (acceptCurrent || quickSource != null && !quickSource.Available(screens, adapterPresent)) UnbindMode();
            videoNotice += acceptCurrent ? " Принято новое расположение экранов." : " Расположение экранов восстановлено.";
        }
        else LoadScreens();
        ReloadEdgeMap();
        RefreshEdgeTimer();
        UpdateVideoBadge();
        if (current is View.Video or View.Home or View.Connection or View.Edges) Switch(current);
    }

    private bool RenderTransition()
    {
        if (waitingKeys != null)
        {
            var wait = Section("Отпустите клавиши и кнопки мыши",
                "Ввод уже на этом ПК. Через две секунды программа отменит переход, если вы удерживаете клавишу или кнопку.");
            AddButton(Row(wait), "Отменить", StopTransition);
            return true;
        }
        if (recovery == null) return false;
        if (checking != null)
        {
            Section("Возврат к KVM", "Проверяем основной монитор, разрешение и расположение экранов. Ввод остаётся на этом ПК.");
            return true;
        }
        var review = Section("Проверьте расположение экранов",
            "Windows не подтвердила прежнее расположение. Передача ввода приостановлена. " +
            "Восстановите расположение в настройках Windows или подтвердите новое.");
        void ShowLayout(string caption, IReadOnlyList<Display> list)
        {
            var title = Text(caption);
            title.Foreground = Paint.B("#F2C681");
            title.Margin = new(0,15,0,5);
            review.Children.Add(title);
            if (list.Count == 0) review.Children.Add(Text("Нет данных об экранах."));
            foreach (var screen in list)
                review.Children.Add(Text($"{screen.Label}     ·     {screen.Width} × {screen.Height}     ·     X {screen.X}   Y {screen.Y}"));
        }
        ShowLayout("До подключения", recovery.Initial);
        ShowLayout("Сейчас", screens);
        var buttons = Row(review);
        var plan = recovery;
        AddButton(buttons, "Проверить снова", () => _ = CheckLayout(plan), true);
        AddButton(buttons, "Принять расположение", () => _ = CheckLayout(plan, true))
            .IsEnabled = plan.Detached.IsCompletedSuccessfully && new VirtualDisplay(screens).Available;
        return true;
    }

    private void RenderWindowReturn(VirtualDisplay plan)
    {
        var panel = Section("Возврат окон", "Перенесите обычные окна с экрана ULTAX на основной монитор. " +
            "Свёрнутые, развёрнутые и частично видимые на другом экране окна перенесите вручную.");
        var result = Text("");
        AddButton(Row(panel), "Вернуть окна", () =>
        {
            if (displayLease != plan || link == null || !link.Controller) return;
            LoadScreens();
            int requests = WindowRecovery.Request(plan, screens);
            result.Margin = new(0,10,0,0);
            result.Text = requests switch
            {
                < 0 => "Проверьте расположение экранов. Перенесите окна вручную.",
                0 => "Подходящих окон нет. Проверьте экран перед отключением.",
                _ => $"Запрошен перенос окон — {requests}. Проверьте результат перед отключением."
            };
        });
        panel.Children.Add(result);
    }

    private void RenderQuickMode()
    {
        var panel = Section("Быстрое переключение", quickSource == null
            ? $"Назначьте источник для {ModeShortcut} до конца сеанса. Второе нажатие завершит показ."
            : $"{ModeShortcut} запрашивает и завершает показ. Подтверждайте каждый запрос на втором ПК.");
        if (quickSource != null)
        {
            var label = Text("Источник по клавише    ·    " + quickSource.Label + "    ·    до отключения ПК");
            label.Foreground = Paint.B("#72DCB6");
            label.Margin = new(0,10,0,0);
            panel.Children.Add(label);
        }
        var actions = new WrapPanel { Margin = new(0,14,0,0) };
        panel.Children.Add(actions);
        var selected = chosenScreen;
        AddButton(actions, "Назначить источник", () =>
        {
            if (selected != null) BindMode(new(selected));
        }).IsEnabled = selected?.Available == true && selected != quickSource?.Screen;
        if (adapterPresent && new VirtualDisplay(screens).Available)
            AddButton(actions, "Новый экран ULTAX", () => BindMode(new(null)))
                .IsEnabled = quickSource is not { Screen: null };
        if (quickSource != null)
            AddButton(actions, "Снять", () =>
            {
                UnbindMode();
                videoNotice = "Клавиша показа отключена.";
                Switch(View.Video);
            });
    }
}
