using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;

namespace Charta.PDFFiller.Tests.Signing;

/// <summary>
/// Decides whether a signature test may be skipped because THIS PLATFORM cannot use the algorithms of a CMS (a non-Windows
/// crypto stack refusing a legacy digest, for instance). Only that is a reason to skip: a CMS that does not decode, a
/// file without a signature or a signature that fails with supported algorithms all return null here, so the test runs
/// and can fail. The platform predicates are injectable so the decision logic is itself tested.
/// </summary>
internal static class LegacyAlgorithmProbe
{
    // rsaEncryption and sha1/sha256/sha384/sha512WithRSAEncryption (RSA PKCS#1 v1.5).
    private static readonly HashSet<string> RsaSignatures = new(StringComparer.Ordinal)
    {
        "1.2.840.113549.1.1.1", "1.2.840.113549.1.1.5", "1.2.840.113549.1.1.11", "1.2.840.113549.1.1.12", "1.2.840.113549.1.1.13",
    };

    private static readonly Dictionary<string, HashAlgorithmName> Digests = new(StringComparer.Ordinal)
    {
        ["1.3.14.3.2.26"] = HashAlgorithmName.SHA1,
        ["2.16.840.1.101.3.4.2.1"] = HashAlgorithmName.SHA256,
        ["2.16.840.1.101.3.4.2.2"] = HashAlgorithmName.SHA384,
        ["2.16.840.1.101.3.4.2.3"] = HashAlgorithmName.SHA512,
    };

    // The digest a sha*WithRSAEncryption OID names.
    private static readonly Dictionary<string, HashAlgorithmName> SignatureHashes = new(StringComparer.Ordinal)
    {
        ["1.2.840.113549.1.1.5"] = HashAlgorithmName.SHA1,
        ["1.2.840.113549.1.1.11"] = HashAlgorithmName.SHA256,
        ["1.2.840.113549.1.1.12"] = HashAlgorithmName.SHA384,
        ["1.2.840.113549.1.1.13"] = HashAlgorithmName.SHA512,
    };

    /// <summary>Whether this platform can compute the digest with that OID: it must be a known one and the hash must be creatable.</summary>
    public static bool PlatformSupportsDigest(string oid)
    {
        if (!Digests.TryGetValue(oid, out var name))
        {
            return false;
        }

        try
        {
            using var hash = IncrementalHash.CreateHash(name);
            hash.AppendData([1, 2, 3]);
            return hash.GetHashAndReset().Length > 0;
        }
        catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether this platform can sign AND verify with the signer's RSA PKCS#1 v1.5 signature algorithm. The hash used is the
    /// one the OID names (sha1WithRSAEncryption and so on), else the signer's own digest (plain rsaEncryption, which CMS pairs
    /// with the SignerInfo digest): a policy that allows SHA-1 hashing but rejects RSA+SHA-1 signatures is therefore seen.
    /// </summary>
    public static bool PlatformSupportsSignature(string signatureOid, string digestOid) =>
        PlatformSupportsSignature(signatureOid, digestOid, RsaSignAndVerify);

    /// <summary>
    /// <see cref="PlatformSupportsSignature(string, string)"/> with the RSA sign-and-verify primitive injected, so a test can
    /// see which hash the probe resolved for the signer and simulate a platform that refuses it.
    /// </summary>
    public static bool PlatformSupportsSignature(string signatureOid, string digestOid, Func<HashAlgorithmName, bool> rsaSignAndVerify)
    {
        if (!RsaSignatures.Contains(signatureOid))
        {
            return false;
        }

        var hash = SignatureHashes.TryGetValue(signatureOid, out var named) ? named : Digests.GetValueOrDefault(digestOid);
        if (string.IsNullOrEmpty(hash.Name))
        {
            return false;
        }

        return rsaSignAndVerify(hash);
    }

    // Signs and verifies a throwaway message with a fresh RSA-2048 key and that hash (PKCS#1 v1.5).
    private static bool RsaSignAndVerify(HashAlgorithmName hash)
    {
        try
        {
            using var rsa = RSA.Create(2048);
            byte[] message = [1, 2, 3];
            var signature = rsa.SignData(message, hash, RSASignaturePadding.Pkcs1);
            return rsa.VerifyData(message, signature, hash, RSASignaturePadding.Pkcs1);
        }
        catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    /// <summary>The reason to skip, or null (do not skip) when the CMS is missing, does not decode or only uses supported algorithms.</summary>
    public static string? SkipReason(byte[]? cms, Func<string, bool> digestSupported, Func<string, string, bool> signatureSupported)
    {
        if (cms is null)
        {
            return null;
        }

        SignerInfoCollection signers;
        try
        {
            var decoded = new SignedCms();
            decoded.Decode(cms);
            signers = decoded.SignerInfos;
        }
        catch (CryptographicException)
        {
            return null;
        }

        foreach (var signer in signers)
        {
            var digest = signer.DigestAlgorithm.Value ?? string.Empty;
            if (!digestSupported(digest))
            {
                return $"This platform cannot use the digest algorithm {digest} of the W-9's legacy Adobe CMS; the structural W-9 test still runs.";
            }

            var signature = signer.SignatureAlgorithm.Value ?? string.Empty;
            if (!signatureSupported(signature, digest))
            {
                return $"This platform cannot use the signature algorithm {signature} (with digest {digest}) of the W-9's legacy Adobe CMS; the structural W-9 test still runs.";
            }
        }

        return null;
    }

    /// <summary><see cref="SkipReason(byte[], Func{string, bool}, Func{string, string, bool})"/> against this platform's real capabilities.</summary>
    public static string? SkipReason(byte[]? cms) => SkipReason(cms, PlatformSupportsDigest, PlatformSupportsSignature);
}
