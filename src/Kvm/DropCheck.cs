using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ShapePath = System.Windows.Shapes.Path;

namespace Ultax;

// Isolated rehearsal for Explorer -> edge -> file card -> application.
// It is started explicitly and has no connection, clipboard listener or hooks.
internal sealed class DropCheck : Window
{
    private readonly TextBlock message = Label("Один файл", 12, "#BCC2CC");
    private Point? down;
    private bool ready, dragging;

    internal DropCheck()
    {
        Title = "ULTAX KVM · Локальная проверка";
        Icon = (ImageSource)FindResource("Logo");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        Width = 100;
        Height = 200;
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(Label("ЛОКАЛЬНО", 11, "#F2C681"));
        panel.Children.Add(Label("＋", 36, "#F2C681"));
        panel.Children.Add(Label("Отпустите\nфайл", 14, "#F1F2F4"));
        message.Margin = new(0, 6, 0, 8);
        panel.Children.Add(message);
        panel.Children.Add(CloseButton());
        Content = Frame(panel);
        Locate();
        AllowDrop = true;
        DragEnter += Inspect;
        DragOver += Inspect;
        DragLeave += (_, _) => message.Text = "Один файл";
        Drop += Receive;
        PreviewKeyDown += (_, e) => { if (!dragging && e.Key == Key.Escape) Close(); };
    }

    private void Locate()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width;
        Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
    }

    private static Border Frame(UIElement child) => new()
    {
        BorderBrush = Paint.B("#977949"), BorderThickness = new(1), Background = Paint.B("#15181D"),
        Child = child, Padding = new(6)
    };

    private static TextBlock Label(string text, double size, string color) => new()
    {
        Text = text, TextAlignment = TextAlignment.Center, Foreground = Paint.B(color), FontSize = size
    };

    private Button CloseButton()
    {
        var close = new Button { Content = "Закрыть", FontSize = 12, Padding = new(6, 4, 6, 4),
            HorizontalAlignment = HorizontalAlignment.Center };
        close.Click += (_, _) => Close();
        return close;
    }

    private static bool DataError(Exception e) => e is IOException or COMException or InvalidDataException or
        UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Security.SecurityException;

    private static bool CanCopy(DragEventArgs e) => e.AllowedEffects.HasFlag(DragDropEffects.Copy)
        && e.Data.GetDataPresent(DataFormats.FileDrop, false);

    private void Inspect(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        try { if (!ready && CanCopy(e)) e.Effects = DragDropEffects.Copy; }
        catch (Exception error) when (DataError(error)) { }
        message.Text = e.Effects == DragDropEffects.Copy ? "Отпустите" : "Нет файла";
    }

    private static FileInfo Resolve(IDataObject data)
    {
        if (data.GetData(DataFormats.FileDrop, false) is not string[] { Length: 1 } paths)
            throw new InvalidDataException();
        return ClipboardFiles.LocalFile(paths[0]);
    }

    private void Receive(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        try
        {
            if (ready || !CanCopy(e)) return;
            var file = Resolve(e.Data);
            ready = true;
            e.Effects = DragDropEffects.Copy;
            // End the source OLE drag before enabling the second gesture.
            Dispatcher.InvokeAsync(() =>
            {
                if (!IsVisible) return;
                AllowDrop = false;
                DisplayCard(file);
            });
        }
        catch (Exception error) when (DataError(error)) { message.Text = "Нужен файл"; }
    }

    private void DisplayCard(FileInfo file)
    {
        Width = 278;
        Height = 230;
        Locate();
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(Label("ЛОКАЛЬНАЯ ПРОВЕРКА", 12, "#F2C681"));
        var body = new StackPanel();
        body.Children.Add(new ShapePath
        {
            Data = Geometry.Parse("M2,1 L29,1 44,16 44,55 2,55 Z M29,1 L29,16 44,16 M11,27 H34 M11,35 H34 M11,43 H25"),
            Fill = Paint.B("#253D36"), Stroke = Paint.B("#72DCB6"), StrokeThickness = 2,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 6, 0, 10)
        });
        var name = Label(file.Name, 15, "#F1F2F4");
        name.FontWeight = FontWeights.SemiBold;
        body.Children.Add(name);
        var feedback = Label("Перетащите в папку или приложение", 12, "#BCC2CC");
        feedback.Margin = new(0, 6, 0, 6);
        body.Children.Add(feedback);
        var card = new Border { Child = body, Background = Paint.B("#1B2425"), Padding = new(6),
            Margin = new(6, 10, 6, 10), Cursor = Cursors.Hand, ToolTip = file.Name, CornerRadius = new(4) };
        AutomationProperties.SetName(card, "Перетащить " + file.Name);
        card.MouseLeftButtonDown += (_, e) => down = e.GetPosition(card);
        card.MouseLeftButtonUp += (_, _) => down = null;
        card.MouseLeave += (_, _) => down = null;
        card.MouseMove += (_, e) =>
        {
            if (dragging || e.LeftButton != MouseButtonState.Pressed || down is not Point start) return;
            var delta = e.GetPosition(card) - start;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            down = null;
            dragging = true;
            try
            {
                var path = ClipboardFiles.LocalFile(file.FullName).FullName;
                var result = DragDrop.DoDragDrop(card, DragPacket.FileList([path]), DragDropEffects.Copy);
                feedback.Text = result == DragDropEffects.Copy ? "Приложение приняло файл" : "Можно перетащить ещё раз";
            }
            catch (Exception error) when (DataError(error)) { feedback.Text = "Проверьте исходный файл"; }
            finally { dragging = false; }
        };
        panel.Children.Add(card);
        panel.Children.Add(CloseButton());
        Content = Frame(panel);
    }

    internal static void CheckFileList()
    {
        var sample = Environment.ProcessPath ?? throw new InvalidOperationException();
        var list = DragPacket.FileList([sample]);
        if (!list.GetDataPresent(DataFormats.FileDrop, false) || Resolve(list).FullName != sample)
            throw new InvalidDataException("File card data object");
        try
        {
            Resolve(DragPacket.FileList([sample, sample]));
            throw new InvalidOperationException("Multiple files accepted in single-file check");
        }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS local edge target and card use a single copy-only FileDrop object");
    }

    internal static void Preview()
    {
        var probe = new DropCheck();
        foreach (var state in new[] { "edge", "file" })
        {
            if (state == "file") probe.DisplayCard(new FileInfo("Отчёт за декабрь.pdf"));
            var content = (FrameworkElement)probe.Content;
            var size = new Size(probe.Width, probe.Height);
            content.Measure(size);
            content.Arrange(new Rect(size));
            content.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create($"out/drop-{state}.png");
            encoder.Save(output);
        }
        probe.Close();
    }
}
