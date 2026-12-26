using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace DotBrowser.Core.Network;

public sealed class TlsOptions
{
    public SslProtocols EnabledProtocols { get; set; } = SslProtocols.Tls12 | SslProtocols.Tls13;
    public bool IgnoreCertificateErrors { get; set; }
    public bool CheckCertificateRevocation { get; set; }
    public bool HttpsOnly { get; set; }
    public bool BlockMixedContent { get; set; } = true;
    public bool EnforceHsts { get; set; } = true;
    public string? CustomCaBundlePath { get; set; }
    public string? ClientCertPath { get; set; }
    public string? ClientKeyPath { get; set; }
    public string? ClientCertPassword { get; set; }
    public HashSet<string> PinnedCertSha256 { get; } = new(StringComparer.OrdinalIgnoreCase);

    public TlsOptions Clone()
    {
        var copy = new TlsOptions
        {
            EnabledProtocols = EnabledProtocols,
            IgnoreCertificateErrors = IgnoreCertificateErrors,
            CheckCertificateRevocation = CheckCertificateRevocation,
            HttpsOnly = HttpsOnly,
            BlockMixedContent = BlockMixedContent,
            EnforceHsts = EnforceHsts,
            CustomCaBundlePath = CustomCaBundlePath,
            ClientCertPath = ClientCertPath,
            ClientKeyPath = ClientKeyPath,
            ClientCertPassword = ClientCertPassword,
        };
        foreach (var pin in PinnedCertSha256)
        {
            copy.PinnedCertSha256.Add(pin);
        }
        return copy;
    }
}

public sealed record TlsConnectionInfo(
    string Protocol,
    string CipherSuite,
    string Subject,
    string Issuer,
    DateTimeOffset NotBefore,
    DateTimeOffset NotAfter,
    string Sha256Thumbprint,
    IReadOnlyList<string> SubjectAlternativeNames,
    bool IsValid,
    string? ValidationError = null);

public sealed class HstsStore
{
    private readonly record struct HstsEntry(DateTimeOffset ExpiresAt, bool IncludeSubDomains);
    private readonly ConcurrentDictionary<string, HstsEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public void RecordHeader(Uri uri, string headerValue, bool isValidHttps = true)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!isValidHttps || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(headerValue))
        {
            return;
        }

        // Ignore raw IP addresses per RFC 6797 §8.1.1
        if (System.Net.IPAddress.TryParse(uri.Host, out _))
        {
            return;
        }

        long? maxAge = null;
        var includeSubDomains = false;
        var parts = headerValue.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            var eq = part.IndexOf('=');
            var key = (eq >= 0 ? part[..eq] : part).Trim();
            var val = eq >= 0 ? part[(eq + 1)..].Trim().Trim('"') : string.Empty;

            if (key.Equals("max-age", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
                parsed >= 0)
            {
                maxAge = parsed;
            }
            else if (key.Equals("includeSubDomains", StringComparison.OrdinalIgnoreCase))
            {
                includeSubDomains = true;
            }
        }

        if (!maxAge.HasValue)
        {
            return;
        }

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        if (maxAge.Value == 0)
        {
            _entries.TryRemove(host, out _);
            return;
        }

        var clampedSeconds = Math.Min(maxAge.Value, 63_072_000L); // cap at 2 years
        _entries[host] = new HstsEntry(DateTimeOffset.UtcNow.AddSeconds(clampedSeconds), includeSubDomains);
    }

    public bool ShouldUpgrade(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.Scheme != Uri.UriSchemeHttp)
        {
            return false;
        }

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;

        if (_entries.TryGetValue(host, out var exact))
        {
            if (exact.ExpiresAt > now)
            {
                return true;
            }
            _entries.TryRemove(host, out _);
        }

        var dot = host.IndexOf('.');
        while (dot >= 0 && dot + 1 < host.Length)
        {
            var parent = host[(dot + 1)..];
            if (_entries.TryGetValue(parent, out var parentEntry))
            {
                if (parentEntry.ExpiresAt > now && parentEntry.IncludeSubDomains)
                {
                    return true;
                }
                if (parentEntry.ExpiresAt <= now)
                {
                    _entries.TryRemove(parent, out _);
                }
            }
            dot = host.IndexOf('.', dot + 1);
        }

        return false;
    }

    public Uri UpgradeIfRequired(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!ShouldUpgrade(uri))
        {
            return uri;
        }

        return UpgradeSchemeToHttps(uri);
    }

    public static Uri UpgradeSchemeToHttps(Uri uri)
    {
        var builder = new UriBuilder(uri)
        {
            Scheme = Uri.UriSchemeHttps,
            Port = uri.IsDefaultPort || uri.Port == 80 ? -1 : uri.Port,
        };
        return builder.Uri;
    }
}

