using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using Charta.PDFFiller.Tests.Signing;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>The decision logic behind <see cref="W9CryptoFactAttribute"/>: skip only for an algorithm this platform cannot use.</summary>
public class LegacyAlgorithmProbeTests
{
    private static byte[] FixtureCms()
    {
        var b = new TestFormBuilder().SignWithRealSignature(FixtureSigner.Signer);
        b.AddSignatureField("sig", [300, 100, 400, 130], signed: true);
        return SignatureVerifier.ContentsOf(b.Build(), 0)!;
    }

    [Fact]
    public void UnsupportedDigest_Skips_WithTheOidInTheReason()
    {
        var reason = LegacyAlgorithmProbe.SkipReason(FixtureCms(), _ => false, (_, _) => true);

        Assert.NotNull(reason);
        Assert.Contains("2.16.840.1.101.3.4.2.1", reason); // the fixture signs with SHA-256
        Assert.Contains("digest", reason);
    }

    [Fact]
    public void UnsupportedSignatureAlgorithm_Skips()
    {
        var reason = LegacyAlgorithmProbe.SkipReason(FixtureCms(), _ => true, (_, _) => false);

        Assert.NotNull(reason);
        Assert.Contains("signature algorithm", reason);
    }

    [Fact]
    public void SupportedAlgorithms_DoNotSkip()
    {
        Assert.Null(LegacyAlgorithmProbe.SkipReason(FixtureCms(), _ => true, (_, _) => true));
    }

    [Fact]
    public void MissingOrUndecodableCms_DoesNotSkip_SoTheTestCanFail()
    {
        // Nothing here is a platform limitation: the test must run and report the verifier or the file as broken.
        Assert.Null(LegacyAlgorithmProbe.SkipReason(null, _ => false, (_, _) => false));
        Assert.Null(LegacyAlgorithmProbe.SkipReason([1, 2, 3, 4], _ => false, (_, _) => false));
    }

    [Fact]
    public void RealPlatform_SupportsTheFixtureAndW9Algorithms_OnWindows()
    {
        Assert.Null(LegacyAlgorithmProbe.SkipReason(FixtureCms()));
        if (OperatingSystem.IsWindows())
        {
            // SHA-1 + RSA: what the W-9's Adobe CMS uses must not be skipped on the supported development platform.
            Assert.Null(LegacyAlgorithmProbe.SkipReason(SignatureVerifier.ContentsOf(SignaturePreservationTests.ReadW9(), 0)));
        }
    }

    [Theory]
    [InlineData("1.3.14.3.2.26", true)]
    [InlineData("2.16.840.1.101.3.4.2.1", true)]
    [InlineData("1.2.3.4", false)]
    public void DigestProbe_KnownDigestsOnly(string oid, bool expected) =>
        Assert.Equal(expected, LegacyAlgorithmProbe.PlatformSupportsDigest(oid));

    [Fact]
    public void SignersSha256Rejected_Sha256Fixture_Skips()
    {
        // The SHA-256 counterpart of the SHA-1 cases below: the signature predicate is asked with this signer's (SHA-256)
        // digest and rejects it, so the probe skips even though the digest probe said yes.
        var seen = new List<(string Signature, string Digest)>();
        var reason = LegacyAlgorithmProbe.SkipReason(
            FixtureCms(),
            _ => true,
            (signature, digest) =>
            {
                seen.Add((signature, digest));
                return digest != Sha256;
            });

        Assert.NotNull(reason);
        Assert.Contains("signature algorithm", reason);
        Assert.Contains(Sha256, reason);
        Assert.Equal(Sha256, Assert.Single(seen).Digest);
    }

    private const string Sha1 = "1.3.14.3.2.26";

    private const string Sha256 = "2.16.840.1.101.3.4.2.1";

    /// <summary>
    /// A CMS blob whose SignerInfo digest is SHA-1: the IRS W-9's /Perms /UR3 Adobe CMS. It is read from the file, never
    /// signed here, so these pure-logic tests do not depend on the platform allowing SHA-1 signatures.
    /// </summary>
    private static byte[] Sha1Cms() => SignatureVerifier.ContentsOf(SignaturePreservationTests.ReadW9(), 0)!;

