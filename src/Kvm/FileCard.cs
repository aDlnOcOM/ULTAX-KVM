using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Shape = System.Windows.Shapes.Path;

namespace Ultax;

internal sealed class FileCard : Window
{
    private readonly StackPanel panel = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly TextBlock name = Label("", 16, "#F1F2F4");
    private readonly TextBlock stats = Label("", 13, "#BCC2CC");
    private readonly TextBlock progress = Label("", 23, "#F2C681");
    private readonly Border fill = new() { Background = Paint.B("#F2C681"), HorizontalAlignment = HorizontalAlignment.Left };
    private Action? refresh;
    private EdgeTrack? anchor;
    private int anchorOffset;
    private bool closed;
    private int selected = -1;
    internal static bool Dragging { get; private set; }

    internal FileCard()
    {
        Style = (Style)FindResource(typeof(Window));
        Title = "ULTAX KVM · Файлы";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 338;
        ShowInTaskbar = ShowActivated = false;
        Topmost = true;
        Content = new Border { Child = panel, Background = Paint.B("#15181D"),
            BorderBrush = Paint.B("#647284"), BorderThickness = new(1), Padding = new(17,14,17,16) };
        timer.Tick += (_,_) => refresh?.Invoke();
        SizeChanged += (_,_) => { if (IsVisible) Reposition(); };
        Closed += (_,_) => { closed = true; StopTimer(); };
        PreviewKeyDown += (_,e) => { if (e.Key == Key.Escape && !Dragging) Close(); };
    }