public static class TlsCertificateHelper
{
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    public static X509Certificate2 GenerateSelfSignedCertificate(string host = "127.0.0.1", int validDays = 365)
    {
        var normalizedHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var subject = new X500DistinguishedName($"CN={normalizedHost}");
        var req = new CertificateRequest(subject, ecdsa, HashAlgorithmName.SHA256);

        req.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension([new Oid(ServerAuthOid)], false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(System.Net.IPAddress.Loopback);
        san.AddIpAddress(System.Net.IPAddress.IPv6Loopback);

        if (System.Net.IPAddress.TryParse(normalizedHost, out var ip))
        {
            if (!ip.Equals(System.Net.IPAddress.Loopback) && !ip.Equals(System.Net.IPAddress.IPv6Loopback))
            {
                san.AddIpAddress(ip);
            }
        }
        else if (!normalizedHost.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            san.AddDnsName(normalizedHost);
        }

        req.CertificateExtensions.Add(san.Build());

        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        var notAfter = DateTimeOffset.UtcNow.AddDays(Math.Max(1, validDays));
        using var ephemeral = req.CreateSelfSigned(notBefore, notAfter);

        // Round-trip through PKCS#12 so macOS SslStream always has a usable private key.
        var pfx = ephemeral.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
    }

    public static X509Certificate2 LoadServerCertificate(string certPath, string? keyPath = null, string? password = null)
    {
        if (string.IsNullOrWhiteSpace(certPath))
        {
            throw new ArgumentException("Certificate path is required.", nameof(certPath));
        }

        var ext = Path.GetExtension(certPath);
        if (ext.Equals(".pfx", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".p12", StringComparison.OrdinalIgnoreCase))
        {
            return X509CertificateLoader.LoadPkcs12FromFile(certPath, password, X509KeyStorageFlags.Exportable);
        }

        using var pemCert = !string.IsNullOrWhiteSpace(keyPath)
            ? X509Certificate2.CreateFromPemFile(certPath, keyPath)
            : X509Certificate2.CreateFromPemFile(certPath);

        if (!pemCert.HasPrivateKey)
        {
            throw new CryptographicException($"Certificate '{certPath}' does not contain a private key. Pass --tls-key <file>.");
        }

        var pfx = pemCert.Export(X509ContentType.Pfx, password);
        return X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.Exportable);
    }

    public static X509Certificate2Collection LoadCaCertificates(string pemPath)
    {
        var collection = new X509Certificate2Collection();
        collection.ImportFromPemFile(pemPath);
        return collection;
    }

    public static string NormalizeThumbprint(string thumbprint) =>
        thumbprint.Replace(":", string.Empty, StringComparison.Ordinal)
                  .Replace(" ", string.Empty, StringComparison.Ordinal)
                  .Trim()
                  .ToUpperInvariant();

    public static string ComputeSha256Thumbprint(X509Certificate2 cert) =>
        Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));

    public static IReadOnlyList<string> ExtractSubjectAlternativeNames(X509Certificate2 cert)
    {
        var result = new List<string>();
        foreach (var ext in cert.Extensions)
        {
            if (ext is X509SubjectAlternativeNameExtension sanExt)
            {
                foreach (var dns in sanExt.EnumerateDnsNames())
                {
                    result.Add(dns);
                }
                foreach (var ip in sanExt.EnumerateIPAddresses())
                {
                    result.Add(ip.ToString());
                }
            }
        }
        return result;
    }

    public static TlsConnectionInfo ExtractConnectionInfo(
        SslStream? ssl,
        X509Certificate2? cert,
        SslPolicyErrors errors,
        bool isValid,
        string? validationError = null)
    {
        var protocol = ssl?.SslProtocol.ToString() ?? "Unknown";
        var cipherSuite = ssl?.NegotiatedCipherSuite.ToString() ?? "Unknown";

        if (cert is null)
        {
            return new TlsConnectionInfo(
                protocol,
                cipherSuite,
                string.Empty,
                string.Empty,
                DateTimeOffset.MinValue,
                DateTimeOffset.MinValue,
                string.Empty,
                [],
                isValid && errors == SslPolicyErrors.None,
                validationError ?? (errors == SslPolicyErrors.None ? null : errors.ToString()));
        }

        return new TlsConnectionInfo(
            protocol,
            cipherSuite,
            cert.Subject,
            cert.Issuer,
            new DateTimeOffset(cert.NotBefore.ToUniversalTime(), TimeSpan.Zero),
            new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero),
            ComputeSha256Thumbprint(cert),
            ExtractSubjectAlternativeNames(cert),
            isValid,
            validationError);
    }

    public static bool ValidateCertificate(
        X509Certificate2? cert,
        X509Chain? chain,
        SslPolicyErrors errors,
        TlsOptions options,
        X509Certificate2Collection? customRoots,
        out string? errorReason)
    {
        errorReason = null;

        if (cert is null)
        {
            errorReason = "No server certificate presented.";
            return options.IgnoreCertificateErrors;
        }

        // Certificate pinning always checked strictly when configured (unless IgnoreCertificateErrors is explicitly set).
        if (options.PinnedCertSha256.Count > 0)
        {
            var actualPin = ComputeSha256Thumbprint(cert);
            var matched = false;
            foreach (var rawPin in options.PinnedCertSha256)
            {
                if (NormalizeThumbprint(rawPin).Equals(actualPin, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                errorReason = $"Certificate SHA-256 pin mismatch (actual: {actualPin}).";
                return false;
            }
        }

        // Custom CA bundle trust evaluation.
        if (customRoots is { Count: > 0 })
        {
            if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
            {
                errorReason = "RemoteCertificateNameMismatch";
                return options.IgnoreCertificateErrors;
            }

            using var customChain = new X509Chain();
            customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            customChain.ChainPolicy.CustomTrustStore.AddRange(customRoots);
            customChain.ChainPolicy.RevocationMode = options.CheckCertificateRevocation
                ? X509RevocationMode.Online
                : X509RevocationMode.NoCheck;

            if (chain is not null)
            {
                foreach (var el in chain.ChainElements)
                {
                    if (!el.Certificate.Equals(cert))
                    {
                        customChain.ChainPolicy.ExtraStore.Add(el.Certificate);
                    }
                }
            }

            if (customChain.Build(cert))
            {
                return true;
            }

            var statuses = new List<string>();
            foreach (var status in customChain.ChainStatus)
            {
                statuses.Add(status.Status.ToString());
            }
            errorReason = statuses.Count > 0 ? string.Join(", ", statuses) : "Untrusted custom CA chain.";
            return options.IgnoreCertificateErrors;
        }

        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        errorReason = errors.ToString();
        return options.IgnoreCertificateErrors;
    }
}
