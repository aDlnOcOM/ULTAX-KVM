using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;

namespace Ultax;

internal enum HandoffStep
{
    Start, Requested, Confirmed, Placed, Declined, Ready, FirstMotion, ReturnOffered,
    Returned, FocusDenied, LayoutDenied, PointerRestricted, PlacementDenied, Disconnected,
    Parked, ParkSkipped, Restored
}

// Diagnostic data is deliberately typed. It cannot contain application names,
// screen contents, absolute cursor positions, clipboard data or pressed keys.
internal sealed class HandoffTrace
{
    internal const int Capacity = 512;
    private readonly object sync = new();
    private readonly Queue<Entry> entries = new();
    private long origin;
    private volatile bool enabled;
    private readonly record struct Entry(double At, HandoffStep Step, bool Controller, int Id, Edge Side,
        double Duration, int Depth, int Inset);

    internal bool Enabled => enabled;
    internal int Count { get { lock (sync) return entries.Count; } }

    internal void SetEnabled(bool value)
    {
        lock (sync)
        {
            if (value)
            {
                entries.Clear();
                origin = Stopwatch.GetTimestamp();
            }
            enabled = value;
        }
    }

    internal void Record(HandoffStep step, Link link, int id, Edge side, long since = 0, int inset = -1)
    {
        if (!enabled) return;
        var now = Stopwatch.GetTimestamp();
        lock (sync)
        {
            if (!enabled || now < origin) return;
            if (entries.Count == Capacity) entries.Dequeue();
            entries.Enqueue(new(Stopwatch.GetElapsedTime(origin, now).TotalMilliseconds, step, link.Controller,
                id, side, since > 0 ? Stopwatch.GetElapsedTime(since, now).TotalMilliseconds : -1,
                link.QueueDepth, inset));
        }
    }

    internal string Report()
    {
        Entry[] snapshot;
        lock (sync) snapshot = entries.ToArray();
        var result = new StringBuilder("time_ms,event,pc,grant,side,duration_ms,queue_packets,inset_px\n");
        foreach (var e in snapshot)
            result.Append(CultureInfo.InvariantCulture,
                $"{e.At:F3},{e.Step},{(e.Controller ? "A" : "B")},{e.Id},{e.Side},{e.Duration:F3},{e.Depth},{e.Inset}\n");
        return result.ToString();
    }
}

public partial class MainWindow
{
    private readonly HandoffTrace handoffs = new();

    private void RenderHandoffTrace()
    {
        var panel = Section("Диагностика переходов",
            "Отчёт фиксирует время, сторону перехода, состояние ввода и длину очереди. " +
            "Последние 512 событий хранятся в памяти до выхода или новой записи.");
        var row = Row(panel);
        AddButton(row, handoffs.Enabled ? "Остановить запись" : "Начать запись", () =>
        {
            handoffs.SetEnabled(!handoffs.Enabled);
            Switch(View.Options);
            Footer.Text = handoffs.Enabled ? "Запись переходов включена." : "Запись переходов остановлена.";
        });
        var save = AddButton(row, "Сохранить CSV", async () =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                FileName = "ULTAX-handoffs-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture),
                DefaultExt = ".csv", Filter = "Отчёт CSV|*.csv"
            };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                await File.WriteAllTextAsync(dialog.FileName, handoffs.Report(), Encoding.UTF8);
                Footer.Text = "Отчёт сохранён.";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Footer.Text = "Не удалось сохранить отчёт. Выберите другую папку.";
            }
        });
        save.IsEnabled = handoffs.Enabled || handoffs.Count != 0;
    }
}
