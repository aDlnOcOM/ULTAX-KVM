using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Ultax;

internal sealed record SoundDevice(string Id, string Name, bool Default);

internal static class Wasapi
{
    private const string Library = "UltaxAudio.dll";
    private delegate void OutputCallback([MarshalAs(UnmanagedType.LPWStr)] string id,
        [MarshalAs(UnmanagedType.LPWStr)] string name, int primary);
    [DllImport(Library)] private static extern int UltaxOutputs(OutputCallback callback);
    [DllImport(Library)] internal static extern int UltaxAudioOpen([MarshalAs(UnmanagedType.LPWStr)] string id, int send, out nint port);
    [DllImport(Library)] internal static extern int UltaxAudioClose(nint port);
    [DllImport(Library)] internal static extern int UltaxAudioRead(nint port, [Out] short[] samples, int capacity);
    [DllImport(Library)] internal static extern int UltaxAudioSpace(nint port);
    [DllImport(Library)] internal static extern int UltaxAudioWrite(nint port, short[] samples, int frames);
    [DllImport(Library)] internal static extern int UltaxAudioCheck();
    [DllImport(Library)] internal static extern int UltaxAudioProbe([MarshalAs(UnmanagedType.LPWStr)] string id);

    internal static SoundDevice[] List()
    {
        var items = new List<SoundDevice>();
        if (UltaxOutputs((id, name, primary) => items.Add(new(id, name, primary != 0))) < 0)
            throw new AudioFailure(-1);
        return items.OrderByDescending(x => x.Default).ThenBy(x => x.Name).ToArray();
    }
}

internal sealed class AudioFailure(int status) : Exception(status switch
{
    -3 => "Для передачи нужен один локальный сеанс Windows.",
    -2 => "Windows не поддерживает формат выбранного устройства.",
    _ => "Устройство недоступно. Обновите список и выберите выход."
});

// Stereo PCM16 at 48 kHz. Startup at 20 ms, cap at 60 ms. A small change
// to the consumption rate keeps independent endpoint clocks from drifting apart.
internal sealed class Playout
{
    internal const int Packet = 240, Start = 4 * Packet, Capacity = 12 * Packet;
    private readonly short[] ring = new short[Capacity * 2];
    private readonly object gate = new();
    private int head, count, missed;
    private bool started;
    private double fraction, gain;
    private float lastLeft, lastRight;
    internal int Buffered { get { lock (gate) return count; } }
    internal int Missed => Volatile.Read(ref missed);

    internal void Reset()
    {
        lock (gate)
        {
            started = false;
            head = count = 0;
            fraction = 0;
        }
    }

    internal void Push(ReadOnlySpan<short> input)
    {
        if (input.Length != Packet * 2) throw new InvalidDataException();
        lock (gate)
        {
            if (count + Packet > Capacity)
            {
                head = (head + count - Start) % Capacity;
                count = Start;
                ++missed;
            }
            int start = (head + count) % Capacity;
            int first = Math.Min(Packet, Capacity - start) * 2;
            input[..first].CopyTo(ring.AsSpan(start * 2));
            input[first..].CopyTo(ring);
            count += Packet;
        }
    }

    internal void Render(Span<short> samples, int volume)
    {
        lock (gate)
        {
            if (!started && count >= Start) started = true;
            double target = Math.Clamp(volume, 0, 100) / 100.0;
            double step = 1 + Math.Clamp((count - Start - Packet) / 480000.0, -.002, .002);
            for (int i = 0; i < samples.Length; i += 2)
            {
                if (started && count >= 2)
                {
                    int next = ((head + 1) % Capacity) * 2;
                    int index = head * 2;
                    float blend = (float)fraction;
                    lastLeft = ring[index] + (ring[next] - ring[index]) * blend;
                    lastRight = ring[index+1] + (ring[next+1] - ring[index+1]) * blend;
                    gain += Math.Clamp(target - gain, -1.0/240, 1.0/240);
                    fraction += step;
                    int consume = (int)fraction;
                    head = (head + consume) % Capacity;
                    count -= consume;
                    fraction -= consume;
                }
                else
                {
                    if (started) { ++missed; started = false; fraction = 0; count = 0; }
                    gain = Math.Max(0, gain - 1.0/240);
                }
                samples[i] = (short)Math.Clamp(lastLeft * gain, short.MinValue, short.MaxValue);
                samples[i+1] = (short)Math.Clamp(lastRight * gain, short.MinValue, short.MaxValue);
            }
        }
    }
}

internal sealed class AudioStream
{
    private const int Header = 16, Bytes = Playout.Packet * 4;
    private readonly Playout player = new();
    private readonly Channel<byte[]> packets;
    private int dropped, seq;
    private long peakAt;
    private int peak;
    private long previousTime, previousArrival;
    private long bestDelay = long.MaxValue;
    private long? lateSince;
    private long lateMinimum = long.MaxValue;
    private int lastSeq;
    internal volatile int Volume = 70;
    internal volatile bool Muted;
    internal volatile bool Started;
    internal int Drops => Volatile.Read(ref dropped) + player.Missed;
    internal int BufferMs => player.Buffered / 48;
    internal void Fill(Span<short> output)
    {
        player.Render(output, Muted ? 0 : Volume);
        Meter(output);
    }
    internal int Peak => Now - Volatile.Read(ref peakAt) < 180 ? Volatile.Read(ref peak) : 0;
    internal static long Now => (long)Stopwatch.GetElapsedTime(0).TotalMilliseconds;

