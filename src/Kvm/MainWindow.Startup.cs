using System.Net;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ultax;

internal sealed record ProfileTarget(IPAddress? Address, string Error)
{
    internal static ProfileTarget Resolve(LocationProfile item, IPAddress[] available)
    {
        if (available.Length == 0) return new(null, "Нет доступного IPv4 в локальной сети. Проверьте подключение к сети.");
        int index = item.InterfaceIndex(available);
        if (item.LocalAddress.Length > 0 && index < 0)
            return new(null, $"Адрес {item.LocalAddress} недоступен на этом ПК. Проверьте сеть или выберите другой интерфейс.");
        if (!item.Controller) return new(available[Math.Max(index, 0)], "");
        if (!PortPlan.Private(item.Address)) return new(null, "Укажите локальный IPv4 второго ПК в настройках профиля.");
        var ip = IPAddress.Parse(item.Address);
        return available.Contains(ip) ? new(null, "Указан адрес этого ПК. Проверьте адрес второго ПК.") : new(ip, "");
    }
}

public partial class MainWindow
{
    private void OpenProfilePicker()
    {
        if (connecting != null || link != null || exiting) return;
        Switch(View.Profiles);
        Body.Children.Clear();
        if (unreadable)
        {
            PageTitle.Text = "Профили недоступны";
            var issue = Section("Не удалось прочитать настройки", "Программа не будет перезаписывать файл. Изменения действуют только до выхода.");
            issue.Children.Add(Text(ProfilePath));
            AddButton(Row(issue), "Подключиться вручную", () => Switch(View.Connection), true);
            return;
        }
        if (book.Items.Count == 0)
        {
            EditLocation(Guid.Empty, new("", book.Defaults, ""), startup: true);
            return;
        }

        PageTitle.Text = "Выберите профиль";
        var selected = selectedId != Guid.Empty ? selectedId : book.LastId;
        Button? first = null;
        foreach (var (id, item) in book.Items.OrderByDescending(p => p.Key == selected).ThenBy(p => p.Value.Label))
        {
            bool highlight = id == selected || first == null;
            var host = book.Hosts.GetValueOrDefault(item.DeviceId) ?? "Первое подключение";
            string role = item.Controller ? "Управление" : "Приём";
            string address = item.Controller ? item.Address : item.LocalAddress.Length > 0 ? item.LocalAddress :
                item.LastInterface.Length > 0 ? item.LastInterface : "Автовыбор";
            var port = item.Controller ? item.Plan.DialOrder(item.LastPort)[0] : item.Plan.Primary;
            string target = PortPlan.Private(address) ? $"{address}:{port}" : $"Автовыбор адреса · порт {port}";
            if (item.Controller && address.Length == 0) target = "Укажите адрес второго ПК";
            var card = Section(item.Label, $"{role}    ·    {host}    ·    {target}" +
                (item.ProtectedPair != null ? "    ·    Доверенный ПК" : ""));
            if (highlight && card.Parent is Border border) border.BorderBrush = Paint.B("#B99056");
            var row = Row(card);
            var open = AddButton(row, "Открыть", () => ActivateProfile(id), highlight);
            first ??= open;
            AutomationProperties.SetName(open, $"Открыть профиль {item.Label}, {role}, {target}");
            var edit = AddButton(row, "Изменить", () => EditLocation(id, item, startup: true));
            AutomationProperties.SetName(edit, $"Изменить профиль {item.Label}");
        }
        var tools = Row(Body);
        AddButton(tools, "Создать профиль", () => EditLocation(Guid.Empty, new("", book.Defaults, ""), startup: true));
        AddButton(tools, "Подключиться вручную", () => { SelectProfile(Guid.Empty); Switch(View.Connection); });
        Footer.Text = "«Открыть» запускает подключение или приём. Для настройки без подключения откройте «Профили».";
        if (first != null) FocusManager.SetFocusedElement(this, first);
    }

    private void ProfileIssue(Guid id, string reason)
    {
        if (link != null || connecting != null || !book.Items.TryGetValue(id, out var item))
        {
            Footer.Text = reason;
            return;
        }
        status = "";
        Switch(View.Connection);
        Body.Children.Clear();
        var panel = Section(item.Label + "  ·  Нет соединения", reason);
        var actions = Row(panel);
        AddButton(actions, "Повторить", () => ActivateProfile(id), true);
        AddButton(actions, "Изменить", () => { Switch(View.Profiles); EditLocation(id, item, startup: true); });
        AddButton(actions, "Другой профиль", OpenProfilePicker);
        Footer.Text = "Ввод на этом ПК";
    }
}
