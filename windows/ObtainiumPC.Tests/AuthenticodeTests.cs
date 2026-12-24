using ObtainiumPC.Services.Security;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 4.2: a release signed by a different publisher than the installed one is the one case that
/// must be surfaced, and nothing else may raise it (a first signed release is not a change).
public class AuthenticodeTests
{
    private static SignatureInfo Signed(string publisher, string thumbprint)
        => new(SignatureState.Verified, publisher, thumbprint);

    [Fact]
    public void A_first_signed_release_is_not_a_signer_change()
        => Assert.False(AuthenticodeService.IsSignerChange(null, Signed("Acme Ltd", "AAA")));

    [Fact]
    public void The_same_signer_is_not_a_change()
        => Assert.False(AuthenticodeService.IsSignerChange("aaa", Signed("Acme Ltd", "AAA")));

    [Fact]
    public void A_different_signer_is_a_change()
        => Assert.True(AuthenticodeService.IsSignerChange("AAA", Signed("Someone Else", "BBB")));

    [Fact]
    public void An_unsigned_release_does_not_claim_a_change()
        => Assert.False(AuthenticodeService.IsSignerChange("AAA", new SignatureInfo(SignatureState.Unsigned)));

    [Fact]
    public void The_warning_names_both_publishers()
    {
        var warning = AuthenticodeService.ChangeWarning("AAA", "Acme Ltd", Signed("Other Corp", "BBB"));
        Assert.NotNull(warning);
        Assert.Contains("Other Corp", warning);
        Assert.Contains("Acme Ltd", warning);
        Assert.Null(AuthenticodeService.ChangeWarning("AAA", "Acme Ltd", Signed("Acme Ltd", "AAA")));
    }

    [Theory]
    [InlineData(SignatureState.Verified, "Signed by Acme")]
    [InlineData(SignatureState.Unsigned, "Not digitally signed")]
    [InlineData(SignatureState.Invalid, "Signature is not valid")]
    [InlineData(SignatureState.Unknown, "could not be checked")]
    public void The_status_line_says_what_was_found(SignatureState state, string expected)
        => Assert.Contains(expected, AuthenticodeService.Describe(new SignatureInfo(state, "Acme")));

    [Fact]
    public void A_missing_file_is_unknown_and_never_throws()
    {
        var info = AuthenticodeService.Verify(Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N") + ".exe"));
        Assert.Equal(SignatureState.Unknown, info.State);
    }

    [Fact]
    public void A_plain_text_file_has_no_signature()
    {
        if (!OperatingSystem.IsWindows()) return; // the Windows APIs are Windows-only
        var path = Path.Combine(Path.GetTempPath(), "unsigned-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllText(path, "not a PE file");
        try { Assert.Equal(SignatureState.Unsigned, AuthenticodeService.Verify(path).State); }
        finally { File.Delete(path); }
    }

    /// A signed file inspection opens two certificate handles; both must be released, or every
    /// verified download leaks a CryptoAPI CERT_CONTEXT.
    [Fact]
    public void A_signed_file_releases_both_certificate_handles()
    {
        if (!OperatingSystem.IsWindows()) return; // the Windows APIs are Windows-only
        var target = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        if (!File.Exists(target)) return;
        AuthenticodeService.Verify(target); // warm-up: provider state loads on the first call
        var before = AuthenticodeService.CertificatesDisposed;
        var info = AuthenticodeService.Verify(target);
        if (info.State is not (SignatureState.Verified or SignatureState.Invalid)) return; // no signed PE here
        Assert.Equal(before + 2, AuthenticodeService.CertificatesDisposed);
    }

    /// Soak: the handle count must stay flat once the CryptoAPI caches are warm. A leaked handle
    /// per inspection shows up as ~300 extra handles in the second block.
    [Fact]
    public void Repeated_verification_keeps_the_handle_count_flat()
    {
        if (!OperatingSystem.IsWindows()) return; // the Windows APIs are Windows-only
        var target = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        if (!File.Exists(target)) return;
        for (var i = 0; i < 50; i++) AuthenticodeService.Verify(target);
        var start = System.Diagnostics.Process.GetCurrentProcess().HandleCount;
        for (var i = 0; i < 300; i++) AuthenticodeService.Verify(target);
        var afterFirst = System.Diagnostics.Process.GetCurrentProcess().HandleCount;
        for (var i = 0; i < 300; i++) AuthenticodeService.Verify(target);
        var afterSecond = System.Diagnostics.Process.GetCurrentProcess().HandleCount;
        // Other tests run in parallel and may add a few handles of their own; a per-call leak
        // would add ~300 in each block.
        Assert.True(afterSecond - afterFirst < 120,
            $"handle count grew by {afterSecond - afterFirst} in the second 300 inspections (start {start}, after first {afterFirst}, after second {afterSecond})");
    }
}
