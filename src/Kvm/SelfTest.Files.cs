using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace Ultax;

internal static partial class SelfTest
{
    private static async Task CheckFiles(Link a, Link b, PairedConnection left, PairedConnection right,
        FakeInput input, int busyPort, bool extended, CancellationToken ct)
    {
        const long mb = FileInbox.MiB;
        var root = Directory.CreateTempSubdirectory("ULTAX-files-");
        string dir = root.FullName;
        string folder = Path.Combine(dir, "Inbox");
        var inbox = new FileInbox(folder);
        var sendA = new FileCourier(left, a, IPAddress.Loopback, IPAddress.Loopback, inbox);
        var sendB = new FileCourier(right, b, IPAddress.Loopback, IPAddress.Loopback, inbox);
        var offered = Channel.CreateUnbounded<ParcelJob>();
        void Queue(ParcelJob job) => offered.Writer.TryWrite(job);
        a.ParcelOffered += Queue;
        b.ParcelOffered += Queue;
        a.SetInboxLimit(8192);
        b.SetInboxLimit(8192);
        a.SetAccess(Share.Both);
        b.SetAccess(Share.Both);
        await Until(() => a.Access.Send && b.Access.Send, ct);
        string file = Path.Combine(dir, "Отчёт №1.bin");
        string empty = Path.Combine(dir, "Пустой.txt");
        File.WriteAllBytes(empty, []);
        FileSource Source(long size)
        {
            using (var stream = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.SetLength(size);
                stream.WriteByte(7);
                stream.Position = size - 1;
                stream.WriteByte(19);
            }
            return FileSource.Inspect(file);
        }
        static byte[] HashFile(string path)
        {
            using var stream = File.OpenRead(path);
            return SHA256.HashData(stream);
        }
        ParcelJob Start(Link sender, int route) => sender.BeginParcel(sender.Edges.Routes.ById(route)!,
            sender.Desk.Revision, 19999, sender.Access) ?? throw new InvalidOperationException("No file route");
        async Task ReturnAfterFile(int grant, int route, string scenario)
        {
            var returned = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnReturn(int id, int offset, Edge side, int exit)
            {
                if (id == grant && offset == 19999) returned.TrySetResult(exit);
            }
            a.ReturnOffered += OnReturn;
            try
            {
                b.OfferReturn(grant, 19999, routeId: route);
                Verify(await returned.Task.WaitAsync(TimeSpan.FromSeconds(3), ct) == route,
                    $"TLS mapped exit after {scenario} on a manual grant");
            }
            finally
            {
                a.ReturnOffered -= OnReturn;
                a.Return();
            }
            await Until(() => !b.Active, ct);
        }
        async Task<(ParcelResult Sent, ParcelResult Received)> Exchange(bool reverse, FileSource[] files,
            int cancelPercent = 0, bool slow = false, bool interrupt = false)
        {
            var (sender, receiver, output, incoming) = reverse ? (b, a, sendB, sendA) : (a, b, sendA, sendB);
            int route = reverse ? 2 : 1;
            var outbound = Start(sender, route);
            var inbound = await offered.Reader.ReadAsync(ct);
            if (outbound.Hello != inbound.Hello || inbound.Offset != 19999 || inbound.Track.RouteId != route ||
                inbound.Track.Side != Edge.Left) throw new InvalidOperationException("Wrong destination seam");
            long last = 0;
            using var cancel = ct.Register(() => sender.EndParcel(outbound, ParcelError.Timeout));
            void Observe(ParcelMeter meter)
            {
                if (meter.Done < last || meter.Done > meter.Total) throw new InvalidOperationException("Regressing progress");
                last = meter.Done;
                if (slow && last > 0 && last % (128 * mb) == 0) Thread.Sleep(2100);
                if (cancelPercent > 0 && last * 100 >= meter.Total * cancelPercent)
                {
                    if (interrupt) outbound.Stop.Cancel();
                    else receiver.EndParcel(inbound, ParcelError.Cancelled);
                }
            }
            var transmit = output.Run(outbound, files, port: busyPort);
            var read = incoming.Run(inbound, null, Observe, busyPort);
            await Task.WhenAll(transmit, read).WaitAsync(ct);
            if (read.Result.Batch != null && (outbound.Meter?.Done != last || last != files.Sum(f => f.Item.Length)))
                throw new InvalidOperationException("Progress mismatch");
            return (transmit.Result, read.Result);
        }

        try
        {
            static bool Reject(FileItem[] items, long free, ParcelError reason)
            {
                try { FileInbox.Validate(items, FileInbox.Maximum, free); return false; }
                catch (ParcelException ex) { return ex.Reason == reason; }
            }
            Verify(Reject([new("../bad", 0)], long.MaxValue, ParcelError.Invalid) &&
                Reject([new("CON.txt", 2)], long.MaxValue, ParcelError.Invalid) &&
                Reject([new("x.bin", long.MaxValue)], long.MaxValue, ParcelError.Limit) &&
                Reject([new("x", -1)], long.MaxValue, ParcelError.Invalid) &&
                Reject([new("x", 1)], FileInbox.Reserve, ParcelError.Space) &&
                FileInbox.Validate([new("x", 4096 * mb + 1)], FileInbox.Maximum, long.MaxValue) == 4096 * mb + 1,
                "64-bit sizes, free-space reserve, forbidden paths and file name checks");
            var original = Source(32 * mb + 1);
            b.SetInboxLimit(0);
            var denied = Start(a, 1);
            await Until(() => denied.Error != ParcelError.None, ct);
            Verify(denied.Error == ParcelError.Denied && !offered.Reader.TryPeek(out _), "disabled inbox rejects before any file channel");
            b.SetInboxLimit(32);
            var refusal = await Exchange(false, [original]);
            Verify(refusal.Received.Error == ParcelError.Limit && refusal.Sent.Error == ParcelError.Limit &&
                inbox.List().Length == 0, "receiver rejects oversize batch before content");
            b.SetInboxLimit(8192);
            foreach (int percent in new[] { 10, 90 })
            {
                int id = await a.RequestControl(null, 0).WaitAsync(ct);
                var cancelled = await Exchange(false, [original], percent);
                await ReturnAfterFile(id, 1, $"cancellation at {percent}%");
                Verify(cancelled.Received.Error == ParcelError.Cancelled && cancelled.Sent.Error != ParcelError.None &&
                    !Directory.EnumerateFileSystemEntries(folder).Any(), $"cancel at {percent}% removes only unfinished copies");
            }
            var interrupted = await Exchange(true, [original], 10, interrupt: true);
            Verify(interrupted.Received.Batch == null && !Directory.EnumerateFileSystemEntries(folder).Any() &&
                !a.IsClosed && !b.IsClosed, "interrupted file channel leaves control session available");
            var changed = original with { LastWrite = original.LastWrite.AddSeconds(-1) };
            var failed = await Exchange(false, [changed]);
            Verify(failed.Sent.Error == ParcelError.Changed && failed.Received.Batch == null, "modified source fails before transfer");
            foreach (bool reverse in new[] { false, true })
            {
                var transfer = Exchange(reverse, [original, FileSource.Inspect(empty), FileSource.Inspect(empty)]);
                int grant = a.Request();
                await Until(() => a.Active, ct);
                int count = input.Count;
                a.Send(Op.PixelMove, 5, 9);
                await Until(() => input.Count > count, ct);
                var result = await transfer;
                await ReturnAfterFile(grant, reverse ? 2 : 1, reverse ? "B to A2 copy" : "A1 to B copy");
                var restored = new FileInbox(folder).List().Single();
                var batch = result.Received.Batch!;
                Verify(grant > 0 && result.Sent.Error == ParcelError.None && batch.Paths.Length == 3 &&
                    restored.Paths.Length == 3 && Path.GetFileName(batch.Paths[2]) == "Пустой (2).txt" &&
                    new FileInfo(batch.Paths[1]).Length == 0 && File.ReadAllText(batch.Paths[0] + ":Zone.Identifier").Contains("ZoneId=3") &&
                    HashFile(file).SequenceEqual(HashFile(batch.Paths[0])),
                    $"TLS {(reverse ? "B to A2" : "A1 to B")} 32 MiB + 1, Unicode, empty, duplicates, zone, restart and concurrent input");
                using (var held = File.OpenRead(batch.Paths[0]))
                {
                    try { batch.RemoveCopy(batch.Paths[0]); throw new InvalidOperationException("Deleted an active file"); }
                    catch (IOException) { }
                }
                foreach (var path in batch.Paths) batch.RemoveCopy(path);
            }
            var corruptHeader = JsonSerializer.SerializeToUtf8Bytes(new FileItem[] { new("bad.bin", 0) });
            var bytes = new byte[4 + corruptHeader.Length + 34];
            BinaryPrimitives.WriteInt32BigEndian(bytes, corruptHeader.Length);
            corruptHeader.CopyTo(bytes, 4);
            using var corrupt = new MemoryStream(bytes);
            try { await FilePipe.Receive(corrupt, inbox, 32, _ => { }, ct); throw new InvalidOperationException("Bad hash accepted"); }
            catch (ParcelException ex) when (ex.Reason == ParcelError.Corrupt) { }
            Verify(!Directory.EnumerateFileSystemEntries(folder).Any(), "invalid SHA-256 never publishes a ready copy");
            var revoked = Start(a, 1);
            var receiving = await offered.Reader.ReadAsync(ct);
            b.SetAccess(Share.Send);
            await Until(() => revoked.Error != ParcelError.None, ct);
            Verify(receiving.Error == ParcelError.Denied && !a.Access.Send && b.Access.Send, "direction revocation stops the transfer without disabling reverse copies");
            b.SetAccess(Share.Both);
            await Until(() => a.Access.Send, ct);
            if (extended)
            {
                foreach (long size in new[] { 1024 * mb, 4096 * mb + 1 })
                {
                    var source = Source(size);
                    var digest = HashFile(file);
                    foreach (bool reverse in new[] { false, true })
                    {
                        bool slow = !reverse && size > 4096 * mb;
                        var duration = Stopwatch.StartNew();
                        var result = await Exchange(reverse, [source], slow: slow);
                        var batch = result.Received.Batch ?? throw new IOException($"File error {result.Sent.Error}/{result.Received.Error}");
                        Verify(result.Sent.Error == ParcelError.None && new FileInfo(batch.Paths[0]).Length == size &&
                            digest.SequenceEqual(HashFile(batch.Paths[0])) && (!slow || duration.Elapsed.TotalSeconds > 60),
                            $"TLS {(reverse ? "B to A" : "A to B")} {size} bytes in {duration.Elapsed.TotalSeconds:F1}s, SHA-256 matches");
                        batch.RemoveCopy(batch.Paths[0]);
                    }
                }
            }
        }
        finally
        {
            a.ParcelOffered -= Queue;
            b.ParcelOffered -= Queue;
            File.Delete(file);
            File.Delete(empty);
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
    }
}
