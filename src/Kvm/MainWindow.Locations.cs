using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;

namespace Ultax;

public partial class MainWindow
{
    private TextBlock? portInfo;

    private void RenderActivePorts()
    {
        if (portInfo == null || link == null) return;
        var profile = Selected;
        var plan = profile?.Plan ?? new PortPlan();
        string last = profile?.LastPort is > 0 and var port ? port.ToString() : "нет";
        string label = $"Основной порт {plan.Primary}    ·    Последний сохранённый {last}\n" +
            (link.MediaPorts == null ? "Фиксированные порты звука и видео" :
            "Резервные порты " + (string.IsNullOrWhiteSpace(plan.Reserves) ? "отключены" : plan.Reserves));
        static string Channel(string name, int current) => current > 0
            ? $"\n{name} · порт {current}" : $"\n{name} · согласование порта";
        if (currentRoute.Live) label += Channel("Звук", link.MediaPorts == null ? Pairing.AudioPort : link.ActiveAudioPort);
        if (link.Video.Accepted) label += Channel("Видео", link.MediaPorts == null ? Pairing.VideoPort : link.ActiveVideoPort);
        if (link.TransferringFiles) label += Channel("Файлы", link.ActiveFilePort);
        if (link.MediaPorts != null && !link.SupportsMediaRetry)
            label += "\nВерсия второго ПК не поддерживает повторный выбор порта при отказе.";
        if (portInfo.Text != label) portInfo.Text = label;
    }

    private void SaveConnectedPort(Link session)
    {
        if (session != link || session.IsClosed || !session.Controller || Selected is not { } profile) return;
        book.Items[selectedId] = profile.SaveControlPort(session.ControlPort);
        if (!Persist())
        {
            book.Items[selectedId] = profile;
            Footer.Text = "Не удалось записать профиль. Прежний порт сохранён.";
            return;
        }
        Switch(View.Connection);
        Footer.Text = $"Порт {session.ControlPort} сохранён в профиле «{profile.Label}».";
    }

    private static string PortFailure(SocketException error, string channel) => error.SocketErrorCode switch
    {
        SocketError.AddressAlreadyInUse => $"Все доступные порты заняты ({channel}). Проверьте резервные порты профиля.",
        SocketError.AccessDenied => $"Windows запретила открытие порта ({channel}). Проверьте разрешения.",
        SocketError.ConnectionRefused => $"Второй ПК отклонил подключение ({channel}). Проверьте приём и порты.",
        SocketError.TimedOut => $"Второй ПК не ответил вовремя ({channel}). Проверьте соединение.",
        SocketError.AddressNotAvailable => "Сетевой адрес недоступен. Обновите список интерфейсов.",
        _ => $"Нет подключения ({channel}). Проверьте адрес, сеть и разрешения Windows."
    };

