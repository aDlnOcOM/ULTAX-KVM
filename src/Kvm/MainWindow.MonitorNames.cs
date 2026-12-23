using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ultax;

public partial class MainWindow
{
    private string MonitorCaption(string code, long token) =>
        monitorNames.TryGetValue(token, out var name) ? $"{code} · {name}" : code;

    private string PanelCaption(DeskPanel panel) => MonitorCaption(panel.Label, panel.Screen.Token);

    private long VideoToken(Display display) => display.Test ? 0 : ScreenInventory.Token(book.LocalId, display.Path);
    private string DisplayCaption(Display display) => MonitorCaption(display.Label, VideoToken(display));

    private void RestoreVideoSource()
    {
        if (chosenScreen != null || videoSource == null) return;
        if (videoSource == 0) { chosenScreen = Display.Pattern; return; }
        var matches = screens.Where(s => s.Available && VideoToken(s) == videoSource).ToArray();
        if (matches.Length == 1) chosenScreen = matches[0];
        else videoNotice = "Сохранённый экран недоступен. Выберите источник заново.";
    }

    private Action RenderMonitorName(Panel card, DeskBoard board)
    {
        var row = Row(card);
        var title = Text("Имя экрана");
        title.Margin = new(0, 0, 14, 0);
        row.Children.Add(title);
        var field = Field(row, "Имя экрана", "", 246, Settings.MaxMonitorName);
        field.ToolTip = "Enter сохраняет имя. Пустое поле возвращает номер экрана.";
        var oldNames = Row(card);
        long selected = 0;

        void Restore()
        {
            selected = board.FocusPanel.Screen.Token;
            field.Text = monitorNames.GetValueOrDefault(selected, "");
            oldNames.Children.Clear();
            oldNames.Visibility = Visibility.Collapsed;
            if (field.Text.Length != 0) return;
            foreach (var (token, label) in monitorNames)
            {
                if (board.Model.Panels.Any(p => p.Screen.Token == token)) continue;
                oldNames.Visibility = Visibility.Visible;
                var old = AddButton(oldNames, $"Перенести имя «{label}»", () =>
                {
                    if (selected != board.FocusPanel.Screen.Token || !monitorNames.Remove(token)) return;
                    monitorNames[selected] = label;
                    Finish();
                });
                old.ToolTip = "Перенести только имя с отсутствующего экрана на выбранный. Карта и скорость не изменятся.";
            }
        }

        void Finish()
        {
            Restore();
            board.RefreshLabels();
            SaveOptions();
        }

        void Rename()
        {
            if (selected != board.FocusPanel.Screen.Token) return;
            string value = field.Text.Trim();
            if (value.Length == 0) monitorNames.Remove(selected);
            else if (Settings.ValidMonitorName(value)) monitorNames[selected] = value;
            else { Footer.Text = "Укажите имя в одну строку без управляющих знаков."; return; }
            Finish();
        }

        AddButton(row, "Сохранить имя", Rename);
        AddButton(row, "Сбросить имя", () => { field.Clear(); Rename(); });
        field.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Rename();
            else if (e.Key == Key.Escape) Restore();
            else return;
            e.Handled = true;
        };
        board.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F2) return;
            field.Focus();
            field.SelectAll();
            e.Handled = true;
        };
        Restore();
        return () => { if (board.FocusPanel.Screen.Token != selected) Restore(); };
    }
}
