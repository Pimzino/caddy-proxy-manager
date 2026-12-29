using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CaddyManager.Config.Generation;
using CaddyManager.Core;
using CaddyManager.Core.Models;

namespace CaddyManager.Config.Validation;

public static partial class ModelValidation
{
    /// <summary>Trims the service's fields; what does not apply (TLS fields without HTTPS) is dropped.</summary>
    public static void Normalize(SignInService s)
    {
        static List<string> Lines(IEnumerable<string>? v) => (v ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => string.Join('>', x.Split('>').Select(p => p.Trim()))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        s.Host = (s.Host ?? "").Trim();
        s.VerifyUri = (s.VerifyUri ?? "").Trim();
        (s.CopiedHeaders, s.ReturnedHeaders) = (Lines(s.CopiedHeaders), Lines(s.ReturnedHeaders));
        (s.RequiredHeader, s.SignInUrl, s.ServicePath) = (NullIfBlank(s.RequiredHeader), NullIfBlank(s.SignInUrl), NullIfBlank(s.ServicePath) is { Length: > 1 } path ? path.TrimEnd('/') : NullIfBlank(s.ServicePath));
        if (s.Scheme != UpstreamScheme.Https) (s.TlsInsecure, s.TrustedCaPem, s.ServerName) = (false, null, null);
        (s.TrustedCaPem, s.ServerName) = (s.TlsInsecure ? null : NullIfBlank(s.TrustedCaPem), NullIfBlank(s.ServerName));
    }

    private static void NormalizeClientCertificates(SiteHost h)
    {
        if (h.Tls == TlsMode.None) h.ClientCertificates = null;
        if (h.ClientCertificates is not { } o) return;
        (o.TrustedCaPem, o.CertificateId, o.PinnedPem) = (NullIfBlank(o.TrustedCaPem), NullIfBlank(o.CertificateId), NullIfBlank(o.PinnedPem));
        o.Headers ??= new();
        foreach (var x in o.Headers) x.Name = (x.Name ?? "").Trim();
        // An unchecked certificate is trusted by nobody.
        if (!o.Checked) (o.TrustedCaPem, o.CertificateId, o.PinnedPem, o.TrustInternalCa, o.Headers) = (null, null, null, false, new());
    }

    private static void ValidateClientCertificates(FieldErrors v, SiteHost h, IStore store)
    {
        if (h.ClientCertificates is not { } o) return;
        const string f = "clientCertificates";
        if (!Enum.IsDefined(o.Mode)) v.Add(f + ".mode", "Choose what a visitor's certificate is needed for.");
        if (h.Domains.Any(d => NetUtil.TryParseIp(d.Trim('[', ']'), out _)))
            v.Add(f + ".mode", "Client certificates need host names: clients send no name in TLS when they open an IP address.");
        if (!o.Checked) return;
        if (CaddyConfigGenerator.CaCertificates(o.TrustedCaPem, out var pem) is null && pem is not null) v.Add(f + ".trustedCaPem", pem);
        if (CaddyConfigGenerator.CaCertificates(o.PinnedPem, out var pin) is null && pin is not null) v.Add(f + ".pinnedPem", pin.Replace("CA certificate", "certificate", StringComparison.Ordinal));
        if (o.CertificateId is not null)
        {
            if (store.Col<Certificate>().FindById(o.CertificateId) is not { } cert) v.Add(f + ".certificateId", "The selected certificate does not exist.");
            else if (!IsCaFile(cert.CertPath))
                // The chain of a server certificate holds the CA that issued it: every certificate of that CA would be let in.
                v.Add(f + ".certificateId", $"'{cert.Name}' is not a CA certificate. Choose the certificate of the CA that issues your visitors' certificates.");
        }
        if (o is { TrustedCaPem: null, CertificateId: null, PinnedPem: null, TrustInternalCa: false })
            v.Add(f + ".trustedCaPem", "Choose which certificates to trust: paste a CA, or accept single certificates.");
        if (o.Headers.Count > 10) v.Add(f + ".headers", "At most 10 headers.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < o.Headers.Count; i++)
        {
            if (CaddyConfigGenerator.IdentityHeaderError(o.Headers[i].Name) is { } e) v.Add($"{f}.headers[{i}].name", e);
            else if (o.Headers[i].Name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) v.Add($"{f}.headers[{i}].name", "Authorization is used for logins.");
            else if (!names.Add(o.Headers[i].Name)) v.Add($"{f}.headers[{i}].name", $"'{o.Headers[i].Name}' is listed twice.");
            if (!Enum.IsDefined(o.Headers[i].Field)) v.Add($"{f}.headers[{i}].field", "Choose what the header tells the site.");
        }
    }

    /// <summary>The first certificate of the file is a CA. An unreadable file passes: the host is refused until it can be read.</summary>
    private static bool IsCaFile(string path)
    {
        try
        {
            var certs = new X509Certificate2Collection();
            certs.ImportFromPem(File.ReadAllText(path));
            return certs.Count > 0 && certs[0].Extensions.OfType<X509BasicConstraintsExtension>().Any(b => b.CertificateAuthority);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            return true;
        }
    }
}
