using System.IO;

namespace Ultax;

// Remainders belong to one screen, speed and input mode. Never apply them to
// an entry/return position or the first movement on a different display.
internal sealed class MonitorMotion
{
    private long previous;
    private int percent, remainderX, remainderY;
    private Op mode;

    internal void Reset()
    {
        percent = remainderX = remainderY = 0;
    }

    internal static long At(ScreenSpec[] screens, int x, int y)
    {
        foreach (var screen in screens)
            if (x >= screen.X && y >= screen.Y && x < screen.X + screen.Width && y < screen.Y + screen.Height)
                return screen.Token;
        return 0;
    }

    internal Frame Scale(Frame move, long token, int value)
    {
        if (move.Kind is not (Op.Move or Op.PixelMove) || move.X is < -8192 or > 8192 ||
            move.Y is < -8192 or > 8192 || value is < 25 or > 200) throw new InvalidDataException();
        if (token != previous || value != percent || move.Kind != mode)
        {
            Reset();
            previous = token;
            percent = value;
            mode = move.Kind;
        }
        int x = move.X * value + remainderX, y = move.Y * value + remainderY;
        remainderX = x % 100;
        remainderY = y % 100;
        return move with { X = Math.Clamp(x / 100, -8192, 8192), Y = Math.Clamp(y / 100, -8192, 8192) };
    }
}

internal sealed partial class Link
{
    private readonly MonitorMotion motion = new();
    private readonly Dictionary<long, int> receivedSpeeds = [];
    private int defaultSpeed = 100, sentVersion;
    private int[] sentSpeeds = [];

    // Only the controller can configure the movement it sends during a grant.
    // Screen numbers and inventory order can both change on docking.
    internal void ConfigurePointer(int fallback, IReadOnlyDictionary<long, int> speeds)
    {
        lock (gate)
        {
            if (!controller || closed || !SupportsAdaptive) return;
            if (defaultSpeed != fallback)
            {
                defaultSpeed = fallback;
                Queue(new(Op.PointerSpeed, 1, -1, fallback));
            }
            if (peerScreens == null) return;
            if (sentVersion != peerVersion)
            {
                sentVersion = peerVersion;
                sentSpeeds = new int[peerScreens.Length];
            }
            for (int i = 0; i < peerScreens.Length; ++i)
            {
                int value = speeds.GetValueOrDefault(peerScreens[i].Token);
                if (sentSpeeds[i] == value) continue;
                sentSpeeds[i] = value;
                Queue(new(Op.PointerSpeed, peerVersion, i, value));
            }
        }
    }

    private void ReceivePointer(Frame packet)
    {
        if (!SupportsAdaptive || controller || packet.Y != 0 && packet.Y is < 25 or > 200)
            throw new InvalidDataException("Invalid pointer settings.");
        if (packet.X == -1 && packet.Id == 1 && packet.Y != 0)
        {
            defaultSpeed = packet.Y;
            return;
        }
        if (packet.X is < 0 or >= 32) throw new InvalidDataException();
        if (packet.Id < localVersion) return;
        if (packet.Id != localVersion || localScreens == null || packet.X >= localScreens.Length)
            throw new InvalidDataException("Invalid monitor index.");
        long token = localScreens[packet.X].Token;
        if (packet.Y == 0) receivedSpeeds.Remove(token);
        else receivedSpeeds[token] = packet.Y;
    }

    private Frame ScalePointer(Frame packet)
    {
        long token = receivedSpeeds.Count != 0 && localScreens != null && input.Position is { } point
            ? MonitorMotion.At(localScreens, point.X, point.Y) : 0;
        return motion.Scale(packet, token, receivedSpeeds.GetValueOrDefault(token, defaultSpeed));
    }
}
