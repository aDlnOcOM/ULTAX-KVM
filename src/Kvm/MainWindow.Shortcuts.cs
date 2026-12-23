using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ultax;

public partial class MainWindow
{
    private Action<ShortcutKey>? activeRecorder;
    private Action? stopRecorder;
    private KeyBindings? shortcutDraft;

    private bool ApplyBindings(KeyBindings value)
    {
        if (!value.Valid || !hotkeys.TrySet(value.Input, value.Show)) return false;
        if (link == null) hotkeys.Clear();
        else if (quickSource == null) hotkeys.ClearMode();
        bindings = value;
        return true;
    }

    private void RenderShortcutFields()
    {
        var panel = Section("Горячие клавиши",
            "Нажмите на назначение справа, затем нажмите клавишу или сочетание. Повторный щелчок отменит запись.");
        var table = new Grid { Margin = new(0,20,0,12) };
        table.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        table.ColumnDefinitions.Add(new() { Width = new(1.15, GridUnitType.Star) });
        panel.Children.Add(table);
        var feedback = Text("");
        feedback.Margin = new(0,10,0,0);
        feedback.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        void Notice(string message)
        {
            feedback.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            feedback.Text = message;
        }

        void Cell(FrameworkElement element, int row, int column)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            table.Children.Add(element);
        }
        table.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var title = Text("Действие");
        title.Margin = new(0,0,0,6);
        Cell(title, 0, 0);
        Cell(Text("Клавиша или сочетание"), 0, 1);

        var defaults = KeyBindings.Default;
        var initial = shortcutDraft ?? bindings;
        ShortcutKey[] values = [initial.Input, initial.Return, initial.Show];
        ShortcutKey[] original = [defaults.Input, defaults.Return, defaults.Show];
        string[] actions = ["Переключить управление", "Вернуть ввод на ПК A", "Начать или остановить показ"];
        var buttons = new Button[actions.Length];
        var resets = new Button[actions.Length];
        int listeningRow = -1;
        ForegroundKeys? special = null;
        KeyBindings Draft() => new(values[0], values[1], values[2]);

        void PaintRows()
        {
            for (int i = 0; i < buttons.Length; ++i)
            {
                bool listening = i == listeningRow;
                bool duplicate = values.Where((_, j) => j != i).Any(values[i].SameChord);
                var button = buttons[i];
                var label = (TextBlock)button.Content;
                label.Text = listening ? "Нажмите клавишу…" : values[i].Label;
                label.Foreground = Paint.B(listening ? "#F2C681" : duplicate ? "#FFB6AE" : "#F1F3F6");
                button.Background = Paint.B(listening ? "#30291F" : duplicate ? "#391E22" : "#101318");
                button.BorderBrush = Paint.B(listening ? "#F2C681" : duplicate ? "#EF8C83" : "#697484");
                button.ToolTip = listening ? "Отменить запись" : "Изменить назначение";
                AutomationProperties.SetName(button, actions[i] + ", " + label.Text + (duplicate ? ", совпадение" : ""));
                resets[i].IsEnabled = values[i] != original[i];
            }
        }

        void Stop()
        {
            if (listeningRow < 0) return;
            special?.Dispose();
            special = null;
            activeRecorder = null;
            stopRecorder = null;
            listeningRow = -1;
            PaintRows();
            DraftNotice();
        }

        void DraftNotice() => Notice(!Draft().Distinct ? "Назначения совпадают. Измените одну из выделенных строк." :
            Draft() != bindings ? "Нажмите «Сохранить», чтобы применить изменения." : "");

        void DraftChanged()
        {
            shortcutDraft = Draft() == bindings ? null : Draft();
            PaintRows();
            DraftNotice();
        }

        void Update(int row, ShortcutKey value)
        {
            Stop();
            values[row] = value;
            DraftChanged();
        }

