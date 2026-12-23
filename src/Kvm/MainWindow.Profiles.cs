using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Ultax;

public partial class MainWindow
{
    private Profiles book = new();
    private Guid selectedId;
    private bool paused, unreadable;
    private bool minimizeToTray;
    private Dictionary<long, string> monitorNames = [];
    private long? videoSource;
    private Share clipboardMode = Share.Both;
    private int inboxMiB = FileInbox.DefaultLimit;
    private bool matchPointer = true;
    private KeyBindings bindings = KeyBindings.Default;
    private int guardSize = 32, zoneFrom, zoneTo = 100;
    private string exclusions = "";
    private string Shortcut => bindings.Input.Label;
    private string ReturnLabel => bindings.Return.Label;
    private string ModeShortcut => bindings.Show.Label;
    private static string ProfilePath => Path.ChangeExtension(SettingsFile, ".json");
    private LocationProfile? Selected => book.Items.GetValueOrDefault(selectedId);
    private string ProfileName => Selected?.Label ?? "По умолчанию";
    private Settings Snapshot() => new(Speed: (int)Math.Round(speed * 100), Side: edge, Delay: edgeDelay,
        Guard: guardSize, From: zoneFrom, To: zoneTo, Exclusions: exclusions, Volume: volume, Resolution: resolution,
        VideoMbps: videoMbps, EdgeDisplay: edgePath, SecondDisplay: secondPath,
        Clipboard: clipboardMode, MatchPointer: matchPointer, Bindings: bindings, OutputId: pinnedOutput, Desk: savedDesk,
        InboxMiB: inboxMiB, PointerSpeeds: monitorSpeeds.Count == 0 ? null : new(monitorSpeeds),
        MonitorNames: monitorNames.Count == 0 ? null : new(monitorNames), VideoSource: videoSource,
        MinimizeToTray: minimizeToTray);

    private void LoadProfiles()
    {
        try
        {
            if (File.Exists(ProfilePath)) book = Profiles.Load(ProfilePath);
            else
            {
                var legacy = File.Exists(SettingsFile) ? SettingsFile : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AxisKVM", "settings.txt");
                if (File.Exists(legacy)) book.Defaults = Settings.Legacy(File.ReadAllLines(legacy));
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            unreadable = true;
            status = "Не удалось прочитать настройки. Файл оставлен без изменений.";
        }
        SelectProfile(book.LastId);
    }

    private void SelectProfile(Guid id)
    {
        stopRecorder?.Invoke();
        shortcutDraft = null;
        selectedId = book.Items.ContainsKey(id) ? id : Guid.Empty;
        var item = Selected;
        destination = item?.Address ?? "";
        int index = item?.InterfaceIndex(addresses) ?? -1;
        selectedIp = index >= 0 ? index : 0;
        if (item is { LocalAddress.Length: > 0 } && index < 0)
            status = "Сетевой адрес профиля недоступен. Проверьте выбранный интерфейс.";
        var opt = item?.Options ?? book.Defaults;
        minimizeToTray = opt.MinimizeToTray;
        monitorNames = opt.MonitorNames == null ? [] : new(opt.MonitorNames);
        videoSource = opt.VideoSource;
        chosenScreen = null;
        videoNotice = "";
        deskSelection = 0;
        pinnedOutput = opt.OutputId;
        device = SoundDevice.Resolve(devices, pinnedOutput);
        deviceNotice = "";
        bindings = opt.Shortcuts;
        speed = opt.Speed / 100.0;
        monitorSpeeds = opt.PointerSpeeds == null ? [] : new(opt.PointerSpeeds);
        edge = opt.Side;
        edgePath = opt.EdgeDisplay;
        secondPath = opt.SecondDisplay;
        savedDesk = opt.Desk;
        deskDraft = null;
        pendingDesk = null;
        legacyEditor = false;
        ReloadEdgeMap();
        edgeDelay = opt.Delay;
        clipboardMode = opt.Clipboard;
        inboxMiB = opt.InboxMiB;
        matchPointer = opt.MatchPointer;
        guardSize = opt.Guard;
        zoneFrom = opt.From;
        zoneTo = opt.To;
        exclusions = opt.Exclusions;
        volume = opt.Volume;
        resolution = opt.Resolution;
        videoMbps = opt.VideoMbps;
        paused = false;
    }

    private bool Persist()
    {
        if (unreadable || previewOnly) return false;
        try { book.Save(ProfilePath); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { return false; }
    }

    private void SaveOptions()
    {
        var options = Snapshot();
        if (selectedId == Guid.Empty) book.Defaults = options;
        else book.Items[selectedId] = book.Items[selectedId] with { Options = options };
        Footer.Text = Persist() ? "Настройки сохранены · " + ProfileName : "Настройки действуют только до выхода.";
    }

    private static TextBox Field(Panel row, string title, string value, int width, int length)
    {
        var box = new TextBox { Tag = title, Text = value, Width = width, MaxLength = length,
            Margin = new(0,0,12,0), ToolTip = title };
        row.SizeChanged += (_, e) => box.MaxWidth = Math.Max(50, e.NewSize.Width - 12);
        AutomationProperties.SetName(box, title);
        row.Children.Add(box);
        return box;
    }

    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint handle, out uint process);
    private bool BlockedByApp()
    {
        if (exclusions.Length == 0) return false;
        try
        {
            if (GetWindowThreadProcessId(DesktopInput.GetForegroundWindow(), out uint owner) == 0) return true;
            using var process = Process.GetProcessById((int)owner);
            return Settings.Excludes(exclusions, process.ProcessName + ".exe");
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return true; }
    }

    private void RenderEdgeRules()
    {
        var area = Section("Активный участок края",
            "Укажите начало и конец в процентах. Отсчёт идёт сверху или слева. Ширина защищённых углов задана в пикселях.");
        var row = Row(area);
        row.Children.Add(Text("От  "));
        var from = Field(row, "Начало, %", zoneFrom.ToString(), 77, 3);
        row.Children.Add(Text("до  "));
        var to = Field(row, "Конец, %", zoneTo.ToString(), 77, 3);
        row.Children.Add(Text("%       Углы  "));
        var guard = Field(row, "Защита углов", guardSize.ToString(), 77, 3);
        row.Children.Add(Text("пкс      "));
        AddButton(row, "Применить", () =>
        {
            if (!int.TryParse(from.Text, out int start) || !int.TryParse(to.Text, out int end) ||
                !int.TryParse(guard.Text, out int protect) || !Crossing.ValidZone(protect, start, end))
            {
                Footer.Text = "Задайте участок от 0 до 100 % шириной от 5 %. Защита углов — от 0 до 128 пкс.";
                return;
            }
            (zoneFrom, zoneTo, guardSize) = (start, end, protect);
            RefreshEdgeTimer();
            Switch(View.Edges);
            SaveOptions();
        }, true);
        var apps = Section("Исключения для программ", "Отключите переход с этого ПК при активном окне программы. Перечислите имена файлов через запятую. Горячая клавиша останется доступной.");
        var appsRow = Row(apps);
        var field = Field(appsRow, "Например, game.exe, player.exe", exclusions, 355, 512);
        AddButton(appsRow, "Сохранить", () =>
        {
            if (!Settings.ValidExclusions(field.Text))
            {
                Footer.Text = "Введите имена файлов с расширением .exe без пути или оставьте поле пустым.";
                return;
            }
            exclusions = field.Text.Trim();
            RefreshEdgeTimer();
            SaveOptions();
        });
    }
}
