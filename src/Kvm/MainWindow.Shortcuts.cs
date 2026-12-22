using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ultax;

public partial class MainWindow
{
    private Action<ShortcutKey>? activeRecorder;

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
            "Выберите поле и нажмите клавишу или сочетание. Для перехода к следующему полю нажмите Tab.");
        var draft = bindings;
        var feedback = Text("");
        feedback.Margin = new(0,12,0,0);
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);

        TextBox Record(string title, ShortcutKey currentKey, bool sided, Action<ShortcutKey> save)
        {
            var row = Row(panel);
            var label = Text(title, "Title");
            label.Width = 228;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new(0,6,0,6);
            row.Children.Add(label);
            var box = Field(row, title, currentKey.Label, 322, 96);
            box.IsReadOnly = true;
            box.IsUndoEnabled = false;
            box.ContextMenu = null;
            box.ToolTip = "Нажмите клавишу или сочетание";
            InputMethod.SetIsInputMethodEnabled(box, false);
            ForegroundKeys? special = null;

            void Capture(ShortcutKey value)
            {
                if (!box.IsKeyboardFocused) return;
                if (!value.IsValid(!sided))
                {
                    feedback.Text = "Эту клавишу назначить нельзя. Выберите другую.";
                    return;
                }
                box.Text = value.Label;
                box.SelectAll();
                save(value);
                feedback.Text = draft.Distinct ? "Нажмите «Сохранить», чтобы применить изменения." :
                    "У двух действий совпадают клавиши. Измените одно из сочетаний.";
            }

            bool SystemKey(int vk, bool down, bool alt)
            {
                // Alt+Esc and Alt+Tab would otherwise move focus before WPF sees them.
                if (!box.IsKeyboardFocused || vk != 27 && !(vk == 9 && alt)) return false;
                if (down)
                {
                    var value = ShortcutKey.Current(vk, sided);
                    Dispatcher.InvokeAsync(() => Capture(value));
                }
                return true;
            }

            void Stop()
            {
                special?.Dispose();
                special = null;
                if (activeRecorder == Capture) activeRecorder = null;
                box.Select(0,0);
            }
            box.GotKeyboardFocus += (_,_) =>
            {
                activeRecorder = Capture;
                box.SelectAll();
                special = new(hwnd, SystemKey);
                feedback.Text = special.Start() ? "Нажмите клавишу. Можно удерживать Ctrl, Alt и Shift." :
                    "Windows не разрешила запись системных сочетаний. Остальные клавиши доступны.";
            };
            box.LostKeyboardFocus += (_,_) => Stop();
            box.Unloaded += (_,_) => Stop();
            box.PreviewKeyDown += (_,e) =>
            {
                var key = e.Key == Key.System ? e.SystemKey : e.Key;
                if (key == Key.Tab && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift) return;
                e.Handled = true;
                if (e.IsRepeat || key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                    or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
                if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0)
                {
                    feedback.Text = "Сочетания с Win зарезервированы Windows.";
                    return;
                }
                Capture(ShortcutKey.Current(KeyInterop.VirtualKeyFromKey(key), sided));
            };
            return box;
        }

        var input = Record("Переключить ПК", draft.Input, false, v => draft = draft with { Input = v });
        var back = Record("Вернуть ввод на ПК A", draft.Return, true, v => draft = draft with { Return = v });
        var show = Record("Управлять показом", draft.Show, false, v => draft = draft with { Show = v });
        var note = Text("Для возврата важна сторона клавиши. LAlt — левый Alt, RAlt — правый. " +
            "Для переключения и показа подходят обе стороны. Одиночная клавиша заменит её обычное действие.");
        note.Margin = new(0,16,0,0);
        panel.Children.Add(note);
        var buttons = Row(panel);
        AddButton(buttons, "Сохранить", () =>
        {
            if (!draft.Distinct) feedback.Text = "Назначьте разные клавиши для каждого действия.";
            else if (!ApplyBindings(draft)) feedback.Text = "Windows не разрешила сочетание. Прежние назначения сохранены.";
            else
            {
                Switch(View.Options);
                SaveOptions();
            }
        }, true);
        AddButton(buttons, "По умолчанию", () =>
        {
            draft = KeyBindings.Default;
            input.Text = draft.Input.Label;
            back.Text = draft.Return.Label;
            show.Text = draft.Show.Label;
            feedback.Text = "Нажмите «Сохранить», чтобы применить стандартные назначения.";
        });
        AddButton(buttons, "Отменить", () => Switch(View.Options));
        panel.Children.Add(feedback);
    }
}
