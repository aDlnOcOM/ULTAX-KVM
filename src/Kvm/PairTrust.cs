using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Ultax;

// One attempt, one profile. Only the DPAPI-protected envelope is persisted.
// Plain PKCS#12 data is owned by the handshake and cleared when it completes.
internal sealed class PairTrust(Guid profileId, string? saved = null, bool requireKnown = false)
{
    internal Guid ProfileId => profileId;
    internal bool RequireKnown => requireKnown;
    internal bool CanOffer { get; set; }
    internal bool Requested { get; set; }
    internal bool Automatic { get; set; }
    internal bool NeedsReview => saved != null && !Automatic;
    internal bool FailedToSave { get; private set; }
    internal string? Result { get; private set; }

    private byte[] Context(Guid local, Guid remote, bool controller)
    {
        var context = new byte[49];
        profileId.TryWriteBytes(context);
        local.TryWriteBytes(context.AsSpan(16));
        remote.TryWriteBytes(context.AsSpan(32));
        context[48] = controller ? (byte)1 : (byte)0;
        return context;
    }

    internal byte[]? Restore(Guid local, Guid expected, bool controller)
    {
        if (saved == null || profileId == Guid.Empty || expected == Guid.Empty) return null;
        try
        {
            return ProtectedData.Unprotect(Convert.FromBase64String(saved),
                Context(local, expected, controller), DataProtectionScope.CurrentUser);
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { return null; }
    }

    internal void Commit(Guid local, Guid remote, bool controller, byte[] envelope, byte[] peer)
    {
        if (Automatic) { Result = saved; return; }
        peer.CopyTo(envelope, 0);
        try
        {
            Result = Convert.ToBase64String(ProtectedData.Protect(envelope,
                Context(local, remote, controller), DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException) { FailedToSave = true; }
    }
}

internal static partial class Pairing
{
    private sealed class HandshakeIdentity : IDisposable
    {
        private const int PinLength = 32;
        internal byte[] Envelope { get; private set; } = [];
        private bool restored;

        internal X509Certificate2 Load(PairTrust? trust, Guid local, Guid expected, bool controller)
        {
            var saved = trust?.Restore(local, expected, controller);
            if (saved != null)
            {
                Envelope = saved;
                try
                {
                    if (saved.Length > PinLength)
                    {
                        var cert = Import();
                        if (cert.HasPrivateKey && cert.NotBefore <= DateTime.Now && cert.NotAfter > DateTime.Now.AddMinutes(1))
                        {
                            restored = true;
                            return cert;
                        }
                        cert.Dispose();
                    }
                }
                catch (CryptographicException) { }
                CryptographicOperations.ZeroMemory(saved);
            }
            var pfx = Identity(trust != null);
            try
            {
                Envelope = new byte[PinLength + pfx.Length];
                pfx.CopyTo(Envelope, PinLength);
                return Import();
            }
            finally { CryptographicOperations.ZeroMemory(pfx); }
        }

        private X509Certificate2 Import() => X509CertificateLoader.LoadPkcs12(Envelope.AsSpan(PinLength),
            ReadOnlySpan<char>.Empty, X509KeyStorageFlags.UserKeySet);

        internal bool Matches(byte[] pin) => restored &&
            CryptographicOperations.FixedTimeEquals(pin, Envelope.AsSpan(0, PinLength));

        public void Dispose() => CryptographicOperations.ZeroMemory(Envelope);
    }

    // Both ends exchange a decision inside the mutually authenticated TLS stream.
    // A negative vote always falls back to an interactive comparison.
    private static async Task<bool> BothAgree(SslStream stream, bool local, CancellationToken token)
    {
        byte[] answer = [local ? (byte)1 : (byte)0];
        await stream.WriteAsync(answer, token);
        await stream.ReadExactlyAsync(answer, token);
        if (answer[0] > 1) throw new AuthenticationException("Invalid pairing decision.");
        return local && answer[0] == 1;
    }
}
