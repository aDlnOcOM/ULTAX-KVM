using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace Ultax;

public partial class MainWindow
{
    private DeskLayout? deskDraft;
    private (DeskLayout Map, DeskState Source)? pendingDesk;
    private int deskSelection;
    private bool legacyEditor;

    private void SyncDesk(Link session)
    {
        var state = session.Desk;
        if (pendingDesk is { } candidate && (paused || candidate.Source.A != state.A || candidate.Source.B != state.B))
            pendingDesk = null;
        session.ConfigureDesk(pendingDesk?.Map ?? savedDesk, DeskRule, !paused);
        if (pendingDesk is not { } pending || !session.Edges.Ready ||
            session.Desk.Plan?.Map?.Panels.SequenceEqual(pending.Map.Panels) != true) return;
        pendingDesk = null;
        savedDesk = pending.Map;
        SaveOptions();
    }

    private void OfflineControls(Panel panel)
    {
        var row = Row(panel);
        AddButton(row, "Подключение", () => Switch(View.Connection));
        AddButton(row, legacyEditor ? "Карта экранов" : "Настройки для прежних версий", () =>
        {
            legacyEditor = !legacyEditor;
            Switch(View.Edges);
        });
    }

    private void RenderDesk(Link? session)
    {
        bool owner = session == null || controller;
        var state = session?.Desk ?? new DeskState(savedDesk!.Side(false), savedDesk.Side(true), null, 0);
        if (!state.Complete)
        {
            Section("Карта экранов", state.A is { Length: 0 } || state.B is { Length: 0 }
                ? "Не удалось различить экраны. В параметрах Windows включите расширение рабочего стола и проверьте подключение мониторов."
                : "Получаем параметры экранов обоих компьютеров. Управление по горячей клавише доступно.");
            return;
        }
        var a = state.A!;
        var b = state.B!;
        bool edit = owner && session?.Active != true && !DisplayBlocksInput && session?.VideoBlocksInput != true;
        bool allowSavedSize = session?.SupportsMappedReturn == true;
        bool changed = owner && savedDesk != null && savedDesk.Restore(a, b, allowSavedSize) == null;
        var applied = session == null ? savedDesk : state.Plan?.Map;
        var draft = owner && deskDraft?.Matches(a, b, allowSavedSize) == true ? deskDraft : null;
        var initial = draft ?? applied ?? DeskLayout.Create(a, b, edge);
        var rule = owner ? DeskRule : state.Plan?.Rule(state.Revision) ?? DeskRule;
        var panel = Section("Карта экранов", session == null
            ? "Без подключения. Сохраните расположение в профиле. Оба ПК проверят карту при следующем подключении."
            : !owner
            ? "ПК B  ·  Этот компьютер. Карту настраивают на ПК A. Зелёная линия показывает участок возврата."
            : !edit ? "Завершите управление или трансляцию, чтобы изменить расположение."
            : changed ? "Состав экранов изменился. Проверьте расположение и нажмите «Применить карту»."
            : paused ? "Переходы приостановлены. Для сохранения изменений нажмите «Применить карту»."
            : "Совместите края экранов. После перемещения карта сохранится автоматически. Пробел выбирает экран, стрелки двигают его. F2 меняет имя.");
        var board = new DeskBoard(initial, rule, edit, FontFamily, draft == null ? 0 : deskSelection, PanelCaption);
        panel.Children.Add(board);
        var statusText = Text("");
        panel.Children.Add(statusText);
        var actions = Row(panel);
        Button? save = null, undo = null;
        if (edit)
        {
            save = AddButton(actions, session == null ? "Сохранить карту" : "Применить карту", () =>
            {
                if (session != link || session != null && (session.Active || session.Desk.A != a || session.Desk.B != b) ||
                    board.Model.Analyze(DeskRule).Error.Length != 0) return;
                pendingDesk = null;
                savedDesk = board.Model;
                paused = false;
                RefreshEdgeTimer();
                Switch(View.Edges);
                SaveOptions();
            }, true);
            undo = AddButton(actions, "Отменить", board.Undo);
            AddButton(actions, "В ряд", () => board.Edit(board.Model.Arrange(Edge.Right)));
            AddButton(actions, "Сбросить", () => board.Edit(DeskLayout.Create(a, b)));
        }
        AddButton(actions, "Определить экраны", IdentifyMonitors);
        if (owner && session?.SupportsAdaptive != false)
            AddButton(actions, "Чувствительность", () => Switch(View.Options));
        var info = Text("");
        info.Margin = new(0,15,0,0);
        panel.Children.Add(info);
        var row = Row(panel);
        AddButton(row, "Следующий экран", board.Next);
        TextBox? inches = null;
        if (edit)
        {
            row.Children.Add(Text("Диагональ, дюймы   "));
            var field = Field(row, "Диагональ от 3 до 200 дюймов. Пустое поле — авто", "", 85, 5);
            inches = field;
            AddButton(row, "Задать", () =>
            {
                string value = field.Text.Trim().Replace(',', '.');
                decimal d = 0;
                if (value.Length != 0 && (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out d) || d is < 3 or > 200 || d * 10 != Math.Truncate(d * 10)))
                {
                    Footer.Text = "Укажите от 3 до 200 дюймов с точностью до 0,1. Пустое поле вернёт автоопределение.";
                    return;
                }
                board.Edit(board.Model.Measure(board.Selected, (int)(d * 10)));
            });
        }
        var syncName = session?.Active == true ? null : RenderMonitorName(panel, board);
        int lastIndex = -1, lastDiagonal = -1;
        void Update()
        {
            var model = board.Model;
            syncName?.Invoke();
            if (owner)
            {
                deskDraft = model;
                deskSelection = board.Selected;
            }
            var (joins, error) = model.Analyze(rule);
            var activeMap = session == null ? savedDesk : session.Desk.Plan?.Map;
            bool same = activeMap != null && model.Panels.SequenceEqual(activeMap.Panels);
            board.Applied = same;
            board.Active = same && session?.Edges.Ready == true;
            string message = error.Length > 0 ? error :
                board.Active ? $"Активные стыки  ·  {joins.Length}    /    " +
                    string.Join("    ", joins.Select(j => $"{PanelCaption(model.Panels[j.A])} ↔ {PanelCaption(model.Panels[j.B])}")) :
                session == null ? same ? "Сохранено в профиле." : "Есть несохранённые изменения." :
                changed ? "Состав экранов изменился. Проверьте и примените новую карту." :
                !owner ? applied == null ? "ПК A ещё не применил карту." : "Переходы остановлены на ПК A." :
                paused ? "Переходы приостановлены." :
                same ? "Ждём подтверждения от ПК B." :
                applied == null ? "Белая линия показывает будущий стык. Примените карту." :
                "Черновик. До применения действует прежняя карта.";
            statusText.Text = (model.Physical ? "По размеру" : "По пикселям") + "    ·    " + message;
            statusText.Foreground = Paint.B(error.Length > 0 ? "#FFAAA1" : board.Active ? "#72DCB6" : "#F2C681");
            var p = board.FocusPanel;
            var s = p.Screen;
            string size = p.Diagonal > 0 ? $"{p.Diagonal / 10.0:0.#}″ вручную" :
                s.Measured ? $"{s.MmWidth} × {s.MmHeight} мм" : "Размер неизвестен";
            string scale = s.Scale == 0 ? "Масштаб неизвестен" : s.Scale + " %";
            info.Text = $"{PanelCaption(p)}    ·    ПК {(p.Remote ? "B" : "A")}    /    {s.Width} × {s.Height}    /    {scale}    /    {s.Rotation}°    /    {size}";
            if (inches != null && (board.Selected != lastIndex || p.Diagonal != lastDiagonal))
            {
                inches.Text = p.Diagonal == 0 ? "" : (p.Diagonal / 10.0).ToString("0.#");
                lastIndex = board.Selected;
                lastDiagonal = p.Diagonal;
            }
            if (save != null) save.IsEnabled = error.Length == 0 && (!same || paused);
            if (undo != null) undo.IsEnabled = board.CanUndo;
        }
        board.Changed += Update;
        var profile = selectedId;
        board.Placed += () =>
        {
            if (!edit || changed || paused || profile != selectedId || session != link || DisplayBlocksInput ||
                session != null && (session.Active || session.VideoBlocksInput || session.Desk.A != a || session.Desk.B != b) ||
                board.Model.Analyze(DeskRule).Error.Length != 0) return;
            if (session == null)
            {
                savedDesk = board.Model;
                SaveOptions();
            }
            else
            {
                pendingDesk = (board.Model, state);
                RefreshEdgeTimer();
            }
            Update();
        };
        Update();
        if (!edit) return;
        if (session == null) OfflineControls(panel);
        else
        {
            if (applied != null) AddPauseButton(panel);
            // Acknowledgement must not replace the focused editor or discard its undo state.
            updateMapStatus = () =>
            {
                var next = session.Desk;
                if (session != link || next.A != a || next.B != b || session.Active || session.VideoBlocksInput ||
                    DisplayBlocksInput || DeskRule != rule || applied == null && next.Plan?.Map != null)
                {
                    Switch(View.Edges);
                    return;
                }
                Update();
                board.InvalidateVisual();
            };
        }
        var help = Section("Точная настройка", "Задайте диагональ каждого экрана с неизвестным размером. " +
            "Очистите поле и нажмите «Задать», чтобы вернуть автоопределение. " +
            "Alt отключает привязку при перетаскивании. Ctrl со стрелкой перемещает на один шаг, Shift ускоряет движение.");
        if (applied != null) AddButton(Row(help), "Вернуть сохранённую карту", () =>
            board.Edit(session?.Desk.Plan?.Map ?? savedDesk ?? applied));
        RenderTiming();
        RenderEdgeRules();
    }

    private void PreviewDesk(int page)
    {
        controller = page != 50;
        peerName = "STUDIO-PC";
        protocol = "TLS 1.3";
        link = new Link(controller, new SelfTest.FakeInput(), mappedEdges: true, edgePairs: true, desktop: true)
            { SupportsDesk = true, SupportsAdaptive = true };
        if (page == 55) monitorSpeeds = new() { [1] = 85, [3] = 145 };
        if (page is 47 or 55) monitorNames = new() { [1] = "Основной", [3] = "Рабочий" };
        ScreenSpec[] a = [new(1, 1, 0, 0, 3840, 2160, 0, 150), new(2, 2, 3840, 0, 1080, 1920, 90, 125)];
        ScreenSpec[] b = [new(3, 1, 0, 0, 1920, 1080, 0, 100)];
        Display[] ToDisplays(ScreenSpec[] list) => list.Select((s,i) =>
            new Display(i + 1, s.Width, s.Height, i == 0 ? 1 : 0, "DISPLAY" + s.Number, "", "test" + i, s.X, s.Y)).ToArray();
        var local = controller ? a : b;
        edgeMap = new(ToDisplays(local), "");
        link.PublishScreens(ToDisplays(local), local);
        var peer = Link.DeskFrame(Op.Screens, 1, controller ? b : a);
        link.Receive(peer, peer.Body);
        var map = DeskLayout.Create(a, b).Move(1, 5760, 240, 0).Move(2, 3840, 840, 0);
        if (page is 47 or 50) map = map.Measure(0, 320).Measure(1, 240).Measure(2, 270);
        if (controller)
        {
            savedDesk = page == 48 ? null : map;
            link.ConfigureDesk(savedDesk, DeskRule, true);
            link.Receive(new(Op.DeskAck, 1, (int)link.Edges.Routes.Status));
            if (page == 49) deskDraft = map.Move(2, 3430, 560, 0);
            if (page == 51) deskDraft = map.Move(1, 6380, 240, 0);
        }
        else
        {
            var plan = Link.DeskFrame(Op.DeskPlan, 1, new DeskProposal(1, 1, map, true, 0, 32, 0, 100));
            link.Receive(plan, plan.Body);
        }
        if (page == 52) link = null;
        Switch(View.Edges);
    }
}
