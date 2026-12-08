using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Charta.Signing;

namespace Charta.PDFFiller.Tests.Signing;

/// <summary>
/// A throw-away signer for the real-signature fixtures: a self-signed RSA-2048 certificate created in memory and an
/// <see cref="IPdfSigner"/> built from it with <see cref="PdfSigners.FromCertificate"/> (detached CMS, SHA-256). The key is
/// loaded ephemerally (<see cref="X509KeyStorageFlags.EphemeralKeySet"/>), so nothing touches the user's certificate store.
/// </summary>
internal static class FixtureSigner
{
    private static readonly Lazy<X509Certificate2> LazyCertificate = new(CreateCertificate);

    private static readonly Lazy<IPdfSigner> LazySigner = new(() => PdfSigners.FromCertificate(LazyCertificate.Value));

    /// <summary>The self-signed certificate (subject <c>CN=Charta Test Signer</c>), with its private key.</summary>
    public static X509Certificate2 Certificate => LazyCertificate.Value;

    /// <summary>The signer; <see cref="IPdfSigner.ReserveBytes"/> is 16384.</summary>
    public static IPdfSigner Signer => LazySigner.Value;

    private static X509Certificate2 CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Charta Test Signer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));

        // Round trip through an in-memory PKCS#12 so the key is usable for signing. macOS does not support
        // ephemeral key sets; there the default flags keep the key in memory as well (no keychain import).
        const string password = "charta-fixture";
        var pfx = created.Export(X509ContentType.Pfx, password);
        var flags = OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
        return X509CertificateLoader.LoadPkcs12(pfx, password, flags);
    }
}
