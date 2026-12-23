using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32.SafeHandles;

namespace Ultax;

public partial class MainWindow
{
    internal static void CheckModeUI()
    {
        var point = ScreenPointFromMessage(unchecked((int)0xFE20F880));
        if (point.X != -1920 || point.Y != -480 ||
            !OnMaximizeButton(new(23,22), new(46,46)) ||
            OnMaximizeButton(new(23,3), new(46,46)) || OnMaximizeButton(new(46,20), new(46,46)))
            throw new InvalidOperationException("Invalid caption hit test");
        Console.WriteLine("PASS Windows 11 snap hit area, resize border and negative monitor coordinates");
        var window = new MainWindow(true);
        window.Switch(View.Options);
        var card = (StackPanel)((Border)window.Body.Children[0]).Child;
        var grid = card.Children.OfType<Grid>().Single();
        var cells = grid.Children.OfType<DockPanel>().ToArray();
        var fields = cells.Select(cell => (Button)cell.Children[1]).ToArray();
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string Value(int i) => ((TextBlock)fields[i].Content).Text;
        if (grid.ColumnDefinitions.Count != 2 || cells.Length != 3 || cells.Any(cell => Grid.GetColumn(cell) != 1)
            || Value(1) != "Ctrl + Alt + Esc") throw new InvalidOperationException("Invalid shortcut menu");
        Click(fields[1]);
        if (window.activeRecorder == null || Value(1) != "Нажмите клавишу…") throw new InvalidOperationException("Not recording");
        var stale = window.activeRecorder;
        window.activeRecorder(new(27, 1, 1));
        stale(new(121));
        if (window.activeRecorder != null || Value(1) != "LAlt + Esc") throw new InvalidOperationException("Repeated capture");
        Click(fields[2]);
        window.activeRecorder!(new(121));
        Click((Button)cells[1].Children[0]);
        if (Value(1) != "Ctrl + Alt + Esc" || Value(2) != "F10") throw new InvalidOperationException("Row reset");
        Click(fields[0]);
        Click(fields[0]);
        if (window.activeRecorder != null || Value(0) != "Ctrl + Alt + F8") throw new InvalidOperationException("Record cancellation");
        Click((Button)card.Children.OfType<WrapPanel>().Single().Children[1]);
        if (Value(2) != "Ctrl + Alt + F9") throw new InvalidOperationException("Reset bindings");
        Console.WriteLine("PASS two-column WPF hotkey menu, single recording, reset one/all and cancellation");
        Click(fields[1]);
        window.activeRecorder!(new(27, 1, 1));
        Click(fields[0]);
        var beforeRefresh = window.activeRecorder!;
        window.Switch(View.Options);
        beforeRefresh(new(119));
        card = (StackPanel)((Border)window.Body.Children[0]).Child;
        fields = card.Children.OfType<Grid>().Single().Children.OfType<DockPanel>()
            .Select(cell => (Button)cell.Children[1]).ToArray();
        if (window.activeRecorder != null || Value(1) != "LAlt + Esc" || Value(0) != "Ctrl + Alt + F8" ||
            window.Snapshot().Shortcuts != KeyBindings.Default)
            throw new InvalidOperationException("Refresh lost or committed a draft");
        Click((Button)card.Children.OfType<WrapPanel>().Single().Children[2]);
        if (window.shortcutDraft != null || window.Snapshot().Shortcuts != KeyBindings.Default)
            throw new InvalidOperationException("Shortcut cancellation");
        Console.WriteLine("PASS monitor refresh preserves shortcut drafts and ends stale recording without changing the profile");
        var custom = new KeyBindings(new(75, 6), new(27, 1, 1), new(121));
        if (!window.ApplyBindings(custom) || window.hotkeys.HasInput ||
            window.ApplyBindings(custom with { Show = custom.Input }) ||
            window.Snapshot().Shortcuts != custom || window.ReturnLabel != "LAlt + Esc" ||
            !window.ApplyBindings(KeyBindings.Default))
            throw new InvalidOperationException("Shortcut fields did not preserve the previous assignments.");
        Console.WriteLine("PASS WPF custom shortcuts, duplicate rollback, profile snapshot and reset");
        using var a = new Link(true, new SelfTest.FakeInput()) { SupportsParallelMedia = true };
        a.EnableVideo(true);
        window.link = a;
        window.controller = window.videoSupported = true;
        window.BindMode(new(Display.Pattern));
        if (!window.hotkeys.HasInput || window.quickSource?.Screen != Display.Pattern || a.Video.Busy)
            throw new InvalidOperationException("Binding started a show or failed.");
        window.chosenScreen = null;
        void Toggle()
        {
            var result = window.ToggleMode(() => true);
            if (!result.IsCompleted) throw new InvalidOperationException("Unexpected wait for keys");
            result.GetAwaiter().GetResult();
        }
        Toggle();
        if (window.chosenScreen != Display.Pattern || a.Video is not { Busy: true, Accepted: false })
            throw new InvalidOperationException("Unexpected video source or grant");
        Toggle();
        if (a.Video.Busy || a.Active) throw new InvalidOperationException("Did not cancel pending show");
        Toggle();
        a.Receive(a.Video.Hello);
        var token = a.VideoToken(a.Video);
        Toggle();
        if (a.Video.Busy || !token.IsCancellationRequested) throw new InvalidOperationException("Stop failed");
        int grant = a.Request();
        a.Receive(new(Op.Grant, grant));
        Toggle();
        if (!a.Video.Busy || a.VideoBlocksInput || window.DisplayBlocksInput || a.Current.Id != grant)
            throw new InvalidOperationException("Hotkey took away input");
        Toggle();
        if (a.Video.Busy || a.Current.Id != grant) throw new InvalidOperationException("Hotkey released a grant");
        a.Return();
        Console.WriteLine("PASS WPF quick show starts and stops without giving up an active grant");
        window.Cancel("");
        if (window.quickSource != null || window.hotkeys.HasInput) throw new InvalidOperationException("Stale hotkey");
        using var b = new Link(false, new SelfTest.FakeInput());
        b.EnableVideo(true);
        window.link = b;
        window.controller = false;
        window.videoSupported = true;
        b.Receive(new(Op.VideoOffer, 1, 1280, 720));
        var first = b.Video;
        window.Switch(View.Video);
        var consent = window.Body.Children.OfType<Border>().Select(x => (StackPanel)x.Child)
            .SelectMany(x => x.Children.OfType<WrapPanel>()).SelectMany(x => x.Children.OfType<Button>())
            .Single(x => x.Content as string == "В окне");
        Click(consent);
        if (b.Video.Accepted || !window.Footer.Text.Contains("этого ПК"))
            throw new InvalidOperationException("Unattributed click approved video");
        Console.WriteLine("PASS an unattributed WPF click cannot approve a video offer on B");
        window.AcceptShow(first, true);
        if (!b.Video.Accepted || window.fullScreenOffer != first) throw new InvalidOperationException("Fullscreen");
        b.StopVideo(first.Id);
        b.Receive(new(Op.VideoOffer, 2, 1280, 720));
        window.AcceptShow(first, true);
        if (b.Video.Accepted) throw new InvalidOperationException("Reused approval");
        window.AcceptShow(b.Video, false);
        if (!b.Video.Accepted || window.fullScreenOffer.Busy) throw new InvalidOperationException("Windowed viewer");
        window.Cancel("");
        window.Close();
        Console.WriteLine("PASS WPF source binding, toggle, cancel, stop, disconnect and per-offer viewer choices");
    }
}

