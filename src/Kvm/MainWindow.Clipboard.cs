using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Ultax;

internal static class NativeClip
{
    [DllImport("user32.dll")] internal static extern bool AddClipboardFormatListener(nint handle);
    [DllImport("user32.dll")] internal static extern bool RemoveClipboardFormatListener(nint handle);
    [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
    [DllImport("UltaxInput.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int UltaxReadText(nint handle, uint revision, [Out] char[] text, int capacity, out int length);
    [DllImport("UltaxInput.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int UltaxWriteText(nint handle, uint revision, string text, int length);

    internal static (int Result, string? Text) Read(nint handle, uint revision)
    {
        var buffer = new char[Link.ClipLimit + 1];
        try
        {
            int result = UltaxReadText(handle, revision, buffer, buffer.Length, out int length);
            return (result, result == 1 ? new string(buffer, 0, length) : null);
        }
        finally { Array.Clear(buffer); }
    }
}

public partial class MainWindow
{
    private bool listening;
    private uint observedSequence;
    private int copyJob;
    private string clipNote = "В этом сеансе передачи ещё не было.";
    private TextBlock? clipFeedback;

    private void StopSharing()
    {
        ++copyJob;
        if (listening) NativeClip.RemoveClipboardFormatListener(hwnd);
        listening = false;
        clipNote = "В этом сеансе передачи ещё не было.";
    }

    private void ConnectClipboard(Link session)
    {
        session.AccessChanged += () => Dispatcher.InvokeAsync(() =>
        {
            if (link != session) return;
            StopSharing();
            if (session.Access.Send)
            {
                listening = NativeClip.AddClipboardFormatListener(hwnd);
                observedSequence = NativeClip.GetClipboardSequenceNumber();
                if (!listening) clipNote = "Автоматическая отправка недоступна. Используйте кнопку отправки.";
            }
            UpdateSharingIndicator();
            if (current == View.Clipboard) Switch(View.Clipboard);
        });
        session.ClipStatus += text => Dispatcher.InvokeAsync(() =>
        {
            if (link == session) ClipNotice(text);
        });
        session.TextArrived += item => Dispatcher.InvokeAsync(() => _ = ApplyText(session, item));
    }

    private void UpdateSharingIndicator()
    {
        var mode = link?.Access ?? default;
        string label = (mode.Send, mode.Receive) switch
        {
            (true, true) => "Буфер ↔", (true, false) => "Буфер →", (false, true) => "Буфер ←",
            _ => mode.Local != Share.Off ? "Буфер · ожидание" : ""
        };
        ShareBadge.Content = label;
        ShareBadge.Visibility = label.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(ShareBadge, "Буфер обмена. " + ModeLabel(mode.Local));
    }

    private void ClipNotice(string note)
    {
        clipNote = note;
        if (clipFeedback != null) clipFeedback.Text = note;
    }

    private void LocalCopy(bool explicitSend)
    {
        var session = link;
        if (session == null || (!listening && !explicitSend)) return;
        var observed = session.Access;
        if (!observed.Send) return;
        uint seq = NativeClip.GetClipboardSequenceNumber();
        if (seq == 0 || (!explicitSend && seq == observedSequence)) return;
        observedSequence = seq;
        _ = ShareText(session, observed, seq, ++copyJob, explicitSend);
    }

    private async Task ShareText(Link session, ClipAccess access, uint sequence, int job, bool manual)
    {
        // Coalesce rapid copy notifications. Delayed clipboard rendering must not block input.
        if (!manual) await Task.Delay(60);
        for (int retry = 0; retry < 5; ++retry)
        {
            if (session != link || copyJob != job || session.Access != access || DesktopInput.UltaxDesktopReady() == 0) return;
            var result = await Task.Run(() => NativeClip.Read(hwnd, sequence));
            if (session != link || copyJob != job || session.Access != access) return;
            if (result.Result == -1) { await Task.Delay(40); continue; }
            if (result.Text is string value)
            {
                ClipNotice(session.OfferText(value, sequence, access)
                    ? "Передача текста на " + peerName + "…"
                    : "Текст изменился или превышает 64 КиБ. Передача отменена.");
            }
            else ClipNotice(result.Result switch
            {
                -3 => "Приложение ограничило обмен. Текст оставлен на этом ПК.",
                -4 => "Текст превышает 64 КиБ.",
                -5 => "В буфере нет поддерживаемого текста.",
                _ => "Не удалось получить актуальный текст."
            });
            return;
        }
        ClipNotice("Буфер занят. Повторите копирование.");
    }

    private async Task ApplyText(Link session, Delivery item)
    {
        int result = -1;
        for (int retry = 0; retry < 5; ++retry)
        {
            if (session != link) return;
            if (!session.CanApply(item) || DesktopInput.UltaxDesktopReady() == 0) { result = -2; break; }
            result = NativeClip.UltaxWriteText(hwnd, item.Revision, item.Text, item.Text.Length);
            if (result != -1) break;
            await Task.Delay(40);
        }
        if (session != link) return;
        if (result == 1) observedSequence = NativeClip.GetClipboardSequenceNumber();
        session.Acknowledge(item, result == 1);
        ClipNotice(result switch
        {
            1 => "Текст получен от " + peerName + ". Для вставки нажмите Ctrl + V.",
            -2 => "Буфер изменился или обмен остановлен. Приём отменён.",
            _ => "Windows не приняла текст. Повторите копирование."
        });
    }

    private static string ModeLabel(Share mode) => mode switch
    {
        Share.Send => "Отправка", Share.Receive => "Приём", Share.Both => "В обе стороны", _ => "Выкл."
    };

    private void RenderClipboard()
    {
        var session = link;
        var access = session?.Access ?? default;
        var mode = Section("Общий текстовый буфер", session == null
            ? "Подключите второй ПК. Затем на обоих компьютерах выберите разрешённое направление."
            : "Выберите разрешение для этого ПК. Новые копии текста будут передаваться автоматически, в том числе при локальном управлении.");
        var row = Row(mode);
        foreach (var value in new[] { Share.Off, Share.Send, Share.Receive, Share.Both })
        {
            var b = AddButton(row, ModeLabel(value), () => session?.SetAccess(value), value == access.Local);
            b.IsEnabled = session != null;
            AutomationProperties.SetName(b, ModeLabel(value) + (value == access.Local ? ", выбрано" : ""));
        }
        var direction = (access.Send, access.Receive) switch
        {
            (true, true) => "   ↔   ", (true, false) => "   →   ", (false, true) => "   ←   ", _ => "   ·   "
        };
        var route = Section(session == null ? "Нет соединения" : "Этот ПК" + direction + peerName,
            session == null ? "Обмен выключен. Разрешения действуют до разрыва соединения." :
            $"Разрешение второго ПК — {ModeLabel(access.Remote)}. Отправка {(access.Send ? "доступна" : "закрыта")}. Приём {(access.Receive ? "доступен" : "закрыт")}.");
        var actions = Row(route);
        if (session == null) AddButton(actions, "Подключить ПК", () => Switch(View.Connection), true);
        else
        {
            AddButton(actions, "Отправить текущий текст", () => LocalCopy(true), true).IsEnabled = access.Send;
            AddButton(actions, "Остановить обмен", () => session.SetAccess(Share.Off)).IsEnabled = access.Local != Share.Off;
        }
        clipFeedback = Text(clipNote);
        clipFeedback.Margin = new(0,12,0,0);
        AutomationProperties.SetLiveSetting(clipFeedback, AutomationLiveSetting.Polite);
        route.Children.Add(clipFeedback);
        Section("Что передаётся", "Только текст Unicode до 64 КиБ. Включение обмена не отправляет прежний буфер. Перед копированием паролей и других секретов выключите обмен. Файлы и изображения остаются на этом ПК.");
    }
}
