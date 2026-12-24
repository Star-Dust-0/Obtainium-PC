using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ObtainiumPC.Services.Http;

/// <summary>
/// HTTP client factory carrying upstream's TLS behavior
/// (lib/services/http_service.dart): when enableCertificatePinning is on,
/// connections to the pinned hosts below (and their subdomains, via the
/// two-label root host) trust ONLY the CA roots bundled from upstream
/// assets/ca-certs. The RuStore Mintsifry-root workaround applies whether or
/// not pinning is on, matching upstream.
/// </summary>
public static class ObtainiumHttp
{
    // lib/services/http_service.dart _certificatePins.
    private static readonly Dictionary<string, string[]> PinFiles = new()
    {
        ["github.com"] = new[] { "sectigo-pub-serv-auth-r46.crt", "sectigo-pub-serv-auth-e46.crt", "isrg-root-x1.crt", "isrg-root-x2.crt", "isrg-root-ye.crt", "isrg-root-yr.crt" },
        ["codeberg.org"] = new[] { "isrg-root-x1.crt", "isrg-root-x2.crt", "isrg-root-ye.crt", "isrg-root-yr.crt" },
        ["gitlab.com"] = new[] { "sectigo-pub-serv-auth-r46.crt", "sectigo-pub-serv-auth-e46.crt" },
        ["rustore.ru"] = new[] { "harica-tls-root-2021-rsa.crt", "harica-tls-root-2021-ecc.crt", "russian-mintsifry-root.crt" },
    };

    // Tests override the cert directory with fabricated fixtures.
    internal static string? CertDirOverride;
    private static string CertDir => CertDirOverride ?? Path.Combine(AppContext.BaseDirectory, "ca-certs");

    /// Whether pinning is active. The app wires this to App.Settings at
    /// startup; kept injectable so the pure-logic test project (which links
    /// sources but not the WinUI App class) compiles and defaults to off.
    public static Func<bool> PinningEnabled = () => false;

    /// lib/services/http_service.dart extractRootHost (last two labels).
    public static string ExtractRootHost(string host)
    {
        var parts = host.Split('.');
        return parts.Length > 2 ? string.Join('.', parts[^2..]) : host;
    }

    // Two process-wide clients: one following redirects, one not. A new HttpClient (and its
    // handler) per call leaked sockets, handles and TIME_WAIT ports: every source Resolve()
    // built one, and the app list resolved sources on each row and each keystroke.
    private static readonly Lazy<HttpClient> Shared = new(() => Build(allowAutoRedirect: true));
    private static readonly Lazy<HttpClient> SharedNoRedirect = new(() => Build(allowAutoRedirect: false));

    public static HttpClient SharedClient => Shared.Value;
    public static HttpClient SharedNoRedirectClient => SharedNoRedirect.Value;

    /// The shared clients. Per-request state (Authorization, Accept, If-None-Match) belongs on the
    /// HttpRequestMessage: mutating DefaultRequestHeaders on a shared client would leak one
    /// caller's credentials into every other request the app makes.
    public static HttpClient CreateClient(bool allowAutoRedirect = true) =>
        allowAutoRedirect ? SharedClient : SharedNoRedirectClient;

    /// Test seam: how many handlers this process built. Two, for its whole life, however many
    /// callers ask for a client.
    internal static int HandlersBuilt;

