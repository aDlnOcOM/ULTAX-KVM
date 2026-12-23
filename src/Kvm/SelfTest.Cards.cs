using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ultax;

public partial class MainWindow
{
    internal static void CheckCards(bool preview)
    {
        var window = new MainWindow(true);
        window.PreviewPage(12);
        var original = window.Selected!;
        window.Switch(View.Clipboard);
        var limits = window.Body.Children.OfType<Border>().Select(p => (StackPanel)p.Child)
            .SelectMany(p => p.Children.OfType<WrapPanel>()).SelectMany(row => row.Children.OfType<Button>());
        limits.Single(b => b.Content as string == "1 ГиБ").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (window.Selected?.Options.InboxMiB != 1024 || window.Selected.Options.Clipboard != original.Options.Clipboard ||
            window.book.Defaults.InboxMiB != FileInbox.DefaultLimit)
            throw new InvalidOperationException("File limit must remain profile-specific");
        var screen = new Display(1, 1920, 1080, 1, "DISPLAY1", "", "one", -1920, -300);
        var range = new EdgeRange(300, 700);
        var track = new EdgeTrack([screen], screen, Edge.Right, [range]) { RouteId = 1 };
        var zone = TargetBounds(track, range, 699, 1.5);
        if (zone.Left != -273 || zone.Right != 0 || zone.Bottom != 401 || zone.Top != 272 ||
            TargetBounds(track, range, null, 1).Top != 0) throw new InvalidOperationException("Incorrect seam drop area");
        var job = new ParcelJob(new(Op.ParcelOffer, 2, 3, 1 << 16), track, true, 0)
            { Started = Environment.TickCount64 - 7000, Meter = new("Запись экрана.mp4", 1, 448 * FileInbox.MiB, 1024 * FileInbox.MiB) };
        var batch = new FileBatch("example", ["Отчёт за декабрь.pdf", "Снимок экрана.png"]);
        var data = DragPacket.FileList(batch.Paths);
        if (data.GetData(DataFormats.FileDrop, false) is not string[] paths || !paths.SequenceEqual(batch.Paths))
            throw new InvalidOperationException("Multiple CF_HDROP files were not preserved");
        void Render(FrameworkElement content, double width, string name)
        {
            content.UpdateLayout();
            content.InvalidateMeasure();
            content.Measure(new(width, double.PositiveInfinity));
            int height = (int)Math.Ceiling(content.DesiredSize.Height);
            content.Arrange(new(0,0,width,height));
            content.UpdateLayout();
            if (content is Border { Child: StackPanel rows } && rows.Children[^1] is WrapPanel actions &&
                actions.TranslatePoint(new(0, actions.ActualHeight), content).Y > height)
                throw new InvalidOperationException($"File actions clipped in {name}");
            double minimum = double.MaxValue;
            App.CheckVisuals(content, Colors.Black, ref minimum);
            if (!preview) return;
            var bitmap = new RenderTargetBitmap((int)width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create($"out/card-{name}.png");
            encoder.Save(file);
        }
        var label = window.FileTargetLabel(new(new ScreenSpec(1, 2, 0, 0, 1920, 1080), true, 0, 0));
        label.Height = 86;
        Render(label, 182, "target");
        var card = new FileCard();
        var body = (Border)card.Content;
        var stack = (StackPanel)body.Child;
        void Click(string text) => stack.Children.OfType<Panel>().SelectMany(p => p.Children.OfType<Button>())
            .Single(b => b.Content as string == text).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        bool cancelled = false;
        card.Transfer(job, () => cancelled = true);
        Render(body, card.Width, "progress");
        Click("Отменить");
        if (!cancelled) throw new InvalidOperationException("File card cancellation");
        card.Ready(batch);
        Render(body, card.Width, "group");
        Click("Далее");
        Render(body, card.Width, "ready");
        Click("Удалить копию");
        Click("Назад");
        bool retry = false;
        card.Result(ParcelError.Space, () => retry = true);
        Render(body, card.Width, "error");
        Click("Повторить");
        if (!retry) throw new InvalidOperationException("File card retry");
        Console.WriteLine("PASS WPF file target, group and individual cards, cancel, retry, limits and multi-file CF_HDROP");
    }
}
