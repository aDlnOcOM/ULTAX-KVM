using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Ultax;

public partial class MainWindow
{
    private Dictionary<long, int> monitorSpeeds = [];
    private LocalPointer? localPointer;
    private int DefaultSpeed => (int)Math.Round(speed * 100);

    private void RefreshPointer()
    {
        if (link is { SupportsAdaptive: true, IsClosed: false, Controller: true } session)
        {
            session.ConfigurePointer(DefaultSpeed, monitorSpeeds);
            if (!previewOnly && !paused && control == null && !session.Active &&
                !session.VideoBlocksInput && !DisplayBlocksInput && session.Desk.A is { Length: > 0 } screens &&
                screens.Any(s => monitorSpeeds.GetValueOrDefault(s.Token, 100) != 100))
            {
                localPointer ??= new();
                if (localPointer.Update(screens, monitorSpeeds)) return;
                Footer.Text = "Windows не разрешила изменить скорость на ПК A.";
            }
        }
        localPointer?.Dispose();
        localPointer = null;
    }

    private void RenderSensitivity()
    {
        bool owner = link == null || controller;
        var state = link?.Desk ?? new DeskState(savedDesk?.Side(false), savedDesk?.Side(true), null, 0);
        bool available = link?.SupportsAdaptive != false;
        string description = !available ? "Для отдельных настроек экранов обновите оба ПК. Доступна общая скорость ПК B."
            : !owner ? "Чувствительность для каждого монитора задают на управляющем ПК A."
            : !state.Complete ? "Подключите оба ПК. Для каждого обнаруженного монитора появится отдельный ползунок."
            : "Настройки действуют в сеансе KVM. Сброс возвращает экрану A скорость Windows, экрану B — общую скорость профиля.";
        var panel = Section("Чувствительность мыши", description);
        if (!owner) return;

        var defaults = new List<Action>();
        void AddSpeed(ScreenSpec? screen, bool remote)
        {
            string name = screen == null ? "ПК B · общая" : MonitorCaption((remote ? "B" : "A") + screen.Number, screen.Token);
            int Inherited() => remote ? DefaultSpeed : 100;
            int Current() => screen == null ? DefaultSpeed : monitorSpeeds.GetValueOrDefault(screen.Token, Inherited());
            var row = Row(panel);
            var caption = new StackPanel { Width = 150, VerticalAlignment = VerticalAlignment.Center };
            var title = Text(name, "Title");
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.ToolTip = name;
            title.FontSize = 15;
            caption.Children.Add(title);
            var note = Text(screen == null ? "По умолчанию" : $"{screen.Width} × {screen.Height}");
            caption.Children.Add(note);
            row.Children.Add(caption);
            var label = Text("", "Title");
            label.FontSize = 15;
            label.Width = 74;
            label.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(label);
            var slider = new Slider { Minimum = 25, Maximum = 200, Value = Current(), Width = 242,
                SmallChange = 5, LargeChange = 25, IsSnapToTickEnabled = true, TickFrequency = 5,
                VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 5, 20, 5) };
            AutomationProperties.SetName(slider, $"Чувствительность мыши, {name}, в процентах");
            row.Children.Add(slider);
            bool syncing = false;
            Button? reset = null;
            void Update()
            {
                syncing = true;
                slider.Value = Current();
                syncing = false;
                label.Text = Current() + " %";
                bool custom = screen == null ? DefaultSpeed != 100 : monitorSpeeds.ContainsKey(screen.Token);
                label.Foreground = Paint.B(custom ? "#F2C681" : "#C5CBD5");
                reset!.IsEnabled = custom;
            }
            void Apply(int? value)
            {
                if (screen == null) speed = (value ?? 100) / 100.0;
                else if (value == null) monitorSpeeds.Remove(screen.Token);
                else monitorSpeeds[screen.Token] = value.Value;
                Update();
                if (screen == null) foreach (var refresh in defaults) refresh();
                SaveOptions();
                RefreshPointer();
            }
            reset = AddButton(row, "Сбросить", () => Apply(null));
            AutomationProperties.SetName(reset, $"Сбросить чувствительность, {name}");
            slider.ValueChanged += (_, _) => { if (!syncing) Apply((int)slider.Value); };
            if (screen != null && remote) defaults.Add(Update);
            Update();
        }

        AddSpeed(null, true);
        if (available)
        {
            foreach (var s in state.A ?? []) AddSpeed(s, false);
            foreach (var s in state.B ?? []) AddSpeed(s, true);
        }
        var mouse = Section("Движение на ПК B", link?.SupportsV8 == false ?
            "Для синхронизации указателя обновите оба ПК до версии 0.1.2." :
            "Выберите основу для расчёта движения. При 100 % в режиме «Как на ПК A» курсор повторяет перемещение в пикселях.");
        var pointerChoices = Row(mouse);
        foreach (bool sync in new[] { true, false })
            AddButton(pointerChoices, sync ? "Как на ПК A" : "Чувствительность ПК B",
                () => { matchPointer = sync; Switch(View.Options); SaveOptions(); }, sync == matchPointer)
                .IsEnabled = link?.SupportsV8 != false;
    }
}