    private static HttpClient Build(bool allowAutoRedirect)
    {
        System.Threading.Interlocked.Increment(ref HandlersBuilt);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = allowAutoRedirect,
            // A tray app runs for days: recycle pooled connections so a DNS change is picked up.
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            MaxConnectionsPerServer = 8,
        };
        handler.SslOptions.RemoteCertificateValidationCallback = OnServerCertificate;
        var client = new HttpClient(handler);
        // Set once, at construction: the User-Agent is the same for every request.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Obtainium-PC");
        return client;
    }

    /// SocketsHttpHandler hands the SslStream that owns the connection as the callback's sender,
    /// never the HttpRequestMessage (that is HttpClientHandler.ServerCertificateCustomValidationCallback
    /// behavior). The host therefore comes from SslStream.TargetHostName; reading it from a request
    /// here always produced "", so pinning and the RuStore root never matched a host.
    internal static bool OnServerCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
        => OnServerCertificate(HostFromSender(sender), certificate, chain, errors);

    /// The host a handler's sender stands for. SocketsHttpHandler passes the connection's
    /// SslStream (host from TargetHostName); the HttpRequestMessage shape is kept for handlers
    /// that pass one, and for tests.
    internal static string HostFromSender(object sender) =>
        (sender as SslStream)?.TargetHostName
        ?? (sender as HttpRequestMessage)?.RequestUri?.Host
        ?? "";

    internal static bool OnServerCertificate(string host, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        X509Certificate2? owned = null;
        try
        {
            var cert = certificate as X509Certificate2;
            if (cert == null && certificate != null)
            {
                // The handler owns what it passes; a copy made here is ours to dispose.
                owned = new X509Certificate2(certificate);
                cert = owned;
            }
            return ValidateCertificate(host, cert, chain, errors);
        }
        finally
        {
            if (owned != null)
            {
                owned.Dispose();
                Interlocked.Increment(ref OwnedCertificateCopiesDisposed);
            }
        }
    }

    /// Test seam: copies of a handler-owned certificate that OnServerCertificate disposed. Each
    /// callback that had to copy a base X509Certificate must add exactly one.
    internal static int OwnedCertificateCopiesDisposed;

    // Internal for unit tests; the handler callback is the production entry.
    internal static bool ValidateCertificate(
        HttpRequestMessage? request, X509Certificate2? cert, X509Chain? chain, SslPolicyErrors errors)
        => ValidateCertificate(request?.RequestUri?.Host ?? "", cert, chain, errors);

    internal static bool ValidateCertificate(
        string host, X509Certificate2? cert, X509Chain? chain, SslPolicyErrors errors)
    {
        if (cert == null) return false;
        var root = ExtractRootHost(host);
        // Dart's HttpClient always verifies hostname and validity on top of a
        // custom SecurityContext; a custom trust store here must never waive
        // them. The default evaluation's name-mismatch bit is authoritative
        // for the hostname check on every path below.
        var nameMismatch = (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0;
        if (nameMismatch) return false;
        if (PinningEnabled())
        {
            var pinned = PinFiles.ContainsKey(host) ? host : PinFiles.ContainsKey(root) ? root : null;
            if (pinned != null)
                // Trust ONLY the bundled roots for this host. X509Chain still
                // enforces expiry/signatures; hostname was checked above.
                return ValidateWithRoots(cert, PinFiles[pinned], chain);
        }
        if (errors == SslPolicyErrors.None) return true;
        // lib/services/http_service.dart _ruStoreWorkaroundSecurityContext:
        // rustore.ru may serve the Russian Mintsifry CA chain, which Windows
        // does not trust; accept it when the chain builds against the bundled
        // Mintsifry root (system-valid chains already returned above).
        if (root == "rustore.ru")
            return ValidateWithRoots(cert, new[] { "russian-mintsifry-root.crt" }, chain);
        return false;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, X509Certificate2> RootCache = new();

    private static X509Certificate2 LoadRoot(string path) => RootCache.GetOrAdd(path, p => new X509Certificate2(p));

    private static bool ValidateWithRoots(X509Certificate2 cert, string[] files, X509Chain? presented = null)
    {
        try
        {
            using var custom = new X509Chain();
            custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            // serverAuth EKU, as the platform TLS verifier requires.
            custom.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            var roots = 0;
            foreach (var f in files)
            {
                var p = Path.Combine(CertDir, f);
                if (File.Exists(p)) { custom.ChainPolicy.CustomTrustStore.Add(LoadRoot(p)); roots++; }
            }
            // Pinning fails closed: no bundled roots means no trust.
            if (roots == 0) return false;
            // Intermediates the server sent: without them the chain may not build on a machine that
            // has not cached the intermediate, which made pinned connections fail at random.
            if (presented != null)
                foreach (var el in presented.ChainElements)
                    if (!el.Certificate.Equals(cert)) custom.ChainPolicy.ExtraStore.Add(el.Certificate);
            return custom.Build(cert);
        }
        catch { return false; }
    }
}