internal static partial class SelfTest
{
    private static async Task CheckModes(Display desktop, Display target)
    {
        var reserved = new Dictionary<int, (uint Mask, uint Key)>();
        bool Register(int id, uint mask, uint key)
        {
            if (key == 117 || reserved.ContainsValue((mask, key))) return false;
            reserved.Add(id, (mask, key));
            return true;
        }
        var keys = new Hotkeys(Register, id => reserved.Remove(id));
        Verify(keys.TrySet(ShortcutKey.Function(3, 8)) && reserved.Count == 1 && keys.IsInput(reserved.Keys.Single()) &&
            reserved.Values.Single() == (0x4003u, 119u), "only the input shortcut is registered before source selection");
        Verify(!keys.TrySet(ShortcutKey.Function(3, 8), ShortcutKey.Function(3, 8)) && !keys.TrySet(ShortcutKey.Function(3, 8), ShortcutKey.Function(3, 6)) && reserved.Count == 1 &&
            keys.TrySet(ShortcutKey.Function(3, 8), ShortcutKey.Function(3, 9)) && reserved.Count == 2, "busy and duplicate keys do not replace the input shortcut");
        int input = reserved.Single(p => p.Value.Key == 119).Key;
        int show = reserved.Single(p => p.Value.Key == 120).Key;
        Verify(!keys.TrySet(ShortcutKey.Function(5, 7), ShortcutKey.Function(5, 6)) && reserved.Count == 2 && keys.IsInput(input) && keys.IsMode(show),
            "failure on second shortcut rolls back modifier change");
        Verify(keys.TrySet(ShortcutKey.Function(3, 9), ShortcutKey.Function(3, 10)) && keys.IsInput(show) && keys.TrySet(ShortcutKey.Function(3, 10), ShortcutKey.Function(3, 9)) &&
            keys.IsMode(show) && reserved.Count == 2, "automatic F9 and F10 can exchange roles within the same profile");
        Verify(keys.TrySet(ShortcutKey.Function(5, 7), ShortcutKey.Function(5, 10)) && reserved.Count == 2 && !keys.IsInput(input) && !keys.IsMode(show),
            "queued messages for old shortcuts ignored");
        keys.ClearMode();
        Verify(keys.HasInput && reserved.Count == 1 && reserved.Values.Single() == (0x4005u, 118u),
            "removing video binding keeps the emergency shortcut");
        Verify(keys.TrySet(new ShortcutKey(65, 6), new ShortcutKey(121)) &&
            reserved.Values.Contains((0x4006u,65u)) && reserved.Values.Contains((0x4000u,121u)),
            "independent global shortcut masks and standalone F10");
        keys.Clear();
        Verify(!keys.HasInput && reserved.Count == 0 && !keys.IsInput(0) && !keys.IsMode(0),
            "disconnect releases both shortcuts");

        var fixedScreen = new QuickSource(desktop);
        Verify(fixedScreen.Available([desktop], false) && !fixedScreen.Available([], true) &&
            !fixedScreen.Available([desktop with { Path = "replacement" }], true) &&
            !fixedScreen.Available([desktop with { X = -1 }], true) &&
            !fixedScreen.Available([desktop, desktop], true), "bound physical source never falls back to another screen");
        var extend = new QuickSource(null);
        Verify(extend.Available([desktop], true) && !extend.Available([desktop], false) &&
            !extend.Available([desktop, target], true) && new QuickSource(Display.Pattern).Available([], false),
            "new ULTAX requires a free adapter, test signal works without one");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int polls = 0;
        await QuickSource.WaitForRelease(() => ++polls == 3, timeout.Token);
        Verify(polls == 3, "held input delays the mode switch");
        using var cancel = new CancellationTokenSource();
        var waiting = QuickSource.WaitForRelease(() => false, cancel.Token);
        cancel.Cancel();
        try { await waiting; throw new InvalidOperationException("accepted held keys"); }
        catch (OperationCanceledException) { Verify(true, "cancel stops pending key release"); }

        var plan = new VirtualDisplay([desktop]);
        var extra = new Display(3, 1000, 1000, 0, "DISPLAY3", "", "c", 1440, -280);
        var multi = new VirtualDisplay([desktop, extra]);
        Verify(multi.Available && !new VirtualDisplay([desktop, extra with { X = 1439 }]).Available &&
            !new VirtualDisplay([desktop, extra with { Path = "A" }]).Available &&
            plan.Observe([desktop, target with { X = -1919 }]) == null,
            "overlap and duplicate source paths block virtual desktop creation");
        Verify(multi.Restored([extra with { Handle = 9 }, desktop with { Name = "new GDI name", Path = "A" }]) &&
            !multi.Restored([extra with { Y = 0 }, desktop]) && !multi.Restored([desktop]) &&
            !multi.Restored([desktop, extra with { Width = 500 }]) && !multi.Restored([desktop, extra, target]),
            "restoration matches identity, origin and size even when Windows renumbers displays");
        Verify(plan.ReturnPoint([desktop, target], -1920, 250) == (720, 1280) &&
            plan.ReturnPoint([desktop, target], -1, 1329) == (720, 1280) &&
            plan.ReturnPoint([desktop, target], 0, 250) == null &&
            plan.ReturnPoint([desktop, target], -1, 1330) == null &&
            plan.ReturnPoint([desktop, target with { Flags = 2 }], -50, 250) == null,
            "cursor recovery only on the leased monitor including negative coordinates");
        var work = new WindowRecovery.Bounds(0, 40, 1440, 2560);
        Verify(WindowRecovery.Position(target, new(-1900, 280, -1440, 530), work) == (20, 70) &&
            WindowRecovery.Position(target, new(-500, 300, -50, 700), work) == (990, 90) &&
            WindowRecovery.Position(target, new(-1920, 250, 0, 1330), work) == (0, 40),
            "window recovery respects the work area, clamps wide windows and retains relative offsets");
        Verify(WindowRecovery.Position(target, new(-500, 300, 1, 700), work) == null &&
            WindowRecovery.Position(target, new(-600, 200, -300, 500), work) == null &&
            WindowRecovery.Position(desktop, new(20, 20, 200, 200), work) == null &&
            plan.OwnedTarget([desktop, target]) == null && WindowRecovery.Request(plan, [desktop, target]) < 0,
            "window recovery skips shared boundaries, physical and unowned monitors without touching Windows");
        int snapshots = 0;
        await plan.WaitForRecovery(() => ++snapshots switch
        {
            2 => throw new IOException(),
            4 => [desktop, target],
            _ => [desktop]
        }, timeout.Token);
        Verify(snapshots == 6, "recovery requires two consecutive matches after topology churn and inventory errors");
        try
        {
            await plan.WaitForRecovery(() => throw new InvalidOperationException(), cancel.Token);
            throw new InvalidOperationException("ignored disconnect during recovery");
        }
        catch (OperationCanceledException) { Verify(true, "disconnect cancels topology polling"); }
        var late = new TaskCompletionSource<SafeFileHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var simulated = new SafeFileHandle(1234, ownsHandle: false);
        using var stop = new CancellationTokenSource();
        var pending = plan.Attach(late.Task, stop.Token);
        stop.Cancel();
        try { await pending; throw new InvalidOperationException("ignored cancel during attach"); }
        catch (OperationCanceledException) { plan.Detach(); }
        Verify(!plan.Detached.IsCompleted, "a canceled device request delays KVM recovery until completion");
        late.SetResult(simulated);
        await plan.Detached.WaitAsync(timeout.Token);
        Verify(simulated.IsClosed && !plan.Attached, "late device handle closed after cancellation without attaching a monitor");
        using var lease = new SafeFileHandle(5678, ownsHandle: false);
        await plan.Attach(Task.FromResult(lease), timeout.Token);
        plan.Observe([desktop, target]);
        Verify(plan.OwnedTarget([desktop, target]) == null, "a single sighting cannot authorize window recovery");
        plan.Observe([desktop, target]);
        Verify(plan.OwnedTarget([desktop, target]) == target &&
            plan.OwnedTarget([desktop, target with { Handle = 4 }]) == null,
            "only the verified virtual output belongs to the current lease");
        plan.Detach();
        Verify(lease.IsClosed && plan.OwnedTarget([desktop, target]) == null, "detach revokes window recovery");
    }
}
