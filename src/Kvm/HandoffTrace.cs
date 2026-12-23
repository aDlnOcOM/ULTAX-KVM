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
    Parked, ParkSkipped, Restored, ManualEntry, ReturnBusy, StaleMap, FocusChanged,
    LeftEdge, InputBusy, MouseUnavailable, QueueFull, GrantTimeout, HeartbeatTimeout,
    WindowHidden, WindowVisible, WindowMinimized, InventoryChanged, FileStarted, FileEnded, FileCancelled, FileFailed,
    AudioPortRetry, VideoPortRetry, FilePortRetry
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
        double Duration, int Depth, int Inset, Guid Session, int Revision, long PongAge, int Operation);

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

    internal void Record(HandoffStep step, Link link, int id, Edge side, long since = 0, int inset = -1, int operation = 0)
    {
        if (!enabled) return;
        var now = Stopwatch.GetTimestamp();
        lock (sync)
        {
            if (!enabled || now < origin) return;
            if (entries.Count == Capacity) entries.Dequeue();
            entries.Enqueue(new(Stopwatch.GetElapsedTime(origin, now).TotalMilliseconds, step, link.Controller,
                id, side, since > 0 ? Stopwatch.GetElapsedTime(since, now).TotalMilliseconds : -1,
                link.QueueDepth, inset, link.SessionId, link.MapRevision, link.ResponseAge, operation));
        }
    }

    internal string Report()
    {
        Entry[] snapshot;
        lock (sync) snapshot = entries.ToArray();
        var result = new StringBuilder("time_ms,event,pc,grant,side,duration_ms,queue_packets,inset_px,session,map_revision,pong_age_ms,operation\n");
        foreach (var e in snapshot)
            result.Append(CultureInfo.InvariantCulture,
                $"{e.At:F3},{e.Step},{(e.Controller ? "A" : "B")},{e.Id},{e.Side},{e.Duration:F3},{e.Depth},{e.Inset},{e.Session:N},{e.Revision},{e.PongAge},{e.Operation}\n");
        return result.ToString();
    }
}

public partial class MainWindow
{
    private readonly HandoffTrace handoffs = new();

    private void RecordWindowState()
    {
        if (!handoffs.Enabled || link is not { } session) return;
        var step = !IsVisible ? HandoffStep.WindowHidden : WindowState == WindowState.Minimized
            ? HandoffStep.WindowMinimized : HandoffStep.WindowVisible;
        handoffs.Record(step, session, session.Current.Id, Edge.Off);
    }

    private void RenderHandoffTrace()
    {
        var panel = Section("Диагностика переходов",
            "Запишите сбой на обоих ПК. Отчёт содержит причины отказа, состояние окна и задержки связи. " +
            "Последние 512 событий хранятся в памяти до выхода или новой записи.");
        var row = Row(panel);
        AddButton(row, handoffs.Enabled ? "Остановить запись" : "Начать запись", () =>
        {
            handoffs.SetEnabled(!handoffs.Enabled);
            RecordWindowState();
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