    private void ActivateProfile(Guid id, bool background = false)
    {
        if (!book.Items.TryGetValue(id, out var profile) || exiting || installingUpdate) return;
        if (background && (profile.Controller || profile.ProtectedPair == null || connecting != null)) return;
        if (!background) Reopen();
        var available = Lan.Addresses();
        var target = ProfileTarget.Resolve(profile, available);
        if (target.Address == null)
        {
            Reopen();
            if (connecting == null) addresses = available;
            ProfileIssue(id, target.Error);
            return;
        }
        if (connecting != null)
        {
            if (link != null && selectedId == id) { Switch(View.Connection); return; }
            var previous = connecting;
            string warning = Transferring ? "Незавершённая передача данных прервётся. " : "";
            if (MessageBox.Show(this, warning + "Завершить текущий сеанс и активировать «" + profile.Label + "»?",
                "Смена профиля", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes ||
                previous != connecting) return;
            Cancel("");
        }
        addresses = available;
        SelectProfile(id);
        _ = Connect(target.Address, profile.Controller, background: background, fromProfile: true);
    }

    private void RenderProfiles()
    {
        bool idle = connecting == null && link == null;
        var transition = savedDesk != null ? "Карта экранов" : "Переход " + SideLabel(edge).ToLowerInvariant();
        var top = Section(ProfileName + "  ·  Текущий профиль",
            $"{Shortcut}    ·    Мышь {Math.Round(speed * 100)} %    ·    {transition}    ·    {edgeDelay} мс");
        var actions = Row(top);
        if (idle)
        {
            AddButton(actions, "Создать профиль", () => EditLocation(Guid.Empty, new("", book.Defaults, "")), true);
            if (selectedId != Guid.Empty)
                AddButton(actions, "По умолчанию", () => { SelectProfile(Guid.Empty); Switch(View.Profiles); });
        }
        AddButton(actions, "Экраны", () => Switch(View.Edges));
        AddButton(actions, "Управление", () => Switch(View.Options));
        AddButton(actions, "Звук", () => AudioClick(this, new()));
        if (book.Items.Count == 0)
        {
            var help = Section("Первое подключение",
                "Создайте профиль для нужной сети или подключитесь вручную. После сверки кода программа запомнит второй ПК.");
            AddButton(Row(help), "Подключить ПК", () => Switch(View.Connection));
        }
        foreach (var (id, item) in book.Items.OrderByDescending(p => p.Key == selectedId).ThenBy(p => p.Value.Label))
        {
            var host = book.Hosts.GetValueOrDefault(item.DeviceId) ?? "Первое подключение";
            string endpoint = item.Controller ? item.Address :
                item.LocalAddress.Length == 0 ? "Местная сеть" : item.LocalAddress;
            var role = item.Controller ? "Управление" : "Приём";
            var trust = item.ProtectedPair != null ? "    ·    Доверенный ПК" : "";
            var card = Section(item.Label, $"{role}    ·    {endpoint}:{item.Plan.Primary}    ·    {host}{trust}");
            var row = Row(card);
            if (idle || id != selectedId)
                AddButton(row, "Активировать", () => ActivateProfile(id), id == selectedId);
            if (idle && !item.Controller && item.ProtectedPair != null)
                AddButton(row, "Принимать в фоне", () => ActivateProfile(id, true));
            if (item.ProtectedPair != null && (idle || link != null))
                AddButton(row, "Отозвать доверие", () => RevokeTrust(id));
            if (!idle) continue;
            if (id != selectedId)
                AddButton(row, "Выбрать", () => { SelectProfile(id); Switch(View.Profiles); });
            AddButton(row, "Редактировать", () => EditLocation(id, item));
            AddButton(row, "Копировать", () => EditLocation(Guid.Empty, item with
            {
                Label = item.Label[..Math.Min(48, item.Label.Length)] + " · копия", LastPort = 0, LastInterface = "", ProtectedPair = null
            }));
            AddButton(row, "Удалить", () =>
            {
                if (MessageBox.Show(this, "Удалить профиль «" + item.Label + "»?", "ULTAX KVM",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                book.Forget(id);
                if (id == selectedId) SelectProfile(Guid.Empty);
                Switch(View.Profiles);
                Footer.Text = Persist() ? "Профиль удалён." : "Изменения действуют только до выхода.";
            });
        }
        Section("Как пользоваться профилями", "Сохраните профиль и настройте экраны, управление, звук, видео и буфер. «Активировать» начинает подключение или приём. Для доверенного ПК доступен фоновый приём одного соединения.");
    }

    private void EditLocation(Guid id, LocationProfile item, bool startup = false)
    {
        if (connecting != null || link != null) return;
        Body.Children.Clear();
        Page.ScrollToTop();
        if (startup) PageTitle.Text = id == Guid.Empty ? "Создайте профиль" : "Измените профиль";
        var panel = Section(id == Guid.Empty ? "Новый профиль" : "Редактирование профиля",
            startup ? "Выберите роль этого ПК. Для управления укажите IP второго ПК. Для приёма оставьте поле IP пустым." :
                "Настройки сохраняются отдельно. Для подключения нажмите «Активировать» в списке профилей.");
        TextBox Input(Panel parent, string title, string value, int width, int max)
        {
            var row = Row(parent);
            var label = Text(title);
            label.Width = 185;
            row.Children.Add(label);
            return Field(row, title, value, width, max);
        }
        var name = Input(panel, "Название", item.Label, 320, 63);
        if (item.ProtectedPair != null) panel.Children.Add(Text("При смене роли доверие сбросится. Сверьте код заново."));
        var deviceId = item.DeviceId;
        if (id == Guid.Empty && deviceId != Guid.Empty)
        {
            var bindings = Row(panel);
            void ChooseDevice(Guid selected)
            {
                deviceId = selected;
                bindings.Children.Clear();
                AddButton(bindings, book.Hosts[item.DeviceId], () => ChooseDevice(item.DeviceId), selected != Guid.Empty);
                AddButton(bindings, "Другой ПК", () => ChooseDevice(Guid.Empty), selected == Guid.Empty);
            }
            ChooseDevice(deviceId);
        }
        var roles = Row(panel);
        bool send = item.Controller;
        var ip = Input(panel, "IP второго ПК", item.Address, 215, 15);
        void RenderRole()
        {
            ip.IsEnabled = send;
            roles.Children.Clear();
            AddButton(roles, "Управлять вторым ПК", () => { send = true; RenderRole(); }, send);
            AddButton(roles, "Принимать управление", () => { send = false; RenderRole(); }, !send);
        }
        RenderRole();
        var local = item.LocalAddress;
        var adapters = Section("Интерфейс этого ПК", "Выберите локальный IPv4. В автоматическом режиме Windows выбирает маршрут для управления. Приём использует последний рабочий адрес или первый доступный.");
        var choices = Row(adapters);
        void RenderAddresses()
        {
            choices.Children.Clear();
            var list = addresses.Select(ip => ip.ToString()).ToArray();
            AddButton(choices, "Автоматически", () => { local = ""; RenderAddresses(); }, local.Length == 0);
            foreach (var address in list)
                AddButton(choices, address, () => { local = address; RenderAddresses(); }, address == local);
            if (local.Length != 0 && !list.Contains(local)) choices.Children.Add(Text(local + " · недоступен"));
        }
        RenderAddresses();
        var network = Section("Порты TCP",
            "Укажите до шести резервных портов через запятую. Используйте одинаковый список на обоих ПК. Пустое поле отключает резерв. Первые порты для звука, видео и файлов — 24831, 24832 и 24837.");
        var primary = Input(network, "Управление", item.Plan.Primary.ToString(), 105, 5);
        var reserve = Input(network, "Резервные порты", item.Plan.Reserves, 355, 64);
        var save = Row(startup ? panel : network);
        void Save(bool open)
        {
            if (connecting != null || link != null) return;
            var label = name.Text.Trim();
            if (label.Length == 0 || book.Items.Any(p => p.Key != id && string.Equals(p.Value.Label, label, StringComparison.OrdinalIgnoreCase)))
            { Footer.Text = "Задайте уникальное название профиля."; name.Focus(); return; }
            string remote = send ? ip.Text.Trim() : deviceId == Guid.Empty ? "" : item.Address;
            if (send && !PortPlan.Private(remote))
            { Footer.Text = "Введите локальный IPv4 второго ПК."; ip.Focus(); return; }
            if (!PortPlan.Parse(primary.Text, out int port))
            { Footer.Text = "Допустимый порт управления от 1024 до 65535."; primary.Focus(); return; }
            var plan = new PortPlan(port, reserve.Text.Trim());
            if (!plan.TryReserves(out var numbers))
            { Footer.Text = "Укажите до 6 разных портов от 1024 до 65535. Исключите основные порты."; reserve.Focus(); return; }
            plan = plan with { Reserves = string.Join(", ", numbers) };
            var changed = item.Plan != plan || item.Controller != send || item.LocalAddress != local || item.Address != remote;
            var updated = item with { Label = label, DeviceId = deviceId, Controller = send, Address = remote, LocalAddress = local,
                Ports = plan, LastPort = changed ? 0 : item.LastPort, LastInterface = changed ? "" : item.LastInterface,
                ProtectedPair = item.Controller == send && id != Guid.Empty ? item.ProtectedPair : null };
            if (!updated.Valid) { Footer.Text = "Проверьте настройки профиля."; return; }
            var key = id == Guid.Empty ? book.Add(updated) : id;
            book.Items[key] = updated;
            book.LastId = key;
            SelectProfile(key);
            bool stored = Persist();
            if (startup) OpenProfilePicker();
            else Switch(View.Profiles);
            Footer.Text = stored ? "Выбран профиль «" + updated.Label + "»." : "Изменения действуют только до выхода.";
            if (open && stored) ActivateProfile(key);
        }
        if (startup) AddButton(save, "Сохранить и открыть", () => Save(true), true);
        AddButton(save, "Сохранить и выбрать", () => Save(false), !startup);
        if (startup && book.Items.Count == 0)
            AddButton(save, "Подключиться вручную", () => Switch(View.Connection));
        else AddButton(save, "Отмена", () => { if (startup) OpenProfilePicker(); else Switch(View.Profiles); });
        name.Focus();
        if (startup) System.Windows.Input.FocusManager.SetFocusedElement(this, name);
        name.SelectAll();
    }
}