    [Fact]
    public void W9Cms_IsSignedWithSha1()
    {
        var decoded = new SignedCms();
        decoded.Decode(Sha1Cms());

        Assert.Equal(Sha1, Assert.Single(decoded.SignerInfos.Cast<SignerInfo>()).DigestAlgorithm.Value);
    }

    [Fact]
    public void RsaSha1Rejected_ButSha1HashingAllowed_Skips()
    {
        // A policy (OpenSSL 3 style) that still hashes with SHA-1 but refuses RSA+SHA-1 signatures: the digest probe says
        // yes, the signature predicate rejects ONLY SHA-1, and it must be asked with the signer's SHA-1 digest to say no.
        var seen = new List<string>();
        var reason = LegacyAlgorithmProbe.SkipReason(
            Sha1Cms(),
            _ => true,
            (_, digest) =>
            {
                seen.Add(digest);
                return digest != Sha1;
            });

        Assert.NotNull(reason);
        Assert.Contains("signature algorithm", reason);
        Assert.Contains(Sha1, reason);
        Assert.Equal(Sha1, Assert.Single(seen));
    }

    [Fact]
    public void RsaSha1Accepted_DoesNotSkip()
    {
        // The mirror: a predicate that accepts ONLY SHA-1 signatures. Asking it with any other digest would skip.
        var reason = LegacyAlgorithmProbe.SkipReason(Sha1Cms(), _ => true, (_, digest) => digest == Sha1);

        Assert.Null(reason);
    }

    [Fact]
    public void RealSignatureProbe_SignsWithTheSignersSha1Digest()
    {
        // The real PlatformSupportsSignature, with only the RSA sign/verify primitive injected: a platform that refuses
        // RSA+SHA-1 must make it say no for a SHA-1 CMS. A probe that ignored the digest (a hard-coded SHA-256, say)
        // would hand SHA-256 to the primitive, be told yes, and not skip.
        var hashes = new List<HashAlgorithmName>();
        var reason = LegacyAlgorithmProbe.SkipReason(
            Sha1Cms(),
            _ => true,
            (signature, digest) => LegacyAlgorithmProbe.PlatformSupportsSignature(signature, digest, hash =>
            {
                hashes.Add(hash);
                return hash != HashAlgorithmName.SHA1;
            }));

        Assert.Equal(HashAlgorithmName.SHA1, Assert.Single(hashes));
        Assert.NotNull(reason);
        Assert.Contains(Sha1, reason);
    }

    [Theory]
    [InlineData("1.2.840.113549.1.1.1", "1.3.14.3.2.26", "SHA1")]           // rsaEncryption: the signer's digest
    [InlineData("1.2.840.113549.1.1.1", "2.16.840.1.101.3.4.2.1", "SHA256")]
    [InlineData("1.2.840.113549.1.1.5", "2.16.840.1.101.3.4.2.1", "SHA1")]  // sha1WithRSAEncryption names the hash
    public void SignatureProbe_HandsTheResolvedHashToThePrimitive(string signatureOid, string digestOid, string expectedHash)
    {
        var hashes = new List<HashAlgorithmName>();

        Assert.True(LegacyAlgorithmProbe.PlatformSupportsSignature(signatureOid, digestOid, hash =>
        {
            hashes.Add(hash);
            return true;
        }));
        Assert.Equal(expectedHash, Assert.Single(hashes).Name);
    }

    [Theory]
    [InlineData("1.2.840.113549.1.1.1", "1.3.14.3.2.26", true)]      // rsaEncryption + SHA-1 (the W-9)
    [InlineData("1.2.840.113549.1.1.1", "2.16.840.1.101.3.4.2.1", true)]
    [InlineData("1.2.840.113549.1.1.5", "1.3.14.3.2.26", true)]      // sha1WithRSAEncryption
    [InlineData("1.2.840.113549.1.1.11", "1.3.14.3.2.26", true)]     // the OID names the hash, whatever the digest says
    [InlineData("1.2.840.113549.1.1.1", "1.2.3.4", false)]           // rsaEncryption with an unknown digest
    [InlineData("1.2.840.10045.4.3.2", "2.16.840.1.101.3.4.2.1", false)] // ECDSA
    public void SignatureProbe_RsaFamilyWithTheSignersHash(string signatureOid, string digestOid, bool expected) =>
        Assert.Equal(expected, LegacyAlgorithmProbe.PlatformSupportsSignature(signatureOid, digestOid));
}
