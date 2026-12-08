using Xunit;

namespace Charta.PDFFiller.Tests.Signing;

/// <summary>
/// A fact that is skipped (with the reason) only when a NON-Windows platform's crypto stack cannot use the digest or
/// signature algorithm of the IRS W-9's Adobe usage-rights CMS (<see cref="LegacyAlgorithmProbe"/>). On Windows a failing signature is a real failure, never a
/// skip, so a broken fill cannot hide behind this attribute.
/// </summary>
internal sealed class W9CryptoFactAttribute : FactAttribute
{
    public W9CryptoFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Skip only when this platform cannot use the CMS's algorithms; any other outcome (a verifier bug, a broken fill) runs the test.
        Skip = LegacyAlgorithmProbe.SkipReason(SignatureVerifier.ContentsOf(SignaturePreservationTests.ReadW9(), 0));
    }
}
