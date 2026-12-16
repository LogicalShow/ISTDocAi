using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ISTDocAi.Provisioning;

public sealed record HttpsTrust(bool Reachable, string? Subject, string? Issuer, DateTimeOffset? Expires, bool MachineTrusted, bool NameMatches, string Problem)
{
    public byte[]? RawData { get; init; }
    public string? Thumbprint { get; init; }
    public string? Sha256 { get; init; }
    public IReadOnlyList<string> Names { get; init; } = [];
    public bool SelfSigned { get; init; }
    public bool IsCertificateAuthority { get; init; }
    public DateTimeOffset? NotBefore { get; init; }
}

internal static class HttpsTrustProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    internal static X509Chain MachineChain()
    {
        var chain = new X509Chain(useMachineContext: true);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.UrlRetrievalTimeout = Timeout;
        return chain;
    }

    internal static async Task<HttpsTrust> Probe(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return Unreachable(nameof(UriFormatException));
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            using var client = new TcpClient();
            await client.ConnectAsync(uri.IdnHost, uri.Port, timeout.Token);
            HttpsTrust? result = null;
            using var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, certificate, supplied, errors) =>
            {
                if (certificate is not null)
                {
                    using var leaf = new X509Certificate2(certificate);
                    using var chain = MachineChain();
                    chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // Server Authentication
                    if (supplied is not null)
                        foreach (var element in supplied.ChainElements.Cast<X509ChainElement>().Skip(1))
                            chain.ChainPolicy.ExtraStore.Add(element.Certificate);
                    var trusted = chain.Build(leaf);
                    var nameMatches = (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0;
                    var chainProblem = string.Join(", ", chain.ChainStatus.Select(s => s.Status));
                    result = Describe(leaf, trusted, nameMatches, chainProblem);
                }
                // The probe inspects the handshake and sends no application data.
                return true;
            });
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = uri.IdnHost,
                CertificateChainPolicy = new() { RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true }
            }, timeout.Token);
            return result ?? Unreachable(nameof(AuthenticationException));
        }
        catch (Exception e) when (e is SocketException or IOException or AuthenticationException or OperationCanceledException or CryptographicException)
        {
            return Unreachable(e.GetType().Name);
        }
    }

    internal static HttpsTrust Describe(X509Certificate2 leaf, bool trusted, bool nameMatches, string chainProblem)
    {
        DateTimeOffset notBefore = leaf.NotBefore, expires = leaf.NotAfter;
        var now = DateTimeOffset.UtcNow;
        var problem = expires <= now ? "expired" : notBefore > now ? "not yet valid" :
            !trusted ? $"not trusted by this machine ({chainProblem})" : !nameMatches ? "name mismatch" : "";
        var san = leaf.Extensions["2.5.29.17"];
        string[] names = san is null ? [] : new X509SubjectAlternativeNameExtension(san.RawData, san.Critical).EnumerateDnsNames().ToArray();
        if (names.Length == 0 && leaf.GetNameInfo(X509NameType.DnsName, forIssuer: false) is { Length: > 0 } commonName)
            names = [commonName];
        return new(true, DisplayName(leaf.Subject), DisplayName(leaf.Issuer), expires, trusted, nameMatches, problem)
        {
            RawData = leaf.RawData,
            Thumbprint = leaf.Thumbprint,
            Sha256 = leaf.GetCertHashString(HashAlgorithmName.SHA256),
            Names = names.Select(DisplayName).ToArray(),
            SelfSigned = IsSelfSigned(leaf),
            IsCertificateAuthority = leaf.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority),
            NotBefore = notBefore
        };
    }

    private static string DisplayName(string name) => new(name.Select(c =>
        char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
            ? '?' : c).ToArray());

    internal static bool IsSelfSigned(X509Certificate2 certificate)
    {
        if (!certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData)) return false;
        // Verify the leaf with its own public key, independently of trust and validity dates.
        const uint x509AsnEncoding = 1, subjectCertificate = 2, issuerCertificate = 2;
        var handle = certificate.Handle;
        var selfSigned = CryptVerifyCertificateSignatureEx(IntPtr.Zero, x509AsnEncoding, subjectCertificate, handle,
            issuerCertificate, handle, 0, IntPtr.Zero);
        GC.KeepAlive(certificate);
        return selfSigned;
    }

    [DllImport("crypt32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptVerifyCertificateSignatureEx(IntPtr provider, uint encoding, uint subjectType,
        IntPtr subject, uint issuerType, IntPtr issuer, uint flags, IntPtr extra);

    private static HttpsTrust Unreachable(string type) => new(false, null, null, null, false, false, $"unreachable ({type})");
}