        void Begin(int row)
        {
            bool cancel = row == listeningRow;
            Stop();
            if (cancel) return;
            buttons[row].Focus();
            listeningRow = row;
            PaintRows();
            bool sided = row == 1;
            void Capture(ShortcutKey value)
            {
                if (activeRecorder != Capture) return;
                if (!value.IsValid(!sided))
                {
                    Notice("Эту клавишу назначить нельзя. Нажмите другую клавишу.");
                    return;
                }
                Update(row, value);
            }
            bool SystemKey(int vk, bool down, bool alt)
            {
                // Intercept shell shortcuts only while explicitly recording.
                if (!buttons[row].IsKeyboardFocused || vk != 27 && !(vk == 9 && alt)) return false;
                if (down)
                {
                    var value = ShortcutKey.Current(vk, sided);
                    Dispatcher.InvokeAsync(() => Capture(value));
                }
                return true;
            }
            activeRecorder = Capture;
            stopRecorder = Stop;
            if (hwnd != 0)
            {
                special = new(hwnd, SystemKey);
                if (!special.Start()) Notice("Windows не разрешила запись системных сочетаний.");
            }
        }

        void AddAction(int i)
        {
            table.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var label = Text(actions[i], "Title");
            label.TextWrapping = TextWrapping.Wrap;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new(0,7,14,7);
            Cell(label, i + 1, 0);
            var right = new DockPanel { Margin = new(0,5,0,5) };
            Cell(right, i + 1, 1);
            var reset = resets[i] = new Button
            {
                Content = new System.Windows.Shapes.Path
                {
                    Style = (Style)FindResource("Icon"),
                    Data = System.Windows.Media.Geometry.Parse("M4,9 A8,8 0 1 1 5,17 M4,3 V9 H10")
                },
                Style = (Style)FindResource("Quiet"), Width = 38, Margin = new(6,0,0,0),
                ToolTip = "Сбросить до " + original[i].Label
            };
            DockPanel.SetDock(reset, Dock.Right);
            right.Children.Add(reset);
            AutomationProperties.SetName(reset, "Сбросить назначение «" + actions[i] + "» до " + original[i].Label);
            reset.Click += (_,_) => Update(i, original[i]);

            var button = buttons[i] = new Button
            {
                MinHeight = 42, Padding = new(6,8,6,8),
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center }
            };
            right.Children.Add(button);
            button.Click += (_,_) => Begin(i);
            button.LostKeyboardFocus += (_,_) => { if (listeningRow == i) Stop(); };
            button.Unloaded += (_,_) => { if (listeningRow == i) Stop(); };
            button.PreviewKeyDown += (_,e) =>
            {
                if (listeningRow != i) return;
                e.Handled = true;
                var key = e.Key == Key.System ? e.SystemKey : e.Key;
                if (e.IsRepeat || key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                    or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
                if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0)
                {
                    Notice("Сочетания с Win зарезервированы Windows.");
                    return;
                }
                activeRecorder?.Invoke(ShortcutKey.Current(KeyInterop.VirtualKeyFromKey(key), i == 1));
            };
        }

        for (int i = 0; i < actions.Length; ++i) AddAction(i);
        PaintRows();
        DraftNotice();
        panel.Children.Add(Text("Возврат различает левую и правую клавиши, например LAlt и RAlt. " +
            "Для переключения и показа подходят обе стороны. Одиночная клавиша заменяет её обычное действие."));
        var controls = Row(panel);
        AddButton(controls, "Сохранить", () =>
        {
            Stop();
            if (!Draft().Distinct) Notice("Назначьте разные клавиши для каждого действия.");
            else if (!ApplyBindings(Draft())) Notice("Windows не разрешила сочетание. Прежние назначения сохранены.");
            else
            {
                shortcutDraft = null;
                Switch(View.Options);
                SaveOptions();
            }
        }, true);
        AddButton(controls, "Сбросить всё", () =>
        {
            Stop();
            original.CopyTo(values, 0);
            DraftChanged();
        });
        AddButton(controls, "Отменить", () =>
        {
            Stop();
            shortcutDraft = null;
            Switch(View.Options);
        });
        panel.Children.Add(feedback);
    }
}
