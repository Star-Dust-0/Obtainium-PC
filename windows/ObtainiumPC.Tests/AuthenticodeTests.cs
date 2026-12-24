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

    /// Inspecting the same signed binary over and over must not grow the process's handle count:
    /// every verification used to leak a CryptoAPI CERT_CONTEXT per certificate and a native
    /// string buffer per WinTrustFileInfo.
    [Fact]
    public void Repeated_verification_does_not_grow_the_handle_count()
    {
        if (!OperatingSystem.IsWindows()) return; // the Windows APIs are Windows-only
        var target = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        if (!File.Exists(target)) return;
        for (var i = 0; i < 10; i++) AuthenticodeService.Verify(target); // warm the CryptoAPI caches
        var before = System.Diagnostics.Process.GetCurrentProcess().HandleCount;
        for (var i = 0; i < 300; i++) AuthenticodeService.Verify(target);
        var after = System.Diagnostics.Process.GetCurrentProcess().HandleCount;
        // A leaked handle per call would add ~300 here; tests running in parallel may add a few.
        Assert.True(after - before < 120, $"handle count grew from {before} to {after}");
    }
}