    internal AudioStream()
    {
        packets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleWriter = true, SingleReader = true
        }, _ => Interlocked.Increment(ref dropped));
    }

    private void Meter(ReadOnlySpan<short> data)
    {
        int high = 0;
        foreach (short sample in data) high = Math.Max(high, Math.Abs((int)sample));
        Volatile.Write(ref peak, high * 100 / 32768);
        Volatile.Write(ref peakAt, Now);
    }

    internal void Enqueue(ReadOnlySpan<short> samples, long timestamp)
    {
        if (!samples.IsEmpty && samples.Length != Playout.Packet * 2) throw new InvalidDataException();
        var packet = new byte[Header + samples.Length * 2];
        BinaryPrimitives.WriteInt32BigEndian(packet, ++seq);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(4), packet.Length - Header);
        BinaryPrimitives.WriteInt64BigEndian(packet.AsSpan(8), timestamp);
        MemoryMarshal.AsBytes(samples).CopyTo(packet.AsSpan(Header));
        packets.Writer.TryWrite(packet);
    }

    internal async Task Send(Stream stream, CancellationToken ct)
    {
        while (await packets.Reader.WaitToReadAsync(ct))
        {
            while (packets.Reader.TryRead(out var packet))
            {
                if (Now - BinaryPrimitives.ReadInt64BigEndian(packet.AsSpan(8)) > 80)
                {
                    Interlocked.Increment(ref dropped);
                    continue;
                }
                await stream.WriteAsync(packet, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    internal void Accept(byte[] header, byte[] data, long arrival)
    {
        int id = BinaryPrimitives.ReadInt32BigEndian(header);
        long stamp = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8));
        if (id <= lastSeq || stamp < 0 || stamp < previousTime) throw new InvalidDataException("Bad audio clock.");
        bool gap = lastSeq != 0 && (id != lastSeq + 1 || arrival - previousArrival > 100);
        if (gap) player.Reset();
        if (lastSeq != 0 && id != lastSeq + 1) Interlocked.Increment(ref dropped);
        long delay = arrival - stamp;
        // Compare relative delay; the PCs need not share wall-clock time.
        if (lastSeq == 0 || delay < bestDelay) bestDelay = delay;
        else if (stamp / 1000 != previousTime / 1000) ++bestDelay;
        previousTime = stamp;
        previousArrival = arrival;
        lastSeq = id;
        if (delay - bestDelay > 80)
        {
            lateSince ??= arrival;
            lateMinimum = Math.Min(lateMinimum, delay);
            // A persistent change in network latency needs a new baseline.
            // Do not replay packets arriving in a burst after a TCP stall.
            if (arrival - lateSince >= 500)
            {
                bestDelay = lateMinimum;
                player.Reset();
                lateSince = null;
                lateMinimum = long.MaxValue;
            }
            if (data.Length > 0) Interlocked.Increment(ref dropped);
            return;
        }
        lateSince = null;
        lateMinimum = long.MaxValue;
        if (data.Length == 0) return;
        player.Push(MemoryMarshal.Cast<byte, short>(data));
    }

    internal async Task Receive(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[Header], pcm = new byte[Bytes];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (true)
        {
            deadline.CancelAfter(2500);
            await stream.ReadExactlyAsync(header, deadline.Token);
            int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
            if (length is not (0 or Bytes)) throw new InvalidDataException("Bad audio block length.");
            if (length != 0) await stream.ReadExactlyAsync(pcm, deadline.Token);
            Accept(header, length == 0 ? [] : pcm, Now);
        }
    }

    private static int Check(int status) => status < 0 ? throw new AudioFailure(status) : status;

    private void Pump(string device, bool send, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Check(Wasapi.UltaxAudioOpen(device, send ? 1 : 0, out nint port));
        try
        {
            var data = new short[16384];
            int pending = 0;
            long last = Now;
            Started = true;
            while (!ct.IsCancellationRequested)
            {
                if (!send)
                {
                    int space = Check(Wasapi.UltaxAudioSpace(port));
                    if (space == 0) continue;
                    var output = data.AsSpan(0, space * 2);
                    Fill(output);
                    ct.ThrowIfCancellationRequested();
                    Check(Wasapi.UltaxAudioWrite(port, data, space));
                    continue;
                }

                // Reserve one unfinished block across capture calls.
                int frames = Check(Wasapi.UltaxAudioRead(port, data, data.Length / 2));
                ct.ThrowIfCancellationRequested();
                long now = Now;
                if (frames == 0)
                {
                    if (now - last >= 250) { Enqueue([], now); last = now; pending = 0; }
                    continue;
                }
                if (now - last > 80) pending = 0;
                last = now;
                var input = data.AsSpan(0, frames * 2);
                Meter(input);
                while (!input.IsEmpty)
                {
                    int amount = Math.Min(partialBlock.Length - pending, input.Length);
                    input[..amount].CopyTo(partialBlock.AsSpan(pending));
                    pending += amount;
                    input = input[amount..];
                    if (pending == partialBlock.Length)
                    {
                        Enqueue(partialBlock, now);
                        pending = 0;
                    }
                }
            }
        }
        finally
        {
            Started = false;
            Wasapi.UltaxAudioClose(port);
            Array.Clear(partialBlock);
        }
    }

    private readonly short[] partialBlock = new short[Playout.Packet * 2];

    internal async Task Run(Stream stream, string device, bool send, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = stop.Token;
        var io = send ? Send(stream, ct) : Receive(stream, ct);
        var pump = Task.Factory.StartNew(() => Pump(device, send, ct), ct,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try { await await Task.WhenAny(io, pump); }
        finally
        {
            stop.Cancel();
            stream.Dispose();
            try { await Task.WhenAll(io, pump); }
            catch (Exception) when (ct.IsCancellationRequested) { }
        }
    }
}
