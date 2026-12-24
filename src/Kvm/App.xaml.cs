using System.Windows;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Runtime.InteropServices;
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
namespace Ultax;
public partial class App : Application
{
    private Mutex? single;
    private EventWaitHandle? showRequested;
    private RegisteredWaitHandle? showListener;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--drop-check"))
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            MainWindow = new DropCheck();
            MainWindow.Show();
            return;
        }
        if (e.Args.Contains("--displays"))
        {
            try
            {
                var monitors = VideoDevice.List();
                var displays = monitors.Select(s =>
                {
                    var map = new EdgeMap(monitors, s.Path);
                    var edges = new[] { Edge.Left, Edge.Right, Edge.Top, Edge.Bottom }.ToDictionary(
                        side => side.ToString(), side => map.Resolve(new Crossing(side, 200, 0), false).Track?.Length ?? 0);
                    return new { s.Name, s.Title, s.Width, s.Height, s.X, s.Y, Primary = (s.Flags & 1) != 0,
                        Indirect = (s.Flags & 2) != 0, s.Ultax, s.Available, DefaultEdgePixels = edges };
                });
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(
                    new { UltaxAdapter = VideoDevice.UltaxHasAdapter() == 1, Displays = displays }));
                Shutdown(0);
            }
            catch (Exception error) { Console.Error.WriteLine(error.Message); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--video-benchmark"))
        {
            try { Task.Run(SelfTest.Benchmark).GetAwaiter().GetResult(); Shutdown(0); }
            catch (Exception error) { Console.Error.WriteLine(error); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--file-test"))
        {
            try { Task.Run(() => SelfTest.CheckPorts(true)).GetAwaiter().GetResult(); Shutdown(0); }
            catch (Exception error) { Console.Error.WriteLine(error); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--self-test"))
        {
            try
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                Console.WriteLine($"INFO Windows {Environment.OSVersion.Version} {RuntimeInformation.OSArchitecture}, " +
                    $"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture}");
                if (File.Exists(Path.Combine(AppContext.BaseDirectory, "coreclr.dll")))
                {
                    if (!Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory()).Equals(
                        Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("The packaged runtime was not loaded.");
                    Console.WriteLine("PASS using the app-local .NET runtime");
                }
                var window = new MainWindow();
                var handle = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
                if (handle == 0) throw new InvalidOperationException("Missing native window handle.");
                window.Close();
                Console.WriteLine("PASS initialize and close the hidden main window");
                var surface = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                    ShowActivated = false, ShowInTaskbar = false, AllowsTransparency = true };
                var panel = new System.Windows.Interop.WindowInteropHelper(surface).EnsureHandle();
                if (!ControlWindow.Fit(panel, new(1, 320, 180, 1, "DISPLAY1", "", "a", 12, 24)) || surface.IsVisible)
                    throw new InvalidOperationException("Incorrect monitor bounds for an inactive surface");
                surface.Close();
                Console.WriteLine("PASS physical bounds of a hidden per-monitor WPF surface");
                Ultax.MainWindow.CheckModeUI();
                Ultax.MainWindow.CheckLocationUI();
                Ultax.MainWindow.CheckStartupUI();
                Ultax.MainWindow.CheckDeskUI();
                Ultax.MainWindow.CheckSensitivityUI();
                Ultax.MainWindow.CheckQualityUI();
                Ultax.MainWindow.CheckCards(false);
                DropCheck.CheckFileList();
                Task.Run(SelfTest.Run).GetAwaiter().GetResult();
                Shutdown(0);
            }
            catch (Exception error) { Console.Error.WriteLine(error); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--preview"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try { Render(); Shutdown(0); }
            catch (Exception error) { Console.Error.WriteLine(error); Shutdown(1); }
            return;
        }
        showRequested = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ULTAXKVM_0_Show");
        single = new Mutex(true, @"Local\ULTAXKVM_0", out var created);
        if (!created)
        {
            showRequested.Set();
            Shutdown();
            return;
        }
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        var main = new MainWindow();
        MainWindow = main;
        main.Show();
        main.StartTray();
        main.StartUpdates();
        showListener = ThreadPool.RegisterWaitForSingleObject(showRequested, (_, _) =>
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.InvokeAsync(main.Reopen);
        }, null, Timeout.Infinite, false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        showListener?.Unregister(null);
        showRequested?.Dispose();
        single?.Dispose();
        base.OnExit(e);
    }

    private static void Render()
    {
        Directory.CreateDirectory("out");
        DropCheck.Preview();
        Ultax.MainWindow.CheckCards(true);
        using var session = new Link(true, new DesktopInput());
        foreach (Crossing? crossing in new Crossing?[] { null, new(Edge.Right, 200, 32000) })
        {
            var overlay = new ControlWindow(session, "LAPTOP-B", 1.0, crossing);
            var content = (FrameworkElement)overlay.Content;
            var size = new Size(1366, 768);
            content.Measure(size);
            content.Arrange(new Rect(size));
            if (content.ActualWidth <= 0 || content.ActualHeight <= 0 || !overlay.AllowsTransparency ||
                overlay.Cursor != System.Windows.Input.Cursors.None || overlay.ShowInTaskbar)
                throw new InvalidOperationException("Invalid control window.");
        }
        Console.WriteLine("PASS control window layouts (manual and edge).");
        double minimum = double.PositiveInfinity;
        const int states = 68;
        Size[] sizes = [new(1120,744), new(952,628), new(853,480), new(500,440)];
        for (int i = 0; i < states * sizes.Length; ++i)
        {
            var window = new MainWindow(true);
            var content = (FrameworkElement)window.Content;
            window.PreviewPage(i % states);
            var size = sizes[i / states];
            window.AdaptLayout(size);
            content.Measure(size);
            content.Arrange(new Rect(size));
            content.UpdateLayout();
            window.CheckNavigation();
            int count = CheckVisuals(content, Colors.Black, ref minimum);
            if (count < 7) throw new InvalidOperationException("Missing navigation buttons.");
            if (i == 0)
            {
                var typeface = new Typeface(window.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                if (!typeface.TryGetGlyphTypeface(out var face) || !face.CharacterToGlyphMap.ContainsKey('Я') ||
                    !face.FontUri.ToString().Contains("Inter-", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Inter resource missing: " + face?.FontUri);
                Console.WriteLine("PASS embedded Inter + Cyrillic: " + face.FontUri);
            }
            var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96,96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create($"out/window-{i}.png");
            encoder.Save(file);
        }
        Console.WriteLine($"PASS text on opaque backgrounds: minimum contrast {minimum:F2}:1.");
        Console.WriteLine($"PASS {states * sizes.Length} layout checks ({sizes.Length} sizes, {states} states).");
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte channel)
        {
            double s = channel / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }

    internal static int CheckVisuals(DependencyObject root, Color background, ref double minimum)
    {
        if (root is UIElement e && (e.Visibility != Visibility.Visible || !e.IsEnabled)) return 0;
        var brush = root switch
        {
            Border border => border.Background, Panel panel => panel.Background,
            Control control => control.Background, TextBlock text => text.Background, _ => null
        };
        if (brush is SolidColorBrush { Color.A: 255 } solid) background = solid.Color;
        if (root is TextBlock { Foreground: SolidColorBrush ink } label && !string.IsNullOrEmpty(label.Text))
        {
            double a = Luminance(ink.Color), bkg = Luminance(background);
            double contrast = (Math.Max(a, bkg) + .05) / (Math.Min(a, bkg) + .05);
            if (contrast < 4.5) throw new InvalidOperationException($"Low contrast {contrast:F2}: {label.Text}");
            minimum = Math.Min(minimum, contrast);
        }
        int count = 0;
        if (root is Button button && button.IsEnabled)
        {
            if (!button.Focusable || !button.IsTabStop || button.ActualWidth < 20 || button.ActualHeight < 20 ||
                (string.IsNullOrWhiteSpace(AutomationProperties.GetName(button)) && button.Content is not string))
                throw new InvalidOperationException("Invalid button " + button.Name);
            ++count;
        }
        if (root is MonitorArt monitor && (monitor.ActualWidth < 90 || monitor.ActualHeight < 75))
            throw new InvalidOperationException("Missing display diagram");
        if (root is Border b)
        {
            var corner = b.CornerRadius;
            if (corner.TopLeft > 5 || corner.TopRight > 5 || corner.BottomLeft > 5 || corner.BottomRight > 5)
                throw new InvalidOperationException("Invalid corner radius");
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); ++i)
            count += CheckVisuals(VisualTreeHelper.GetChild(root, i), background, ref minimum);
        return count;
    }
}
