using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace ObtainiumPC.Services.Security;

public enum SignatureState
{
    /// Could not be determined (not a signed container, or not Windows).
    Unknown,
    /// The file carries no Authenticode signature at all.
    Unsigned,
    /// Signature chains to a trusted root and the file is unmodified.
    Verified,
    /// A signature exists but does not validate (modified file, untrusted or broken chain).
    Invalid,
}

/// <summary>Result of inspecting one downloaded file's Authenticode signature.</summary>
public sealed record SignatureInfo(SignatureState State, string? Publisher = null, string? Thumbprint = null, string? Detail = null)
{
    public bool HasSigner => !string.IsNullOrEmpty(Thumbprint);
}

/// <summary>
/// Authenticode (WinVerifyTrust) inspection for downloaded installers, and the pure rule that turns
/// a signer change into a supply-chain warning: an update that arrives signed by a different
/// publisher than the release the user already installed deserves a second look.
/// </summary>
public static class AuthenticodeService
{
    /// Inspects a file. Never throws: a file that cannot be inspected reports Unknown.
    public static SignatureInfo Verify(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new SignatureInfo(SignatureState.Unknown, Detail: "Signature inspection is only available on Windows.");
        if (!File.Exists(path))
            return new SignatureInfo(SignatureState.Unknown, Detail: "File not found.");
        X509Certificate2? signer = null;
        X509Certificate? fromFile = null;
        try
        {
            // Both are CryptoAPI CERT_CONTEXT handles: they are released on every verified
            // download, not left to the finalizer.
            fromFile = X509Certificate.CreateFromSignedFile(path);
            if (fromFile != null) signer = new X509Certificate2(fromFile);
        }
        catch
        {
            // No embedded signature (or not a PE): unsigned, not an error.
            return new SignatureInfo(SignatureState.Unsigned);
        }
        finally
        {
            if (fromFile != null)
            {
                fromFile.Dispose();
                Interlocked.Increment(ref CertificatesDisposed);
            }
        }
        if (signer == null) return new SignatureInfo(SignatureState.Unsigned);
        try
        {
            var publisher = signer.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
            var thumbprint = signer.Thumbprint;
            var trusted = TrustResult(path);
            var state = trusted == 0 ? SignatureState.Verified : SignatureState.Invalid;
            var detail = trusted == 0 ? null : "WinVerifyTrust returned 0x" + trusted.ToString("X8");
            return new SignatureInfo(state, publisher, thumbprint, detail);
        }
        finally
        {
            signer.Dispose();
            Interlocked.Increment(ref CertificatesDisposed);
        }
    }

    /// Test seam: certificate handles released by Verify. A signed file inspection must add two
    /// (the certificate read from the file and the X509Certificate2 built from it).
    internal static int CertificatesDisposed;

    /// True when this release's signer differs from the one recorded for the installed release.
    /// A missing recorded signer (an older app record, or an unsigned previous release) is not a
    /// change: there is nothing to compare against, and warning on every first signed release
    /// would train the user to ignore the warning.
    public static bool IsSignerChange(string? recordedThumbprint, SignatureInfo current)
    {
        if (string.IsNullOrEmpty(recordedThumbprint)) return false;
        if (!current.HasSigner) return false;
        return !string.Equals(recordedThumbprint, current.Thumbprint, StringComparison.OrdinalIgnoreCase);
    }

    /// The user-facing warning for a signer change, or null when nothing changed.
    public static string? ChangeWarning(string? recordedThumbprint, string? recordedPublisher, SignatureInfo current)
    {
        if (!IsSignerChange(recordedThumbprint, current)) return null;
        var was = string.IsNullOrEmpty(recordedPublisher) ? "the previous publisher" : recordedPublisher;
        var now = string.IsNullOrEmpty(current.Publisher) ? "an unknown publisher" : current.Publisher;
        return $"This release is signed by {now}, but the version installed earlier was signed by {was}. "
             + "That can be a legitimate certificate change, and it can also be tampering. Check the release page before installing.";
    }

    /// A short status line for the detail page and the download result.
    public static string Describe(SignatureInfo info) => info.State switch
    {
        SignatureState.Verified => "Signed by " + (info.Publisher ?? "a verified publisher"),
        SignatureState.Unsigned => "Not digitally signed",
        SignatureState.Invalid => "Signature is not valid",
        _ => "Signature could not be checked",
    };

    // ---- WinVerifyTrust ---------------------------------------------------

    private static int TrustResult(string path)
    {
        var fileInfo = new WinTrustFileInfo { cbStruct = Marshal.SizeOf<WinTrustFileInfo>(), pcwszFilePath = path };
        var filePtr = Marshal.AllocHGlobal(fileInfo.cbStruct);
        var dataPtr = IntPtr.Zero;
        var fileStructMarshaled = false;
        try
        {
            Marshal.StructureToPtr(fileInfo, filePtr, false);
            fileStructMarshaled = true;
            var data = new WinTrustData
            {
                cbStruct = Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2,             // WTD_UI_NONE
                fdwRevocationChecks = 0,    // WTD_REVOKE_NONE (offline-safe: no network call)
                dwUnionChoice = 1,          // WTD_CHOICE_FILE
                pFile = filePtr,
                dwStateAction = 0,          // WTD_STATEACTION_IGNORE
                dwProvFlags = 0x00000010,   // WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            dataPtr = Marshal.AllocHGlobal(data.cbStruct);
            Marshal.StructureToPtr(data, dataPtr, false);
            return WinVerifyTrust(IntPtr.Zero, ActionGenericVerifyV2, dataPtr);
        }
        catch { return unchecked((int)0x80004005); } // E_FAIL: treated as "not valid"
        finally
        {
            if (dataPtr != IntPtr.Zero) Marshal.FreeHGlobal(dataPtr);
            // StructureToPtr allocated the native LPWStr buffer for pcwszFilePath inside this
            // block: free the structure's innards before the block itself, or every call leaks
            // that string. WinTrustData holds only blittable fields, so it needs no destroy.
            if (fileStructMarshaled) Marshal.DestroyStructure<WinTrustFileInfo>(filePtr);
            Marshal.FreeHGlobal(filePtr);
        }
    }

    private static readonly Guid ActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [DllImport("wintrust.dll", PreserveSig = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid actionId, IntPtr trustData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public int cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public int cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public int dwUIChoice;
        public int fdwRevocationChecks;
        public int dwUnionChoice;
        public IntPtr pFile;
        public int dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public int dwProvFlags;
        public int dwUIContext;
    }
}
