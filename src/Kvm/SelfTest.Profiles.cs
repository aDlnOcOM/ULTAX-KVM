using System.IO;
using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Ultax;

public partial class MainWindow
{
    internal static void CheckStartupUI()
    {
        var w = new MainWindow(true);
        IEnumerable<T> Inputs<T>() where T : UIElement => w.Body.Children.OfType<Border>()
            .Select(panel => (StackPanel)panel.Child).SelectMany(p => p.Children.OfType<WrapPanel>())
            .SelectMany(row => row.Children.OfType<T>());
        void Click(string name) => Inputs<Button>().First(b => b.Content as string == name)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        TextBox Field(string name) => Inputs<TextBox>().Single(b => b.Tag as string == name);
        w.OpenProfilePicker();
        Field("Название").Text = "Дом";
        Field("IP второго ПК").Text = "192.168.12.23";
        Click("Сохранить и выбрать");
        var home = w.selectedId;
        if (home == Guid.Empty || w.Selected?.Label != "Дом" || w.PageTitle.Text != "Выберите профиль")
            throw new InvalidOperationException("Startup profile not selected");
        w.ProfileIssue(home, "Нет связи");
        Click("Другой профиль");
        Click("Изменить");
        if (Field("IP второго ПК").Text != "192.168.12.23") throw new InvalidOperationException("Lost IP");
        Click("Отмена");
        var local = IPAddress.Parse("192.168.12.22");
        var remote = IPAddress.Parse(w.Selected.Address);
        if (!remote.Equals(ProfileTarget.Resolve(w.Selected, [local]).Address) ||
            ProfileTarget.Resolve(w.Selected, [remote]).Address != null ||
            ProfileTarget.Resolve(w.Selected, []).Address != null ||
            ProfileTarget.Resolve(w.Selected with { LocalAddress = "192.168.12.42" }, [local]).Address != null ||
            !local.Equals(ProfileTarget.Resolve(w.Selected with { Controller = false }, [local]).Address))
            throw new InvalidOperationException("Invalid address selection");
        Console.WriteLine("PASS startup creation, selection, retry, controller and receiver addresses");

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            var peer = Guid.NewGuid();
            w.book.Hosts[peer] = "PC-B";
            w.book.Items[home] = w.Selected with { DeviceId = peer, LastPort = 24833 };
            var work = w.book.Add(new("Офис", new(Resolution: 480), "192.168.1.24", DeviceId: peer));
            var old = JsonSerializer.Serialize(new
            {
                FormatVersion = 2, w.book.LocalId, w.book.Defaults, MinimizeToTray = true,
                w.book.Hosts, w.book.LastId, w.book.Items
            });
            File.WriteAllText(path, old);
            w.book = Profiles.Load(path);
            if (!w.book.Defaults.MinimizeToTray || w.book.Items.Values.Any(p => !p.Options.MinimizeToTray))
                throw new InvalidOperationException("Lost tray preference");
            w.SelectProfile(home);
            w.PreviewDesk(47);
            w.link!.Dispose();
            w.link = null;
            w.monitorSpeeds[1] = 115;
            w.minimizeToTray = false;
            w.exclusions = "game.exe, editor.exe";
            w.volume = 33;
            w.videoSource = 0;
            w.SaveOptions();
            string expected = JsonSerializer.Serialize(w.Snapshot());
            for (int i = 0; i < 20; i++)
            {
                w.book.Save(path);
                w.book = Profiles.Load(path);
                w.SelectProfile(work);
                w.RestoreVideoSource();
                if (!w.minimizeToTray || w.savedDesk != null || w.monitorSpeeds.Count != 0 || w.monitorNames.Count != 0 ||
                    w.chosenScreen != null || w.resolution != 480 || w.exclusions != "" || w.destination != "192.168.1.24")
                    throw new InvalidOperationException("Settings leaked across profiles");
                w.SelectProfile(home);
                w.RestoreVideoSource();
                if (w.chosenScreen != Display.Pattern || w.book.LastId != home || w.Selected?.LastPort != 24833 ||
                    w.Selected.Plan.DialOrder(w.Selected.LastPort)[0] != 24833 || expected != JsonSerializer.Serialize(w.Snapshot()))
                    throw new InvalidOperationException("Incomplete profile restore");
            }
            if (File.ReadAllText(path + ".v2.bak") != old || w.book.FormatVersion != 3)
                throw new InvalidOperationException("Missing original v2 settings");
            w.chosenScreen = null;
            w.videoSource = 42;
            w.screens = [];
            w.RestoreVideoSource();
            if (w.chosenScreen != null || w.videoNotice.Length == 0) throw new InvalidOperationException("Source fallback");
            Console.WriteLine("PASS v2 backup, 20 profile reloads on the same peer, ports, map, tray, monitor names and video selection");
        }
        finally { ClipboardFiles.Discard([path, path + ".v2.bak"]); }
    }
}
