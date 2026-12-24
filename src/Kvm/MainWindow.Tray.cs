using System.Diagnostics;
using System.IO;
using System.Windows;

namespace Ultax;

public partial class MainWindow
{
    private TrayIcon? tray;
    private bool quitting, explainedTray;
    private string? receivedFolder;
    private WindowState restoredState = WindowState.Normal;

    internal void StartTray()
    {
        tray = new TrayIcon(hwnd);
        if (!tray.Register()) Footer.Text = "Значок в трее недоступен. Для выхода откройте «Управление».";
        Application.Current.SessionEnding += EndSession;
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized) restoredState = WindowState;
            else if (minimizeToTray && IsVisible && !quitting) HideInTray();
        };
    }

    private void EndSession(object sender, SessionEndingCancelEventArgs args) => quitting = true;

    private void Quit()
    {
        if (installingUpdate) return;
        if (pendingUpdate != null)
        {
            _ = InstallUpdate(false);
            return;
        }
        quitting = true;
        Close();
    }

    internal void Reopen()
    {
        if (exiting || quitting) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = restoredState;
        Activate();
    }

    private bool HideInTray()
    {
        if (tray == null || !tray.Register())
        {
            Footer.Text = "Не удалось создать значок в трее. Для выхода откройте «Управление».";
            return false;
        }
        stopRecorder?.Invoke();
        Hide();
        if (!explainedTray)
        {
            explainedTray = true;
            tray.Notify("ULTAX KVM работает в фоне. Для выхода нажмите правой кнопкой на значок и выберите «Выйти».");
        }
        return true;
    }

    private bool TrayMessage(int message, nint w, nint l)
    {
        if (tray == null || exiting) return false;
        if (message == tray.Restart && message != 0)
        {
            if (!tray.Register() && !IsVisible) Reopen();
            return false;
        }
        if (message != TrayIcon.Callback || ((long)l >> 16 & 65535) != 1) return false;
        switch ((long)l & 65535)
        {
            case 0x400: // NIN_SELECT
            case 0x401: // NIN_KEYSELECT
            case 0x405: // NIN_BALLOONUSERCLICK
                Reopen();
                break;
            case 0x7B: // WM_CONTEXTMENU
                tray.Menu(w, TrayActions());
                break;
        }
        return true;
    }

    private bool Transferring => sendingDrag != null || receivingDrag != 0 || link?.Transferring == true ||
        fileJob != null || fileQueue.Count > 0;

    private void RefreshTray()
    {
        if (tray == null || exiting) return;
        string state = WaitingInBackground ? "Фоновый приём · " + LocalTarget :
            approval != null ? "Подтвердите подключение" :
            link == null ? connecting != null ? "Подключение" : "Нет подключения" :
            link.Active ? controller ? "Управление " + peerName : "Ввод от " + peerName : peerName;
        if (Transferring) state += " · передача данных";
        if (currentRoute.Local != AudioMode.Off) state += " · звук";
        if (link?.Video.Busy == true || DisplayPending) state += " · экран";
        if (!tray.Update("ULTAX KVM\n" + state + "\n" + ProfileName) && !IsVisible) Reopen();
    }

    private List<TrayIcon.Option> TrayActions()
    {
        var session = link;
        var items = new List<TrayIcon.Option>
        {
            new("Открыть", Reopen),
            new((session == null ? Environment.MachineName : peerName) + "  ·  " + ProfileName),
            new("")
        };
        void OpenView(View view) { Reopen(); Switch(view); }
        foreach (var (id, profile) in book.Items.OrderBy(p => p.Value.Label))
        {
            if (session != null && id == selectedId) continue;
            items.Add(new("Активировать · " + profile.Label, () => ActivateProfile(id)));
            if (connecting == null && !profile.Controller && profile.ProtectedPair != null)
                items.Add(new("Принимать в фоне · " + profile.Label, () => ActivateProfile(id, true)));
        }
        if (book.Items.Count != 0) items.Add(new(""));
        if (approval != null) items.Add(new("Подтвердить подключение…", () => OpenView(View.Connection)));
        if (session?.Video is { Busy: true, Accepted: false } && !controller)
            items.Add(new("Запрос показа…", () => OpenView(View.Video)));
        if (currentRoute.Local == AudioMode.Off && currentRoute.Peer != AudioMode.Off)
            items.Add(new("Запрос звука…", () => { OpenView(View.Sound); _ = LoadDevices(); }));
        if (Transferring) items.Add(new("Идёт передача данных", () => OpenView(View.Clipboard)));
        items.Add(new("Вернуть управление", control == null ? null : () => control?.Close()));
        items.Add(new("Остановить звук", currentRoute.Local == AudioMode.Off ? null : StopAudio));
        items.Add(new("Остановить показ", session?.Video.Busy == true ? StopVideo : DisplayPending ? StopTransition : null));
        items.Add(new("Карточки файлов", () =>
        {
            OpenView(View.Clipboard);
            Page.ScrollToEnd();
        }));
        items.Add(new("Последняя папка", receivedFolder == null ? null : OpenReceivedFolder));
        items.Add(new(WaitingInBackground ? "Остановить приём" : "Отключиться", connecting == null ? null : () =>
        {
            if (connecting != null && session == link) Cancel("Соединение закрыто.");
        }));
        items.Add(new(""));
        items.Add(new(pendingUpdate == null ? "Версия и обновления" : "Обновление готово", () => OpenView(View.Updates)));
        items.Add(new(pendingUpdate == null ? "Выйти" : "Выйти и обновить", Quit));
        return items;
    }

    private void OpenReceivedFolder()
    {
        if (receivedFolder == null) return;
        try
        {
            if (Directory.Exists(receivedFolder))
            {
                Process.Start(new ProcessStartInfo(receivedFolder) { UseShellExecute = true });
                return;
            }
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { }
        Reopen();
        Footer.Text = "Папка последней передачи недоступна.";
    }

    private void RenderTrayOptions()
    {
        var panel = Section("Работа в фоне", "Крестик и Alt + F4 скрывают окно. Подключение, звук и буфер обмена продолжают работать. Для выхода используйте меню значка в трее.");
        var row = Row(panel);
        AddButton(row, minimizeToTray ? "Сворачивать в трей  ·  Вкл" : "Сворачивать в трей  ·  Выкл", () =>
        {
            minimizeToTray = !minimizeToTray;
            Switch(View.Options);
            SaveOptions();
        }, minimizeToTray);
        AddButton(row, "Выйти из ULTAX KVM", Quit);
    }
}