    private static TextBlock Label(string text, int size, string color) => new()
    {
        Text = text, FontSize = size, Foreground = Paint.B(color), TextAlignment = TextAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0,3,0,3)
    };

    private static Button ButtonFor(string title, Action? action = null)
    {
        var button = new Button { Content = title, Margin = new(3,0,3,0), MinHeight = 34, FontSize = 13, Padding = new(12,6,12,6) };
        if (action != null) button.Click += (_,_) => action();
        return button;
    }

    private void Actions(params Button[] buttons)
    {
        var row = new WrapPanel { Margin = new(0,11,0,0), HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var button in buttons) row.Children.Add(button);
        row.Children.Add(ButtonFor("Скрыть", Close));
        panel.Children.Add(row);
    }

    internal static string SizeLabel(long bytes)
    {
        if (bytes >= 1024 * FileInbox.MiB) return $"{bytes / (1024.0 * FileInbox.MiB):0.##} ГиБ";
        if (bytes >= FileInbox.MiB) return $"{bytes / (double)FileInbox.MiB:0.#} МиБ";
        return bytes >= 1024 ? $"{bytes / 1024.0:0.#} КиБ" : $"{bytes} Б";
    }

    internal void Place(EdgeTrack? track, int offset)
    {
        if (closed) return;
        anchor = track;
        anchorOffset = offset;
        if (!IsVisible) Show();
        UpdateLayout();
        Reposition();
    }

    private void Reposition()
    {
        if (anchor is { } track && track.IsCurrent())
        {
            ControlWindow.Position(new WindowInteropHelper(this).Handle, track.Monitor, track.Landing(anchorOffset));
            return;
        }
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, area.Right - ActualWidth - 16);
        Top = Math.Max(area.Top, area.Bottom - ActualHeight - 16);
    }

    private void StopTimer()
    {
        timer.Stop();
        refresh = null;
    }

    internal void Transfer(ParcelJob job, Action cancel)
    {
        var header = Label(job.Sending ? "ОТПРАВКА   /   ULTAX KVM" : "ПРИЁМ   /   ULTAX KVM", 12, "#F2C681");
        panel.Children.Add(header);
        panel.Children.Add(name);
        panel.Children.Add(progress);
        panel.Children.Add(new Border { Background = Paint.B("#394250"), Child = fill, Height = 5, Margin = new(3,6,3,8) });
        panel.Children.Add(stats);
        Actions(ButtonFor("Отменить", cancel));
        void Refresh()
        {
            if (job.Meter is not { } value)
            {
                name.Text = "Подключение…";
                progress.Text = "0 %";
                stats.Text = "Проверяем условия передачи";
                fill.Width = 0;
                return;
            }
            name.Text = value.Name;
            name.ToolTip = value.Name;
            double ratio = value.Total == 0 ? 1 : (double)value.Done / value.Total;
            double elapsed = Math.Max(.1, (Environment.TickCount64 - job.Started) / 1000.0);
            progress.Text = ratio == 1 ? "Проверка…" : $"{Math.Floor(ratio * 100)} %";
            fill.Width = 296 * ratio;
            stats.Text = $"{SizeLabel(value.Done)} из {SizeLabel(value.Total)}   ·   {SizeLabel((long)(value.Done / elapsed))}/с";
        }
        Refresh();
        refresh = Refresh;
        timer.Start();
    }

    internal void Result(ParcelError error, Action? retry)
    {
        StopTimer();
        if (closed) return;
        panel.Children.Clear();
        bool success = error == ParcelError.None;
        panel.Children.Add(Label(success ? "Файлы переданы" : "Передача остановлена", 17,
            success ? "#72DCB6" : "#F2C681"));
        var reason = Label(Describe(error), 14, "#E4E8EE");
        reason.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(reason);
        if (retry == null) Actions();
        else Actions(ButtonFor("Повторить", () => { Close(); retry(); }));
        if (success)
        {
            timer.Interval = TimeSpan.FromSeconds(3);
            refresh = Close;
            timer.Start();
        }
    }

    internal static string Describe(ParcelError reason) => reason switch
    {
        ParcelError.None => "Копия готова на втором ПК.",
        ParcelError.Cancelled => "Передача отменена.",
        ParcelError.Denied => "Проверьте направление обмена и разрешение на приём файлов в обоих профилях.",
        ParcelError.Busy => "Второй ПК занят передачей файлов.",
        ParcelError.Layout => "Стык изменился. Повторите перетаскивание по действующей карте.",
        ParcelError.Changed => "Исходный файл изменился или недоступен. Выберите его заново.",
        ParcelError.Limit => "Размер превышает лимит приёма. Проверьте раздел «Буфер обмена» на втором ПК.",
        ParcelError.Invalid => "Проверьте имена. Выберите до 32 локальных файлов без папок и ярлыков.",
        ParcelError.Space => "На диске получателя недостаточно места для копии и резерва 256 МиБ.",
        ParcelError.Storage => "Проверьте доступ к файлам и папке входящих на диске NTFS.",
        ParcelError.Timeout => "Время ожидания истекло. Проверьте подключение обоих ПК.",
        ParcelError.Corrupt => "Размер или контрольная сумма не совпали.",
        ParcelError.Port => "Проверьте доступ к порту файлов и резервные порты в обоих профилях.",
        _ => "Потеряна связь. Проверьте входящие перед повторной передачей."
    };

    internal void Ready(FileBatch batch, Action<FileBatch>? changed = null)
    {
        StopTimer();
        if (closed) return;
        panel.Children.Clear();
        if (batch.Paths.Length == 1) selected = 0;
        var header = Label("ГОТОВО   /   ULTAX KVM", 12, "#72DCB6");
        panel.Children.Add(header);
        var body = new StackPanel();
        body.Children.Add(new Shape
        {
            Data = Geometry.Parse("M2,1 L32,1 47,16 47,60 2,60 Z M32,1 L32,16 47,16 M12,29 H36 M12,38 H36 M12,47 H25"),
            Fill = Paint.B("#253D36"), Stroke = Paint.B("#72DCB6"), StrokeThickness = 2,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0,3,0,7)
        });
        string[] paths = selected < 0 ? batch.Paths : [batch.Paths[selected]];
        string title = selected < 0 ? $"Все файлы  ·  {paths.Length}" : Path.GetFileName(paths[0]);
        var caption = Label(title, 15, "#F1F2F4");
        caption.ToolTip = string.Join("\n", paths.Select(Path.GetFileName));
        body.Children.Add(caption);
        var feedback = Label("Перетащите в папку или приложение", 13, "#C1D3D0");
        body.Children.Add(feedback);
        var card = new Border { Child = body, Background = Paint.B("#1B2929"), Padding = new(6,8,6,8),
            Margin = new(0,9,0,0), Cursor = Cursors.Hand, CornerRadius = new(4) };
        AutomationProperties.SetName(card, "Перетащить " + title);
        panel.Children.Add(card);
        Point? down = null;
        card.MouseLeftButtonDown += (_, e) =>
        {
            if (!Dragging && card.CaptureMouse()) down = e.GetPosition(card);
        };
        card.MouseLeftButtonUp += (_,_) => card.ReleaseMouseCapture();
        card.LostMouseCapture += (_,_) => down = null;
        card.MouseMove += (_,e) =>
        {
            if (Dragging || down is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
            var delta = e.GetPosition(card) - start;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            card.ReleaseMouseCapture();
            Dragging = true;
            try
            {
                var files = paths.Select(path => ClipboardFiles.LocalFile(path).FullName).ToArray();
                var result = DragDrop.DoDragDrop(card, DragPacket.FileList(files), DragDropEffects.Copy);
                feedback.Text = result == DragDropEffects.Copy ? "Приложение приняло копию" : "Можно перетащить ещё раз";
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                COMException or ArgumentException or InvalidOperationException or NotSupportedException)
            { feedback.Text = "Проверьте доступ к копии"; }
            finally { Dragging = false; }
        };
        if (batch.Paths.Length > 1)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new(0,9,0,0) };
            void Select(int index) { selected = index; Ready(batch, changed); }
            row.Children.Add(ButtonFor("Назад", () => Select(selected < 0 ? batch.Paths.Length - 1 : selected - 1)));
            row.Children.Add(Label(selected < 0 ? "  Все  " : $"  {selected + 1} / {batch.Paths.Length}  ", 13, "#E4E8EE"));
            row.Children.Add(ButtonFor("Далее", () => Select(selected + 1 == batch.Paths.Length ? -1 : selected + 1)));
            panel.Children.Add(row);
        }
        if (selected < 0) { Actions(); return; }
        bool confirm = false;
        var remove = ButtonFor("Удалить копию");
        remove.Click += (_,_) =>
        {
            if (Dragging) return;
            if (!confirm)
            {
                confirm = true;
                remove.Content = "Да, удалить";
                feedback.Text = "Удалить эту локальную копию?";
                return;
            }
            try
            {
                batch.RemoveCopy(paths[0]);
                var next = batch with { Paths = batch.Paths.Where(p => p != paths[0]).ToArray() };
                changed?.Invoke(next);
                if (next.Paths.Length == 0) Close();
                else { selected = -1; Ready(next, changed); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            { feedback.Text = "Файл занят или недоступен"; }
        };
        Actions(remove);
    }
}
