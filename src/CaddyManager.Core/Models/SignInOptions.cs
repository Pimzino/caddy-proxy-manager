namespace CaddyManager.Core.Models;

// Sign-in through another service and client certificates. Unset values leave the generated configuration as it was.

/// <summary>Hash of new access list passwords. Existing hashes stay valid whatever is chosen.</summary>
public enum PasswordHashing { Bcrypt, Argon2id }

/// <summary>Product the sign-in service was filled in for; only the console uses it.</summary>
public enum SignInPreset { Generic, Authelia, Authentik, OAuth2Proxy }

/// <summary>
/// Sign-in through another service (AccessList.SignIn): Caddy asks the service about every request (GET VerifyUri with the
/// original method and URI in X-Forwarded-*). A 2xx answer lets the request through; any other answer goes to the client.
/// What Caddy's Caddyfile directive forward_auth does. When the service cannot be used, requests are refused.
/// </summary>
public sealed class SignInService
{
    public SignInPreset Preset { get; set; } = SignInPreset.Generic;
    public UpstreamScheme Scheme { get; set; } = UpstreamScheme.Http;
    public string Host { get; set; } = "";
    public int Port { get; set; } = 9091;
    /// <summary>Path (and query) of the service that answers whether a request is signed in.</summary>
    public string VerifyUri { get; set; } = "";
    /// <summary>
    /// Headers of the service's answer that are passed to the site ("Remote-User", or "X-User>Remote-User" to rename).
    /// The same headers sent by a client are always removed.
    /// </summary>
    public List<string> CopiedHeaders { get; set; } = new();
    /// <summary>Headers of a positive answer that are added to the response for the client, e.g. Set-Cookie to renew a session.</summary>
    public List<string> ReturnedHeaders { get; set; } = new();
    /// <summary>The only status that means "signed in"; null = any 2xx.</summary>
    public int? AcceptedStatus { get; set; }
    /// <summary>Header a positive answer must have (e.g. Remote-User); without it the request is refused. null = not checked.</summary>
    public string? RequiredHeader { get; set; }
    /// <summary>Path of every protected site that belongs to the service (its sign-in pages), e.g. "/oauth2". null = none.</summary>
    public string? ServicePath { get; set; }
    /// <summary>
    /// Where browsers are sent when the service answers 401; "{url}" is replaced by the encoded address of the request.
    /// null = the service's own answer is passed on (services that redirect by themselves).
    /// </summary>
    public string? SignInUrl { get; set; }
    /// <summary>How long to wait for the start of the service's answer. null = no limit.</summary>
    public int? TimeoutSeconds { get; set; }

    // ---- HTTPS to the service
    public bool TlsInsecure { get; set; }
    public string? TrustedCaPem { get; set; }
    public string? ServerName { get; set; }
}

public enum VisitorCertificateMode
{
    /// <summary>A trusted certificate is needed to open the site.</summary>
    Required,
    /// <summary>A certificate is asked for and must be trusted, but visitors without one get in (or sign in otherwise).</summary>
    Optional,
    /// <summary>Any certificate is needed; it is not checked.</summary>
    RequiredUnchecked,
    /// <summary>A certificate is asked for; nothing is needed or checked.</summary>
    OptionalUnchecked,
}

public enum ClientCertificateField { Subject, Issuer, Serial, Fingerprint, DnsName, Email, Certificate }

/// <summary>Request header that tells the site something about the visitor's checked certificate.</summary>
public sealed class ClientCertificateHeader
{
    public string Name { get; set; } = "";
    public ClientCertificateField Field { get; set; } = ClientCertificateField.Subject;
}

/// <summary>Certificates visitors identify themselves with (mutual TLS), SiteHost.ClientCertificates.</summary>
public sealed class ClientCertificateOptions
{
    public VisitorCertificateMode Mode { get; set; } = VisitorCertificateMode.Required;
    /// <summary>PEM of the CAs whose certificates are trusted.</summary>
    public string? TrustedCaPem { get; set; }
    /// <summary>Certificate.Id of a CA certificate from the Certificates page that is trusted too.</summary>
    public string? CertificateId { get; set; }
    /// <summary>Trust certificates issued by Caddy's internal CA.</summary>
    public bool TrustInternalCa { get; set; }
    /// <summary>PEM of the only certificates that are accepted; alone (self-signed) or in addition to the CAs.</summary>
    public string? PinnedPem { get; set; }
    /// <summary>Headers for the site; removed from what clients send.</summary>
    public List<ClientCertificateHeader> Headers { get; set; } = new();

    /// <summary>The mode checks the certificate, so its fields can be relied on.</summary>
    public bool Checked => Mode is VisitorCertificateMode.Required or VisitorCertificateMode.Optional;
}
