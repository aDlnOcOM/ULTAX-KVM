using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Ultax;

internal sealed record ConnectedPeer(TcpClient Socket, PairedConnection Pair) : IDisposable
{
    internal IPEndPoint Local => (IPEndPoint)Socket.Client.LocalEndPoint!;
    internal IPEndPoint Remote => (IPEndPoint)Socket.Client.RemoteEndPoint!;
    public void Dispose() { Pair.Dispose(); Socket.Dispose(); }
}

internal static partial class Lan
{
    // Keep the selected socket bound. A separate availability check races with
    // other applications starting a listener on the same address.
    internal static TcpListener Listen(IPAddress ip, IReadOnlyList<int> ports)
    {
        SocketException? failure = null;
        foreach (int port in ports)
        {
            var listener = new TcpListener(ip, port);
            try
            {
                listener.ExclusiveAddressUse = true;
                listener.Start(1);
                return listener;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                listener.Dispose();
                failure = e;
            }
            catch { listener.Dispose(); throw; }
        }
        throw failure ?? new SocketException((int)SocketError.AddressAlreadyInUse);
    }

    internal static async Task<ConnectedPeer> Establish(IPAddress ip, bool controller, IPAddress? local,
        PortPlan plan, int preferred, Guid device, Guid expected, Func<string, Task<bool>> confirm,
        Action<IPEndPoint> progress, CancellationToken ct, PairTrust? trust = null)
    {
        if (!Private(ip) || local != null && !Private(local)) throw new InvalidDataException();
        if (!controller)
        {
            TcpClient client;
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
            using (var listener = Listen(ip, plan.Candidates(plan.Primary)))
            {
                if (trust?.RequireKnown != true) wait.CancelAfter(TimeSpan.FromMinutes(2));
                progress((IPEndPoint)listener.LocalEndpoint);
                while (true)
                {
                    client = await listener.AcceptTcpClientAsync(wait.Token);
                    if (client.Client.RemoteEndPoint is IPEndPoint peer && Private(peer.Address)) break;
                    client.Dispose();
                }
            }
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(70));
                var pair = await Pairing.Authenticate(client, false, device, confirm, deadline.Token, expected: expected, trust: trust);
                return new(client, pair);
            }
            catch { client.Dispose(); throw; }
        }

        return await Dial(ip, local, plan.DialOrder(preferred), device, expected, confirm, progress, ct, trust);
    }

    internal static async Task<ConnectedPeer> Dial(IPAddress ip, IPAddress? local, int[] ports, Guid device,
        Guid expected, Func<string, Task<bool>> confirm, Action<IPEndPoint> progress, CancellationToken ct, PairTrust? trust = null)
    {
        bool timedOut = false;
        foreach (int port in ports)
        {
            ct.ThrowIfCancellationRequested();
            var endpoint = new IPEndPoint(ip, port);
            progress(endpoint);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            var socket = new TcpClient(AddressFamily.InterNetwork);
            bool verifying = false, handoff = false;
            try
            {
                if (local != null) socket.Client.Bind(new IPEndPoint(local, 0));
                await socket.ConnectAsync(endpoint, deadline.Token);
                var pair = await Pairing.Authenticate(socket, true, device, code =>
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    verifying = true;
                    deadline.CancelAfter(TimeSpan.FromSeconds(70));
                    return confirm(code);
                }, deadline.Token, expected: expected, trust: trust);
                handoff = true;
                return new(socket, pair);
            }
            // Never retry after a certificate failure, ID mismatch or operator decision.
            catch (SocketException e) when (!verifying && e.SocketErrorCode == SocketError.ConnectionRefused) { }
            catch (OperationCanceledException) when (!verifying && !ct.IsCancellationRequested && deadline.IsCancellationRequested)
            { timedOut = true; }
            finally { if (!handoff) socket.Dispose(); }
        }
        ct.ThrowIfCancellationRequested();
        if (timedOut) throw new TimeoutException();
        throw new SocketException((int)SocketError.ConnectionRefused);
    }
}
