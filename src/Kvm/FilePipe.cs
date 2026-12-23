using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ultax;

internal enum ParcelError { None, Cancelled, Denied, Busy, Invalid, Changed, Limit, Space, Corrupt, Timeout, Connection, Storage, Layout, Port }

internal sealed class ParcelException(ParcelError reason) : IOException
{
    internal ParcelError Reason => reason;
}

internal sealed record ParcelMeter(string Name, int Count, long Done, long Total);

internal static class FilePipe
{
    private const int BufferSize = 128 * 1024;
    private const int Window = 1024 * 1024;
    private const int MaxHeader = 65536;
    internal static readonly TimeSpan Idle = TimeSpan.FromSeconds(30);

    private static async Task Reply(Stream channel, ParcelError status, CancellationToken ct) =>
        await channel.WriteAsync(new[] { (byte)status }, ct);

    private static async Task Confirm(Stream channel, byte[] reply, CancellationToken ct)
    {
        await channel.ReadExactlyAsync(reply, ct);
        var status = (ParcelError)reply[0];
        if (!Enum.IsDefined(status)) throw new ParcelException(ParcelError.Invalid);
        if (status != ParcelError.None) throw new ParcelException(status);
    }

    internal static async Task Send(Stream channel, FileSource[] sources, Action<ParcelMeter> update, CancellationToken token)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(Idle);
        var ct = idle.Token;
        var items = sources.Select(s => s.Item).ToArray();
        long total = FileInbox.Validate(items, FileInbox.Maximum, long.MaxValue);
        foreach (var source in sources) source.Check();
        var header = JsonSerializer.SerializeToUtf8Bytes(items);
        if (header.Length > MaxHeader) throw new ParcelException(ParcelError.Invalid);
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, header.Length);
        update(new(items[0].Name, items.Length, 0, total));
        await channel.WriteAsync(length, ct);
        await channel.WriteAsync(header, ct);
        byte[] reply = new byte[1];
        await Confirm(channel, reply, ct);
        var buffer = new byte[BufferSize];
        long done = 0;
        foreach (var source in sources)
        {
            source.Check();
            await using var file = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (file.Length != source.Item.Length) throw new ParcelException(ParcelError.Changed);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long remaining = file.Length;
            while (remaining > 0)
            {
                int size = (int)Math.Min(remaining, Window);
                for (int offset = 0; offset < size; offset += BufferSize)
                {
                    var block = buffer.AsMemory(0, Math.Min(size - offset, BufferSize));
                    await file.ReadExactlyAsync(block, ct);
                    hash.AppendData(block.Span);
                    await channel.WriteAsync(block, ct);
                    idle.CancelAfter(Idle);
                }
                // The progress displayed on A and B is the number of bytes written on the receiver.
                await Confirm(channel, reply, ct);
                idle.CancelAfter(Idle);
                remaining -= size;
                done += size;
                update(new(source.Item.Name, sources.Length, done, total));
            }
            source.Check();
            await channel.WriteAsync(hash.GetHashAndReset(), ct);
            await Confirm(channel, reply, ct);
            idle.CancelAfter(Idle);
        }
        await Confirm(channel, reply, ct);
    }

    internal static async Task<FileBatch> Receive(Stream channel, FileInbox inbox, int limit,
        Action<ParcelMeter> update, CancellationToken token)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(Idle);
        var ct = idle.Token;
        try
        {
            var length = new byte[4];
            await channel.ReadExactlyAsync(length, ct);
            int count = BinaryPrimitives.ReadInt32BigEndian(length);
            if (count is < 1 or > MaxHeader) throw new ParcelException(ParcelError.Invalid);
            var header = new byte[count];
            await channel.ReadExactlyAsync(header, ct);
            FileItem[] items;
            try { items = JsonSerializer.Deserialize<FileItem[]>(header) ?? throw new ParcelException(ParcelError.Invalid); }
            catch (JsonException) { throw new ParcelException(ParcelError.Invalid); }
            using var batch = inbox.Prepare(items, limit);
            update(new(items[0].Name, items.Length, 0, batch.Total));
            await Reply(channel, ParcelError.None, ct);
            var buffer = new byte[BufferSize];
            var digest = new byte[32];
            long done = 0;
            for (int i = 0; i < items.Length; ++i)
            {
                var item = items[i];
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var output = batch.Create(i, item.Length))
                {
                    long remaining = item.Length;
                    while (remaining > 0)
                    {
                        int size = (int)Math.Min(remaining, Window);
                        for (int offset = 0; offset < size; offset += BufferSize)
                        {
                            var block = buffer.AsMemory(0, Math.Min(size - offset, BufferSize));
                            await channel.ReadExactlyAsync(block, ct);
                            await output.WriteAsync(block, ct);
                            idle.CancelAfter(Idle);
                            hash.AppendData(block.Span);
                        }
                        await output.FlushAsync(ct);
                        idle.CancelAfter(Idle);
                        remaining -= size;
                        done += size;
                        update(new(item.Name, items.Length, done, batch.Total));
                        await Reply(channel, ParcelError.None, ct);
                    }
                    await channel.ReadExactlyAsync(digest, ct);
                    if (output.Length != item.Length || !CryptographicOperations.FixedTimeEquals(digest, hash.GetHashAndReset()))
                        throw new ParcelException(ParcelError.Corrupt);
                }
                await batch.Mark(i, ct);
                await Reply(channel, ParcelError.None, ct);
                idle.CancelAfter(Idle);
            }
            var committed = batch.Commit(ct);
            // Once the folder is visible it remains available even if the final acknowledgement is lost.
            try { await Reply(channel, ParcelError.None, ct); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
            return committed;
        }
        catch (ParcelException error)
        {
            try { await Reply(channel, error.Reason, ct); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
            throw;
        }
    }
}
