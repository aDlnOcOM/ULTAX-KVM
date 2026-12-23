using System.Net;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Ultax;

internal static partial class SelfTest
{
    private static async Task CheckTrust()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var profileA = Guid.NewGuid();
        var profileB = Guid.NewGuid();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        async Task RunPair(PairTrust a, PairTrust b, bool automatic, int version = 9, bool olderController = false)
        {
            using var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            using var sender = new TcpClient();
            await sender.ConnectAsync((IPEndPoint)server.LocalEndpoint, ct);
            using var receiver = await server.AcceptTcpClientAsync(ct);
            string? first = null, second = null;
            var left = Pairing.Authenticate(sender, true, idA,
                value => { first = value; return Task.FromResult(true); }, ct, olderController ? version : 15, idB, a);
            var right = Pairing.Authenticate(receiver, false, idB,
                value => { second = value; return Task.FromResult(true); }, ct, olderController ? 15 : version, idA, b);
            await Task.WhenAll(left, right);
            using var pairA = left.Result;
            using var pairB = right.Result;
            if (automatic != a.Automatic || automatic != b.Automatic || first != second ||
                automatic != (first == null) || !pairA.Stream.IsMutuallyAuthenticated || !pairB.Stream.IsMutuallyAuthenticated ||
                pairA.SupportsDesk != (version >= 10) || pairB.SupportsDesk != (version >= 10) ||
                pairA.SupportsFiles != (version >= 11) || pairB.SupportsFiles != (version >= 11) ||
                pairA.SupportsAdaptive != (version >= 12) || pairB.SupportsAdaptive != (version >= 12) ||
                pairA.SupportsMappedReturn != (version >= 13) || pairB.SupportsMappedReturn != (version >= 13) ||
                pairA.SupportsMediaRetry != (version >= 14) || pairB.SupportsMediaRetry != (version >= 14) ||
                pairA.SupportsParallelMedia != (version >= 15) || pairB.SupportsParallelMedia != (version >= 15))
                throw new InvalidOperationException("Unexpected trust or manual confirmation state.");
        }

        var a = new PairTrust(profileA) { Requested = true };
        var b = new PairTrust(profileB);
        await RunPair(a, b, false);
        Verify(a.Result == null && b.Result == null, "one-sided consent cannot store a trusted pair");
        a = new(profileA) { Requested = true };
        b = new(profileB) { Requested = true };
        await RunPair(a, b, false);
        Verify(a.Result != null && b.Result != null, "both peers must verify the code and opt in before saving trust");
        var path = Path.Combine(Path.GetTempPath(), $"ultax-{Guid.NewGuid():N}.json");
        var profiles = new Profiles { LocalId = idA };
        try
        {
            var key = profiles.Confirm(Guid.Empty, idB, "REMOTE", new(IPAddress.Parse("192.168.10.30"), Lan.Port),
                new(IPAddress.Parse("192.168.10.1"), 54001), true, new PortPlan(), a);
            profiles.Save(path);
            profiles = Profiles.Load(path);
            Verify(key == profileA && profiles.LastId == key && profiles.Items[key].ProtectedPair == a.Result,
                "first confirmed profile persists the Windows-protected envelope under its own ID");
        }
        finally { File.Delete(path); }
        var resumedA = new PairTrust(profiles.LastId, profiles.Items[profiles.LastId].ProtectedPair);
        var resumedB = new PairTrust(profileB, b.Result, true);
        await RunPair(resumedA, resumedB, true, 10);
        await RunPair(resumedA, resumedB, true, 11);
        await RunPair(resumedA, resumedB, true, 12);
        await RunPair(resumedA, resumedB, true, 12, olderController: true);
        await RunPair(resumedA, resumedB, true, 13);
        await RunPair(resumedA, resumedB, true, 13, olderController: true);
        await RunPair(resumedA, resumedB, true, 14);
        await RunPair(resumedA, resumedB, true, 14, olderController: true);
        await RunPair(resumedA, resumedB, true, 15);
        Verify(resumedA.Automatic && resumedB.Automatic,
            "both role orders negotiate only shared capabilities across protocols 12 through 15");
        Verify(resumedA.Result == a.Result && resumedB.Result == b.Result,
            "matching Windows-protected credentials resume a mutual TLS pair without prompting");
        Verify(resumedA.Restore(idA, idB, false) == null && resumedA.Restore(idA, Guid.NewGuid(), true) == null &&
            new PairTrust(Guid.NewGuid(), a.Result).Restore(idA, idB, true) == null,
            "trust cannot follow a copied profile, opposite role or another computer");
        byte[] bytes = Convert.FromBase64String(a.Result!);
        bytes[^1] ^= 1;
        var changed = new PairTrust(profileA, Convert.ToBase64String(bytes));
        CryptographicOperations.ZeroMemory(bytes);
        await RunPair(changed, new(profileB, b.Result), false);
        Verify(changed.NeedsReview && changed.Result == null, "unreadable saved credential requires a new manual comparison");
        var revokedPartner = new PairTrust(profileA, a.Result);
        await RunPair(revokedPartner, new(profileB), false);
        Verify(revokedPartner.NeedsReview && revokedPartner.Result == null,
            "revocation on one computer invalidates unattended pairing on both computers");
        var legacy = new PairTrust(profileA, a.Result);
        await RunPair(legacy, new(profileB, b.Result), false, 8);
        Verify(!legacy.CanOffer && legacy.Result == null, "protocol 8 still requires an interactive code");
        using var background = new TcpListener(IPAddress.Loopback, 0);
        background.Start();
        using var caller = new TcpClient();
        await caller.ConnectAsync((IPEndPoint)background.LocalEndpoint, ct);
        using var target = await background.AcceptTcpClientAsync(ct);
        bool prompted = false;
        var stranger = Pairing.Authenticate(caller, true, idA, _ => { prompted = true; return Task.FromResult(true); }, ct);
        var guarded = Pairing.Authenticate(target, false, idB, _ =>
        {
            prompted = true;
            return Task.FromResult(true);
        }, ct, expected: idA, trust: new PairTrust(profileB, b.Result, true));
        try { await Task.WhenAll(stranger, guarded); }
        catch (Exception) when (guarded.Exception?.GetBaseException() is UnexpectedDevice) { }
        Verify(!prompted && !stranger.IsCompletedSuccessfully && guarded.Exception?.GetBaseException() is UnexpectedDevice,
            "background listener refuses a different certificate before requesting consent or granting access");
    }
}
