using System.Runtime.InteropServices;
using System.IO;
using System.Text;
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
    [DllImport("UltaxInput.dll")]
    private static extern int UltaxReadBinary(nint handle, uint revision, [Out] byte[]? dest,
        int capacity, out int kind, out int length);
    [DllImport("UltaxInput.dll")]
    internal static extern int UltaxWriteBinary(nint handle, uint revision, int kind, byte[] data, int count);

    internal static (int Result, int Kind, byte[]? Data) Binary(nint handle, uint revision)
    {
        int status = UltaxReadBinary(handle, revision, null, 0, out int kind, out int length);
        if (status != 1 || length is < 1 or > Link.BinaryLimit) return (status,0,null);
        byte[] bytes = new byte[length];
        status = UltaxReadBinary(handle, revision, bytes, length, out int actual, out int copied);
        if (status != 1 || actual != kind || copied != length) return (status == 1 ? -2 : status,0,null);
        return (1, kind, bytes);
    }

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
    private const int ClipboardAttempts = 16;
    private bool listening;
    private ClipAccess? watching;
    private uint observedSequence;
    private int copyJob;
    private CancellationTokenSource? sharing;
    private string clipNote = "В этом сеансе передачи ещё не было.";
    private TextBlock? clipFeedback;

    private void StopSharing()
    {
        ++copyJob;
        sharing?.Cancel();
        sharing?.Dispose();
        sharing = null;
        CancelDrag();
        if (listening) NativeClip.RemoveClipboardFormatListener(hwnd);
        listening = false;
        watching = null;
        clipNote = "В этом сеансе передачи ещё не было.";
    }

    private void ConnectClipboard(Link session)
    {
        session.AccessChanged += () =>
        {
            // Capture the baseline when sharing becomes effective, not after a
            // possibly busy dispatcher has processed the first local copy.
            var access = session.Access;
            uint baseline = access.Send ? NativeClip.GetClipboardSequenceNumber() : 0;
            Dispatcher.InvokeAsync(() =>
            {
                if (link != session || session.Access != access) return;
                StopSharing();
                sharing = new();
                if (access.Send)
                {
                    watching = access;
                    observedSequence = baseline;
                    listening = NativeClip.AddClipboardFormatListener(hwnd);
                    if (!listening) clipNote = "Уведомления Windows недоступны. Программа проверяет новые копии по таймеру.";
                    LocalCopy(false);
                }
                UpdateSharingIndicator();
                if (session.SupportsFiles) RefreshEdgeTimer();
                if (current == View.Clipboard) Switch(View.Clipboard);
            });
        };
        session.ClipStatus += text => Dispatcher.InvokeAsync(() =>
        {
            if (link == session) ClipNotice(text);
        });
        session.TextArrived += item => Dispatcher.InvokeAsync(() =>
        {
            if (session != link || sharing == null) return;
            _ = item.Kind == Op.ClipOffer ? ApplyText(session, item) : ApplyBinary(session, item, sharing.Token);
        });
        ConnectDrag(session);
        session.SetAccess(clipboardMode);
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
        if (session == null || watching == null && !explicitSend) return;
        var observed = session.Access;
        if (!observed.Send || !explicitSend && watching != observed) return;
        uint seq = NativeClip.GetClipboardSequenceNumber();
        if (seq == 0 || (!explicitSend && seq == observedSequence)) return;
        observedSequence = seq;
        _ = ShareCopy(session, observed, seq, ++copyJob, explicitSend);
    }

    private async Task ShareCopy(Link session, ClipAccess access, uint sequence, int job, bool manual)
    {
        // Coalesce rapid copy notifications. Delayed clipboard rendering must not block input.
        if (!manual) await Task.Delay(10);
        for (int retry = 0; retry < ClipboardAttempts; ++retry)
        {
            if (session != link || copyJob != job || session.Access != access || DesktopInput.UltaxDesktopReady() == 0) return;
            if (session.SupportsV8 && sharing != null)
            {
                var token = sharing.Token;
                var binary = await Task.Run(() => NativeClip.Binary(hwnd, sequence));
                if (session != link || job != copyJob || token.IsCancellationRequested) return;
                if (binary.Result == -1) { await Task.Delay(60); continue; }
                if (binary.Result == -2) { LocalCopy(false); return; }
                if (binary.Result == -4) { ClipNotice("Ограничение — 32 файла и 32 МиБ на передачу."); return; }
                if (binary.Data is { } bytes)
                {
                    try
                    {
                        var kind = binary.Kind == 2 ? Op.ClipFiles : Op.ClipImage;
                        byte[] payload = binary.Kind switch
                        {
                            1 => bytes,
                            2 => await Task.Run(() => ClipboardFiles.Pack(
                                Encoding.Unicode.GetString(bytes).Split('\0', StringSplitOptions.RemoveEmptyEntries), token), token),
                            _ => await Task.Run(() => ClipboardFiles.FromPng(bytes), token)
                        };
                        if (session != link || job != copyJob || token.IsCancellationRequested) return;
                        ClipNotice(session.Offer(kind, payload, sequence, access) != 0
                            ? "Передача на " + peerName + "…" : "Копия изменилась или обмен занят.");
                    }
                    catch (Exception e) when (TransferError(e))
                    {
                        if (session == link && job == copyJob) ClipNotice("Не удалось прочитать копию. Проверьте тип и размер файлов.");
                    }
                    return;
                }
            }
            var result = await Task.Run(() => NativeClip.Read(hwnd, sequence));
            if (session != link || copyJob != job || session.Access != access) return;
            if (result.Result == -1) { await Task.Delay(60); continue; }
            if (result.Result == -2) { LocalCopy(false); return; }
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
                -5 => session.SupportsV8 ? "Формат копии не поддерживается." : "Для файлов и изображений обновите оба ПК до 0.1.2.",
                _ => "Не удалось получить актуальный текст."
            });
            return;
        }
        ClipNotice("Буфер занят. Повторите копирование.");
    }

    private async Task ApplyText(Link session, Delivery item)
    {
        int result = -1;
        for (int retry = 0; retry < ClipboardAttempts; ++retry)
        {
            if (session != link) return;
            if (!session.CanApply(item) || DesktopInput.UltaxDesktopReady() == 0) { result = -2; break; }
            result = NativeClip.UltaxWriteText(hwnd, item.Revision, item.Text, item.Text.Length);
            if (result != -1) break;
            await Task.Delay(60);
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

    private static bool TransferError(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or FormatException or OperationCanceledException or COMException
        or InvalidOperationException;

    private async Task ApplyBinary(Link session, Delivery item, CancellationToken token)
    {
        var data = item.Data!;
        string[]? files = null;
        bool applied = false;
        try
        {
            if (link != session || !session.CanApply(item) || DesktopInput.UltaxDesktopReady() == 0) return;
            if (item.Kind == Op.ClipImage)
            {
                if (!ClipboardFiles.ValidImage(data)) throw new InvalidDataException();
            }
            else
            {
                var payload = item.Kind == Op.ClipDrag ? DragPacket.Files(data) : data;
                files = await Task.Run(() => ClipboardFiles.Stage(payload, token), token);
                if (link != session || token.IsCancellationRequested || !session.CanApply(item)) return;
                if (item.Kind == Op.ClipDrag)
                {
                    applied = ReceiveDrag(session, item, files);
                    return;
                }
                data = Encoding.Unicode.GetBytes(string.Join('\0', files) + "\0\0");
            }
            for (int retry = 0; retry < ClipboardAttempts; ++retry)
            {
                if (session != link || token.IsCancellationRequested || !session.CanApply(item) ||
                    DesktopInput.UltaxDesktopReady() == 0) return;
                int status = NativeClip.UltaxWriteBinary(hwnd, item.Revision, files == null ? 1 : 2, data, data.Length);
                if (status == -1) { await Task.Delay(60, token); continue; }
                if (status != 1) break;
                observedSequence = NativeClip.GetClipboardSequenceNumber();
                applied = true;
                ClipNotice((files == null ? "Изображение получено." : "Файлы получены.") + " Нажмите Ctrl + V.");
                break;
            }
        }
        catch (Exception e) when (TransferError(e)) { }
        finally
        {
            Array.Clear(item.Data!);
            session.Acknowledge(item, applied);
            if (applied && files is { Length: > 0 }) receivedFolder = Path.GetDirectoryName(files[0]);
            if (!applied && files != null) ClipboardFiles.Discard(files);
            if (!applied && link == session && !token.IsCancellationRequested) ClipNotice("Передача отменена.");
        }
    }

    private void SetClipboardMode(Share mode)
    {
        clipboardMode = mode;
        link?.SetAccess(mode);
        SaveOptions();
        if (link == null) Switch(View.Clipboard);
    }

    private static string ModeLabel(Share mode) => mode switch
    {
        Share.Send => "Отправка", Share.Receive => "Приём", Share.Both => "В обе стороны", _ => "Выкл."
    };

    private void RenderClipboard()
    {
        var session = link;
        var access = session?.Access ?? default;
        var mode = Section("Общий буфер обмена", "Обмен включён по умолчанию. После подтверждения подключения передаются только новые копии. Направление сохраняется в профиле.");
        var row = Row(mode);
        foreach (var value in new[] { Share.Off, Share.Send, Share.Receive, Share.Both })
        {
            var b = AddButton(row, ModeLabel(value), () => SetClipboardMode(value), value == clipboardMode);
            AutomationProperties.SetName(b, ModeLabel(value) + (value == clipboardMode ? ", выбрано" : ""));
        }
        var direction = (access.Send, access.Receive) switch
        {
            (true, true) => "   ↔   ", (true, false) => "   →   ", (false, true) => "   ←   ", _ => "   ·   "
        };
        var route = Section(session == null ? "Нет соединения" : "Этот ПК" + direction + peerName,
            session == null ? "Подключите ПК, чтобы начать обмен." :
            $"Разрешение второго ПК — {ModeLabel(access.Remote)}. Отправка {(access.Send ? "доступна" : "закрыта")}. Приём {(access.Receive ? "доступен" : "закрыт")}.");
        var actions = Row(route);
        if (session == null) AddButton(actions, "Подключить ПК", () => Switch(View.Connection), true);
        else
        {
            AddButton(actions, "Отправить текущую копию", () => LocalCopy(true), true).IsEnabled = access.Send;
            AddButton(actions, "Остановить обмен", () => SetClipboardMode(Share.Off)).IsEnabled = access.Local != Share.Off;
        }
        clipFeedback = Text(clipNote);
        clipFeedback.Margin = new(0,12,0,0);
        AutomationProperties.SetLiveSetting(clipFeedback, AutomationLiveSetting.Polite);
        route.Children.Add(clipFeedback);
        Section("Обычное копирование · Ctrl + C", session?.SupportsV8 == false ? "Второй ПК поддерживает только текст. Обновите оба ПК." :
            "Текст и веб-ссылки до 64 КиБ, изображения и до 32 локальных файлов. Предел буфера — 32 МиБ. Для крупных файлов используйте стык экранов. Перед копированием секретов выключите обмен.");
        if (session == null || session.SupportsFiles) RenderFiles();
        else
        {
            Section("Перетаскивание · прежняя версия", "Для карточек файлов обновите оба ПК. С прежней версией удерживайте кнопку до появления указателя на другом ПК. Отпустите её над окном приложения.");
            RenderInbox();
        }
    }
}
