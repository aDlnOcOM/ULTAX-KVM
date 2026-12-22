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
    private Guid selectedId, priorId;
    private bool paused, unreadable;
    private int guardSize = 32, zoneFrom, zoneTo = 100, modifiers = 3;
    private string exclusions = "";
    private string Shortcut => Chord(modifiers) + " + F" + key;
    private int modeKey;
    private int ModeKey => Settings.ResolveModeKey(key, modeKey);
    private string ModeShortcut => Chord(modifiers) + " + F" + ModeKey;
    private static string Chord(int mask) => mask switch { 6 => "Ctrl + Shift", 5 => "Alt + Shift", _ => "Ctrl + Alt" };
    private static string ProfilePath => Path.ChangeExtension(SettingsFile, ".json");
    private string ProfileName => book.Devices.GetValueOrDefault(selectedId)?.Label ?? "По умолчанию";
    private Settings Snapshot() => new(key, (int)Math.Round(speed * 100), edge, edgeDelay,
        guardSize, zoneFrom, zoneTo, modifiers, exclusions, volume, resolution, videoMbps, modeKey, edgePath, secondPath);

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
        SelectProfile(Guid.Empty);
    }

    private void SelectProfile(Guid id)
    {
        if (!book.Devices.ContainsKey(id)) id = Guid.Empty;
        selectedId = id;
        var opt = book.Devices.GetValueOrDefault(id)?.Options ?? book.Defaults;
        key = opt.Key;
        modeKey = opt.ModeKey;
        speed = opt.Speed / 100.0;
        edge = opt.Side;
        edgePath = opt.EdgeDisplay;
        secondPath = opt.SecondDisplay;
        ReloadEdgeMap();
        edgeDelay = opt.Delay;
        guardSize = opt.Guard;
        zoneFrom = opt.From;
        zoneTo = opt.To;
        modifiers = opt.Modifiers;
        exclusions = opt.Exclusions;
        volume = opt.Volume;
        resolution = opt.Resolution;
        videoMbps = opt.VideoMbps;
        paused = false;
    }

    private bool Persist()
    {
        if (unreadable) return false;
        try { book.Save(ProfilePath); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
    }

    private void SaveOptions()
    {
        var options = Snapshot();
        if (selectedId == Guid.Empty) book.Defaults = options;
        else book.Devices[selectedId] = book.Devices[selectedId] with { Options = options };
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

    private void RenderProfiles()
    {
        var active = book.Devices.GetValueOrDefault(selectedId);
        var panel = Section("Текущий профиль  ·  " + ProfileName,
            $"{Shortcut}    ·    Мышь {Math.Round(speed * 100)} %    ·    Переход {SideLabel(edge).ToLowerInvariant()}    ·    {edgeDelay} мс");
        if (active != null)
        {
            var edit = Row(panel);
            var alias = Field(edit, "Имя профиля", active.Label, 240, 48);
            AddButton(edit, "Переименовать", () =>
            {
                var value = alias.Text.Trim();
                if (value.Length is < 1 or > 48 || value.Any(char.IsControl))
                {
                    Footer.Text = "Введите имя профиля от 1 до 48 символов.";
                    return;
                }
                book.Devices[selectedId] = active with { Label = value };
                Switch(View.Profiles);
                SaveOptions();
            });
        }
        var options = Row(panel);
        AddButton(options, "Экраны", () => Switch(View.Edges), true);
        AddButton(options, "Управление", () => Switch(View.Options));
        if (active != null && link == null)
        {
            AddButton(options, "По умолчанию", () => { SelectProfile(Guid.Empty); Switch(View.Profiles); });
            AddButton(options, "Удалить", () =>
            {
                if (MessageBox.Show(this, "Удалить профиль «" + active.Label + "»?", "ULTAX KVM",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                book.Devices.Remove(selectedId);
                SelectProfile(Guid.Empty);
                Switch(View.Profiles);
                Footer.Text = Persist() ? "Профиль удалён." : "Изменения действуют только до выхода.";
            });
        }
        if (book.Devices.Count == 0)
        {
            var help = Section("Пока нет устройств",
                "После первого подтверждённого подключения появится профиль второго ПК. Для новых устройств используются настройки по умолчанию.");
            AddButton(Row(help), "Подключить ПК", () => Switch(View.Connection));
        }
        foreach (var (id, item) in book.Devices.OrderByDescending(pair => pair.Key == selectedId)
            .ThenBy(pair => pair.Value.Label))
        {
            var saved = Section(item.Label + (id == selectedId ? "   ·   Выбран" : ""),
                item.Host + "    ·    " + item.Address + "    ·    " + SideLabel(item.Options.Side) + "    ·    " +
                Chord(item.Options.Modifiers) + " + F" + item.Options.Key);
            if (connecting != null) continue;
            var actions = Row(saved);
            if (id != selectedId)
                AddButton(actions, "Выбрать профиль", () => { SelectProfile(id); Switch(View.Profiles); });
            AddButton(actions, "Использовать адрес", () => { destination = item.Address; Switch(View.Connection); });
        }
        Section("Сохранение на этом ПК",
            "Для каждого устройства хранятся имя, последний адрес, скорость мыши, сочетания клавиш, монитор и правила перехода. Подключение и обмен текстом требуют нового разрешения.");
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

    private void SetShortcut(int mask, int function, int? show = null)
    {
        int choice = show ?? modeKey;
        if (choice == function)
        {
            Footer.Text = "Клавиша занята показом. Выберите «Авто» в настройках показа.";
            return;
        }
        if (link != null && !hotkeys.TrySet(mask, function,
            quickSource == null ? 0 : Settings.ResolveModeKey(function, choice)))
        {
            Footer.Text = "Сочетание занято. Прежние настройки сохранены.";
            return;
        }
        (modifiers, key, modeKey) = (mask, function, choice);
        Switch(View.Options);
        if (show == null) selectedOption?.Focus();
        SaveOptions();
    }
}
