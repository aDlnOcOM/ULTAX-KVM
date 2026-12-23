using System.Windows;
using System.Windows.Controls;

namespace Ultax;

public partial class MainWindow
{
    internal static void CheckLocationUI()
    {
        var window = new MainWindow(true);
        window.PreviewPage(12);
        var original = window.selectedId;
        var saved = window.Selected!;
        IEnumerable<T> Fields<T>() where T : UIElement => window.Body.Children.OfType<Border>()
            .Select(p => (StackPanel)p.Child).SelectMany(p => p.Children.OfType<WrapPanel>())
            .SelectMany(p => p.Children.OfType<T>());
        void Click(string label)
        {
            var button = Fields<Button>().First(b => b.IsEnabled && b.Content as string == label);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        void Type(string title, string value) => Fields<TextBox>().Single(t => t.Tag as string == title).Text = value;

        Click("Копировать");
        Type("Название", "Дача");
        Type("IP второго ПК", "192.168.0.10");
        Type("Управление", "25200");
        Type("Резервные порты", "25201, 25201");
        Click("Сохранить и выбрать");
        if (window.book.Items.Count != 2 || window.selectedId != original)
            throw new InvalidOperationException("Invalid reserve was accepted");
        Type("Резервные порты", "25201, 25202");
        Click("Сохранить и выбрать");
        var copy = window.selectedId;
        if (copy == original || window.Selected?.DeviceId != saved.DeviceId || window.destination != "192.168.0.10" ||
            window.CurrentPort != 25200 || window.link != null || window.connecting != null)
            throw new InvalidOperationException("Profile edit unexpectedly changed the connection");
        window.SetClipboardMode(Share.Off);
        window.SelectProfile(original);
        if (window.book.Items[copy].Options.Clipboard != Share.Off || window.Selected != saved ||
            window.clipboardMode != Share.Both || window.CurrentPort != Lan.Port)
            throw new InvalidOperationException("Profile settings leaked into another profile");
        Console.WriteLine("PASS WPF copy and edit preserve the other environment and never connect on save");

        window.Switch(View.Profiles);
        Click("Копировать");
        Click("Другой ПК");
        Click("Принимать управление");
        Click("192.168.1.24");
        Type("Название", "Студия");
        Click("Сохранить и выбрать");
        if (window.Selected is not { Controller: false, LocalAddress: "192.168.1.24" } receiver ||
            receiver.DeviceId != Guid.Empty || window.TrayActions().Count(action => action.Label.StartsWith("Активировать · ")) != 4)
            throw new InvalidOperationException("Incorrect receiver profile or tray actions");
        Console.WriteLine("PASS WPF new device copy, receiver interface selection and per-profile tray activation");
        Click("Редактировать");
        Type("Название", "Изменённое имя");
        Click("Отмена");
        if (window.Selected != receiver) throw new InvalidOperationException("Cancel changed saved settings");
        Console.WriteLine("PASS cancelling a profile edit preserves its saved name and parameters");
        window.PreviewPage(45);
        if (!window.TrayActions().Any(item => item.Label == "Принимать в фоне · Дом"))
            throw new InvalidOperationException("Missing background action");
        Click("Копировать");
        Type("Название", "Другой дом");
        Click("Сохранить и выбрать");
        if (window.Selected?.Label != "Другой дом" || window.Selected.ProtectedPair != null)
            throw new InvalidOperationException("Profile copied a trusted credential");
        Console.WriteLine("PASS only trusted receiver profiles can wait in the tray and copies never inherit trust");
        window.PreviewPage(4);
        if (window.pendingTrust?.Requested != false) throw new InvalidOperationException("Trust enabled by default");
        Click("Доверять этому ПК  ·  Выкл");
        if (!window.pendingTrust.Requested) throw new InvalidOperationException("Missing trust choice");
        Click("Доверять этому ПК  ·  Вкл");
        if (window.pendingTrust.Requested) throw new InvalidOperationException("Trust could not be disabled");
        Console.WriteLine("PASS interactive trust consent starts disabled and can be withdrawn before confirmation");
        window.connecting?.Dispose();
        window.Close();

        window = new MainWindow(true);
        window.PreviewPage(57);
        var before = window.Selected!;
        if (window.portInfo?.Text.Contains("Видео · согласование порта") != true ||
            !window.portInfo.Text.Contains("24835") || window.controlEndpoint?.Port != 25991)
            throw new InvalidOperationException("Unconfirmed port shown as active or last port lost");
        // Preview mode rejects writes. The UI must roll back the tentative change.
        Click("Сохранить порт 25991 в профиле");
        if (window.Selected != before || !window.Footer.Text.Contains("Не удалось записать"))
            throw new InvalidOperationException("Failed port save changed the profile");
        Console.WriteLine("PASS WPF pending video port and rollback of a failed explicit port save");
        window.link?.Dispose();
        window.Close();
    }
}
