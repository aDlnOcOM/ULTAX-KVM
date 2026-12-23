namespace Ultax;

// Single network reader. Never wait for room on a Windows input thread.
// A frame that has left this queue is immutable, even during a slow TLS write.
internal sealed class OutboundFrames
{
    internal const int Capacity = 512;
    internal const int InputLimit = Capacity - 16;
    private readonly Frame[] ring = new Frame[Capacity];
    private int start, count, merged;
    private bool completed;
    private TaskCompletionSource<bool>? ready;

    internal int Count => Volatile.Read(ref count);
    internal static bool IsInput(Op op) => op is Op.Move or Op.PixelMove or Op.Key or Op.Button or Op.Wheel;

    internal bool TryWrite(Frame item)
    {
        lock (ring)
        {
            if (completed) return false;
            if (count > 0 && item.Kind == Op.PixelMove && merged < 16)
            {
                ref var tail = ref ring[(start + count - 1) % Capacity];
                if (tail.Joins(item))
                {
                    tail = tail with { X = tail.X + item.X, Y = tail.Y + item.Y };
                    merged++;
                    return true;
                }
            }
            if (count >= (IsInput(item.Kind) ? InputLimit : Capacity)) return false;
            ring[(start + count) % Capacity] = item;
            count++;
            merged = 1;
            ready?.TrySetResult(true);
            ready = null;
            return true;
        }
    }

    internal ValueTask<bool> WaitToReadAsync()
    {
        lock (ring)
        {
            if (count != 0 || completed) return new(count != 0);
            ready ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new(ready.Task);
        }
    }

    internal bool TryRead(out Frame item)
    {
        lock (ring)
        {
            if (count == 0) { item = default; return false; }
            item = ring[start];
            ring[start] = default;
            start = (start + 1) % Capacity;
            count--;
            return true;
        }
    }

    // Abort one grant as a whole. A partial backlog could deliver a late click
    // or lose a button-up. The following Release clears any input already sent.
    internal void DiscardInput(int grant)
    {
        lock (ring)
        {
            int kept = 0;
            for (int i = 0; i < count; ++i)
            {
                var item = ring[(start + i) % Capacity];
                if (item.Id == grant && IsInput(item.Kind)) continue;
                ring[(start + kept++) % Capacity] = item;
            }
            for (int i = kept; i < count; i++) ring[(start + i) % Capacity] = default;
            count = kept;
            merged = 16;
        }
    }

    internal void Complete()
    {
        lock (ring)
        {
            completed = true;
            Array.Clear(ring);
            count = 0;
            ready?.TrySetResult(false);
            ready = null;
        }
    }
}
