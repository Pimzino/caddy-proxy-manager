// Wire types derived from src/CaddyManager.Core (Models/*.cs, Contracts/Dtos.cs).
// System.Text.Json: camelCase properties, camelCase string enums, null properties omitted.
// Nullable C# members are therefore optional here. Dates are ISO-8601 strings (UTC).

export type IsoDate = string;

// ---------------------------------------------------------------- Enums

export type HostKind = 'proxy' | 'redirect' | 'static' | 'response';
export type TlsMode = 'none' | 'acme' | 'internal' | 'custom';
export type LoadBalancingPolicy = 'roundRobin' | 'random' | 'leastConn' | 'ipHash' | 'first' | 'cookie' | 'uriHash' | 'randomChoose' | 'weightedRoundRobin' | 'header' | 'query';
export type UpstreamScheme = 'http' | 'https';
export type HeaderAction = 'set' | 'add' | 'delete';
export type StreamProtocol = 'tcp' | 'udp';
export type IpRuleAction = 'allow' | 'deny';
export type CertificateSource = 'uploaded' | 'filePath' | 'pfxFile' | 'windowsStore';
export type AcmeCa = 'letsEncrypt' | 'letsEncryptStaging' | 'zeroSsl' | 'custom';
export type DefaultSiteBehavior = 'notFound' | 'closeConnection' | 'redirect' | 'caddyWelcome';
export type ConfigMode = 'managed' | 'caddyfile';
export type SmtpSecurity = 'none' | 'startTls' | 'sslOnConnect' | 'auto';
export type SmtpAuthMode = 'none' | 'password' | 'oAuth2ClientCredentials';
export type WebhookFormat = 'generic' | 'slack' | 'teamsWorkflow';
export type LdapSecurity = 'none' | 'startTls' | 'ldaps';
export type UserRole = 'viewer' | 'operator' | 'admin';
export type EventSeverity = 'info' | 'warning' | 'error' | 'recovered';
export type CaddyRunState = 'notInstalled' | 'stopped' | 'starting' | 'running' | 'stopping' | 'unknown';
export type CertificateKind = 'custom' | 'acme' | 'internal' | 'internalRoot';
export type CheckStatus = 'pass' | 'warn' | 'fail' | 'info' | 'skipped';
export type JobState = 'running' | 'succeeded' | 'failed';
export type AcmeChallengeType = 'http' | 'dns';
export type HostAcmeChallenge = 'default' | 'http' | 'dns';
export type StorageBackend = 'local' | 'fileSystem' | 'redis' | 'custom';
export type ClusterRole = 'standalone' | 'primary' | 'node';
export type ServerStatus = 'online' | 'offline' | 'pending' | 'error';
export type TrafficRange = 'hour' | 'day' | 'week' | 'month';

// ---------------------------------------------------------------- Entities (Models/Hosts.cs)

export interface Entity {
  id: string;
  createdAt: IsoDate;
  updatedAt: IsoDate;
}

export interface Upstream {
  scheme: UpstreamScheme;
  host: string;
  port: number;
  /** Share of the requests with loadBalancing = weightedRoundRobin; null/absent = 1, 0 = none. */
  weight?: number | null;
}

export interface HeaderOp {
  action: HeaderAction;
  name: string;
  value: string;
}

export interface HealthCheck {
  enabled: boolean;
  path: string;
  intervalSeconds: number;
  timeoutSeconds: number;
  /** Expected status code, 0 = any 2xx. */
  expectStatus: number;
  method?: string | null;
  /** Port of the check instead of the upstream's. */
  port?: number | null;
  headers?: HeaderOp[];
  body?: string | null;
  /** Regular expression (RE2) for the response body. */
  expectBody?: string | null;
  maxSizeKb?: number | null;
  followRedirects?: boolean;
  passes?: number | null;
  fails?: number | null;
}

/** Load balancing details of a host; null/absent members = Caddy's defaults. */
export interface ProxyBalancing {
  randomChoose?: number | null;
  /** Header or query parameter name for loadBalancing = header / query. */
  hashKey?: string | null;
  cookieName?: string | null;
  cookieMaxAgeSeconds?: number | null;
  /** Input only: absent/null keeps the stored one, "" removes it. */
  cookieSecret?: string | null;
  hasCookieSecret?: boolean;
  fallback?: LoadBalancingPolicy | null;
  retries?: number | null;
  /** null/absent = 5 s with several upstreams. */
  tryDurationSeconds?: number | null;
  tryIntervalMs?: number | null;
  retryMethods: string[];
  /** Caddy v2.11.3+. */
  retryStatuses: number[];
}

export interface PassiveHealthCheck {
  enabled: boolean;
  failDurationSeconds: number;
  maxFails: number;
  unhealthyStatus: number[];
  unhealthyLatencyMs?: number | null;
  maxRequests?: number | null;
}

export interface DynamicUpstreams {
  kind: 'a' | 'srv';
  scheme: UpstreamScheme;
  name: string;
  /** kind = a only. */
  port: number;
  refreshSeconds?: number | null;
  /** kind = srv only. */
  gracePeriodSeconds?: number | null;
  ipVersion: 'any' | 'v4' | 'v6';
}

/** How Caddy connects to one set of upstreams (a host's or a location's); null/absent members = Caddy's defaults. */
export interface UpstreamOptions {
  dynamic?: DynamicUpstreams | null;
  /** Used together with dynamic; their scheme is that of dynamic. */
  additionalDynamic: DynamicUpstreams[];
  httpVersion: 'auto' | 'http1' | 'h2c' | 'http3';
  dialTimeoutSeconds?: number | null;
  responseHeaderTimeoutSeconds?: number | null;
  readTimeoutSeconds?: number | null;
  writeTimeoutSeconds?: number | null;
  expectContinueTimeoutSeconds?: number | null;
  /** -1 = one address after the other. */
  dialFallbackDelayMs?: number | null;
  disableKeepAlive: boolean;
  /** -1 = no probes. */
  keepAliveProbeSeconds?: number | null;
  maxIdleConns?: number | null;
  readBufferKb?: number | null;
  writeBufferKb?: number | null;
  keepAliveIdleSeconds?: number | null;
  maxIdleConnsPerHost?: number | null;
  maxConnsPerHost?: number | null;
  maxResponseHeaderKb?: number | null;
  disableCompression: boolean;
  proxyProtocol: 'none' | 'v1' | 'v2';
  localAddress?: string | null;
  resolvers: string[];
  trustedCaPem?: string | null;
  clientCertificateId?: string | null;
  /** Instead of clientCertificateId: Caddy obtains the certificate for this name. */
  clientCertificateName?: string | null;
  /** Ports of https upstreams that speak plain HTTP. */
  plainHttpPorts: number[];
  tlsCurves: string[];
  serverName?: string | null;
  tlsHandshakeTimeoutSeconds?: number | null;
  renegotiation: 'never' | 'once' | 'freely';
  forwardProxy: 'environment' | 'none' | 'url';
  /** Never contains a password. */
  forwardProxyUrl?: string | null;
  /** Input only: absent/null keeps the stored one (same URL), "" removes it. */
  forwardProxyPassword?: string | null;
  hasForwardProxyPassword?: boolean;
  /** -1 = at once. */
  flushIntervalMs?: number | null;
  requestBuffersKb?: number | null;
  responseBuffersKb?: number | null;
  streamTimeoutSeconds?: number | null;
  streamCloseDelaySeconds?: number | null;
  /** Caddy v2.11.3+. */
  streamBufferKb?: number | null;
  verboseLogs: boolean;
  rewriteMethod?: string | null;
  rewriteUri?: string | null;
}

export interface ProxyLocation {
  path: string;
  /** When set, the location matches by this URLPattern (e.g. "/books/:id") instead of the path prefix. Caddy v2.11.6+. */
  urlPattern?: string | null;
  urlPatternIgnoreCase?: boolean;
  upstreams: Upstream[];
  stripPrefix: boolean;
  upstreamTlsInsecure: boolean;
  /** This location's own; the host's do not apply to it. */
  upstreamOptions?: UpstreamOptions | null;
}

/** Severity of an access log entry. "debug" entries are left out of the host's access log. */
export type AccessLogLevel = 'debug' | 'info' | 'warn' | 'error';

/** Access log level for requests whose path matches (Caddy path matcher, case-insensitive). Caddy v2.11.8+. */
export interface AccessLogLevelRule {
  path: string;
  level: AccessLogLevel;
}

/** TLS handshake options (Core Models/CaddyOptions.cs). Every empty value keeps Caddy's default. */
export interface HandshakeOptions {
  minVersion?: string | null;
  maxVersion?: string | null;
  cipherSuites: string[];
  curves: string[];
  alpn: string[];
}

export interface HostTlsOptions extends HandshakeOptions {
  keyType?: string | null;
  /** Obtain certificates at the first connection to a name; needs CaddySettings.tls.onDemandPermissionUrl. */
  onDemand: boolean;
}

export interface TlsOptions extends HandshakeOptions {
  defaultSni?: string | null;
  fallbackSni?: string | null;
  strictSniHost?: boolean | null;
  echPublicName?: string | null;
  echPublish: boolean;
  echDomains: string[];
  onDemandPermissionUrl?: string | null;
}

export interface CertificateOptions {
  keyType?: string | null;
  acmeProfile?: string | null;
  acmeLifetimeHours?: number | null;
  acmeTimeoutSeconds?: number | null;
  preferSmallestChain: boolean;
  preferredRoots: string[];
  preferredIssuers: string[];
  dnsOverrideDomain?: string | null;
  reusePrivateKeys: boolean;
  renewalWindowPercent?: number | null;
  renewCheckMinutes?: number | null;
  storageCleanHours?: number | null;
  disableOcspStapling: boolean;
  ocspCheckMinutes?: number | null;
  ocspResponders: Record<string, string>;
}

export interface InternalCaOptions {
  name?: string | null;
  rootCommonName?: string | null;
  intermediateCommonName?: string | null;
  intermediateLifetimeDays?: number | null;
  certificateLifetimeHours?: number | null;
  maintenanceMinutes?: number | null;
  renewalWindowPercent?: number | null;
  acmeServerHost?: string | null;
  acmeServerClients: string[];
  acmeServerLifetimeHours?: number | null;
  acmeServerAllow: string[];
  acmeServerDeny: string[];
  acmeServerWildcards: boolean;
  acmeServerChallenges: string[];
}

export interface ServerOptions {
  proxyProtocolSources: string[];
  proxyProtocolTimeoutSeconds?: number | null;
  clientIpHeaders: string[];
  readTimeoutSeconds?: number | null;
  readHeaderTimeoutSeconds?: number | null;
  writeTimeoutSeconds?: number | null;
  idleTimeoutSeconds?: number | null;
  /** 0 = off. */
  keepAliveIntervalSeconds?: number | null;
  keepAliveIdleSeconds?: number | null;
  keepAliveCount?: number | null;
  fullDuplex: boolean;
  metrics: boolean;
  metricsPerHost: boolean;
  metricsListen?: string | null;
  metricsClients: string[];
  metricsExport: boolean;
}

export interface LogOptions {
  fileSizeMb?: number | null;
  filesKept?: number | null;
  fileKeepDays?: number | null;
  compression?: string | null;
  rollAt: string[];
  localTime: boolean;
  keepIpv4Bits?: number | null;
  keepIpv6Bits?: number | null;
  redactedQueryParameters: string[];
  omittedHeaders: string[];
  forwardTo?: string | null;
  forwardAccessLogs: boolean;
  forwardProcessLog: boolean;
  forwardFields: Record<string, string>;
}

export interface TracingOptions {
  enabled: boolean;
  endpoint?: string | null;
  protocol?: string | null;
  serviceName?: string | null;
  samplePercent?: number | null;
}

/** Extra access log field: a text or a placeholder such as {http.request.uuid}. */
export interface AccessLogField {
  name: string;
  value: string;
}

/** PHP of a static site (Core Models/WebsiteOptions.cs). Scripts are never sent as text, with or without it. */
export interface PhpOptions {
  enabled: boolean;
  addresses: string[];
  rootPath?: string | null;
  index?: string | null;
  frontController: boolean;
  extensions: string[];
  env: Record<string, string>;
  dialTimeoutSeconds?: number | null;
  readTimeoutSeconds?: number | null;
  writeTimeoutSeconds?: number | null;
  requestBuffersKb?: number | null;
  logErrors: boolean;
  resolveRootSymlink: boolean;
}

export interface WebsiteFileOptions {
  precompressed: string[];
  indexNames: string[];
  hidden: string[];
  canonicalUris?: boolean | null;
  etagExtensions: string[];
  statusCode?: number | null;
  browseSort?: string | null;
  browseDescending: boolean;
  browseLimit?: number | null;
  browseRevealSymlinks: boolean;
  browseTemplatePath?: string | null;
}

export interface TemplateOptions {
  enabled: boolean;
  mimeTypes: string[];
  openDelimiter?: string | null;
  closeDelimiter?: string | null;
}

export interface CompressionOptions {
  encodings: string[];
  gzipLevel?: number | null;
  zstdLevel?: string | null;
  zstdChecksum?: boolean | null;
  minLengthBytes?: number | null;
  contentTypes: string[];
}

export type ErrorPageKind = 'text' | 'file' | 'redirect';
export interface ErrorPage {
  /** "404", "502,503", "4xx", "5xx", separated by commas. */
  status: string;
  kind: ErrorPageKind;
  body?: string | null;
  contentType: string;
  filePath?: string | null;
  redirectUrl?: string | null;
  responseStatus?: number | null;
}

export type UrlRuleAction = 'rewrite' | 'redirect' | 'respond';
/** The first rule whose conditions all match is used. */
export interface UrlReplacement {
  regex: boolean;
  find: string;
  replace: string;
  limit?: number | null;
}

export interface QueryChange {
  kind: 'add' | 'rename' | 'replace';
  /** replace: "*" = every parameter. */
  name: string;
  /** add: the value; rename: the new name; replace: the new text. */
  value: string;
  /** replace only. */
  find?: string | null;
  regex: boolean;
}

export interface UrlRule {
  paths: string[];
  pathRegex?: string | null;
  methods: string[];
  headers: Record<string, string>;
  query: Record<string, string>;
  action: UrlRuleAction;
  target?: string | null;
  statusCode?: number | null;
  body?: string | null;
  stripPrefix?: string | null;
  stripSuffix?: string | null;
  /** A plain text is replaced in path and query, a regular expression in the path. limit (texts only): null/absent = all. */
  replacements: UrlReplacement[];
  queryChanges: QueryChange[];
  setQuery: Record<string, string>;
  deleteQuery: string[];
}

export interface SiteHostFields {
  kind: HostKind;
  enabled: boolean;
  domains: string[];
  notes?: string | null;

  tls: TlsMode;
  certificateId?: string | null;
  /** ACME challenge for this host (tls = acme only). "default" = CaddySettings.defaultAcmeChallenge. */
  acmeChallenge: HostAcmeChallenge;
  /** TLS options that differ from Settings › Caddy; null/absent = none. */
  tlsOptions?: HostTlsOptions | null;
  forceHttps: boolean;
  hsts: boolean;
  hstsSubdomains: boolean;
  hstsMaxAgeSeconds: number;
  compression: boolean;
  compressionOptions?: CompressionOptions | null;
  /** Largest request body in KiB; 0 = no limit for this host, null/absent = the value from Settings › Caddy. */
  maxRequestBodyKb?: number | null;
  urlRules: UrlRule[];
  errorPages: ErrorPage[];
  /** Also replace error responses of the backend, PHP or a custom route. */
  errorPagesForResponses: boolean;
  accessListId?: string | null;
  /** Client certificates of visitors; null/absent = not asked for. */
  clientCertificates?: ClientCertificateOptions | null;
  blockExploits: boolean;
  accessLog: boolean;
  /** Access log level by path (only used with accessLog); the first matching rule wins. */
  accessLogLevels: AccessLogLevelRule[];
  /** Extra fields of access log entries (only used with accessLog). */
  accessLogFields: AccessLogField[];
  /** Upload idle timeout of this host in seconds; null/absent = the value from Settings › Caddy. Caddy v2.11.6+. */
  readIdleTimeoutSeconds?: number | null;
  /** Download idle timeout of this host in seconds; null/absent = the value from Settings › Caddy. Caddy v2.11.6+. */
  writeIdleTimeoutSeconds?: number | null;
  /** Minimum rates of this host in bytes per second; 0 = no minimum, null/absent = the value from Settings › Caddy. Caddy v2.11.6+. */
  readMinRateBytes?: number | null;
  writeMinRateBytes?: number | null;
  /** Largest single write to a client in KiB for this host; null/absent = the value from Settings › Caddy. Caddy v2.11.6+. */
  maxWriteChunkKb?: number | null;
  responseHeaders: HeaderOp[];

  upstreams: Upstream[];
  loadBalancing: LoadBalancingPolicy;
  balancing?: ProxyBalancing | null;
  healthCheck: HealthCheck;
  passiveHealthCheck?: PassiveHealthCheck | null;
  upstreamOptions?: UpstreamOptions | null;
  upstreamTlsInsecure: boolean;
  /** Upstream uses Windows Integrated Authentication (NTLM/Negotiate); needs plugin github.com/caddyserver/ntlm-transport. */
  upstreamNtlm: boolean;
  /** null/"" = keep client Host; "{upstream}" = upstream host:port; otherwise literal. */
  upstreamHostHeader?: string | null;
  requestHeaders: HeaderOp[];
  locations: ProxyLocation[];

  redirectTarget?: string | null;
  redirectCode: number;
  preservePath: boolean;

  rootPath?: string | null;
  browse: boolean;
  /** Go time layout of plain-text directory listings (Caddy v2.11.9+ browse plain_time_format); null = Caddy's default. */
  browsePlainTimeFormat?: string | null;
  spaFallback: boolean;
  php?: PhpOptions | null;
  files?: WebsiteFileOptions | null;
  templates?: TemplateOptions | null;

  responseStatus: number;
  responseBody?: string | null;
  responseContentType: string;

  /** Raw Caddy JSON array of route objects. */
  advancedRoutesJson?: string | null;
}

export interface SiteHost extends Entity, SiteHostFields {}

export interface StreamHostFields {
  enabled: boolean;
  protocol: StreamProtocol;
  listenPort: number;
  upstreamHost: string;
  upstreamPort: number;
  notes?: string | null;
}

export interface StreamHost extends Entity, StreamHostFields {}

export interface IpRule {
  action: IpRuleAction;
  /** IP or CIDR, or "all". */
  cidr: string;
}

export type PasswordHashing = 'bcrypt' | 'argon2id';

/** Sign-in through another service (Caddy's forward_auth), part of an access list. */
export interface SignInService {
  preset: 'generic' | 'authelia' | 'authentik' | 'oAuth2Proxy';
  scheme: 'http' | 'https';
  host: string;
  port: number;
  verifyUri: string;
  copiedHeaders: string[];
  returnedHeaders: string[];
  acceptedStatus?: number | null;
  requiredHeader?: string | null;
  servicePath?: string | null;
  signInUrl?: string | null;
  timeoutSeconds?: number | null;
  tlsInsecure: boolean;
  trustedCaPem?: string | null;
  serverName?: string | null;
}

/** Client certificates of a host's visitors (mutual TLS). */
export interface ClientCertificateOptions {
  mode: 'required' | 'optional' | 'requiredUnchecked' | 'optionalUnchecked';
  trustedCaPem?: string | null;
  certificateId?: string | null;
  trustInternalCa: boolean;
  pinnedPem?: string | null;
  headers: { name: string; field: 'subject' | 'issuer' | 'serial' | 'fingerprint' | 'dnsName' | 'email' | 'certificate' }[];
}

interface AccessListOptions {
  signIn?: SignInService | null;
  /** Paths that need no login, e.g. "/public/*". */
  bypassPaths: string[];
  /** With satisfyAny: a checked client certificate is enough. */
  allowClientCertificate: boolean;
  realm?: string | null;
  hashAlgorithm: PasswordHashing;
  disablePasswordCache: boolean;
}

/** Access list as returned by the API (password hashes never returned). */
export interface AccessList extends Entity, AccessListOptions {
  name: string;
  satisfyAny: boolean;
  passAuthToUpstream: boolean;
  rules: IpRule[];
  users: { username: string; hasPassword?: boolean; hashing?: PasswordHashing }[];
  usedBy: number;
}

/** Access list create/update body. A user without password keeps its existing hash on PUT. */
export interface AccessListInput extends AccessListOptions {
  name: string;
  satisfyAny: boolean;
  passAuthToUpstream: boolean;
  rules: IpRule[];
  users: { username: string; password?: string }[];
}

export interface Certificate extends Entity {
  name: string;
  source: CertificateSource;
  certPath: string;
  keyPath: string;
  subjects: string[];
  issuer: string;
  notBefore: IsoDate;
  notAfter: IsoDate;
  thumbprint: string;
  notes?: string;
  /** PfxFile source: the referenced .pfx/.p12 (certPath/keyPath point at the converted PEMs in the store). */
  sourcePath?: string;
  /** WindowsStore source: "LocalMachine" or "CurrentUser". */
  storeLocation?: string;
  /** WindowsStore source: store name, e.g. "My". */
  storeName?: string;
  /** WindowsStore source pinned to one certificate. */
  storeThumbprint?: string;
  /** WindowsStore source following renewals by subject/SAN. */
  storeSubject?: string;
  lastSyncedAt?: IsoDate;
  lastSyncError?: string;
}

// ---------------------------------------------------------------- Ops models (Models/Ops.cs)

export interface UserDto {
  id: string;
  email: string;
  name: string;
  role: UserRole;
  disabled: boolean;
  lastLoginAt?: IsoDate;
  createdAt: IsoDate;
  /** Absent = local account; "ldap" = directory account (no local password, role from group mapping). */
  externalSource?: string;
}

export interface AuditEntry extends Entity {
  userId?: string;
  userName: string;
  action: string;
  objectType: string;
  objectId?: string;
  objectName?: string;
  details?: string;
  remoteIp?: string;
}

export interface EventEntry extends Entity {
  severity: EventSeverity;
  category: string;
  message: string;
  details?: string;
  key?: string;
  notified: boolean;
}

export interface ConfigRevision extends Entity {
  json: string;
  hash: string;
  reason: string;
  appliedBy: string;
  success: boolean;
  error?: string;
}

export interface ConfigRevisionSummary {
  id: string;
  createdAt: IsoDate;
  reason: string;
  appliedBy: string;
  success: boolean;
  error?: string;
  hash: string;
}

// ---------------------------------------------------------------- Settings wire shapes
// Rule: class camelCased, minus *Protected, plus output has<Name>, plus write-only input <name>
// (absent/null = unchanged, "" = clear, other = set).

export interface CaddySettings {
  mode: ConfigMode;
  /** Hidden (absent) for non-admins. */
  rawCaddyfile?: string;
  acmeEmail: string;
  acmeCa: AcmeCa;
  customAcmeDirectory?: string | null;
  eabKeyId?: string | null;
  hasEabMacKey: boolean;
  customAcmeRootPath?: string | null;
  disableHttpChallenge: boolean;
  disableTlsAlpnChallenge: boolean;
  httpPort: number;
  httpsPort: number;
  /** HTTPS port clients reach when NAT/port forwarding maps it to httpsPort (e.g. 443 → 8443); null/absent = httpsPort. Used for “Force HTTPS” redirects. */
  publicHttpsPort?: number | null;
  enableHttp3: boolean;
  bindAddresses: string[];
  defaultSite: DefaultSiteBehavior;
  defaultRedirectUrl?: string | null;
  trustedProxies: string[];
  /** Largest request body in KiB for hosts without their own limit; null/absent = no limit. */
  maxRequestBodyKb?: number | null;
  /** Error pages of every host, after its own ones. */
  errorPages: ErrorPage[];
  /** Largest request line plus headers Caddy accepts, in KiB; null/absent = Caddy default (16 KiB since v2.11.6). */
  maxRequestHeaderKb?: number | null;
  /** Abort an upload that makes no progress for this many seconds; null/absent = Caddy default (60). Caddy v2.11.6+. */
  readIdleTimeoutSeconds?: number | null;
  /** Abort a response whose client accepts no data for this many seconds; null/absent = Caddy default (60). Caddy v2.11.6+. */
  writeIdleTimeoutSeconds?: number | null;
  /** Abort an upload slower than this many bytes per second on average; null/absent = no minimum. Caddy v2.11.6+. */
  readMinRateBytes?: number | null;
  /** Abort a response the client reads slower than this many bytes per second on average; null/absent = no minimum. Caddy v2.11.6+. */
  writeMinRateBytes?: number | null;
  /** Largest single write to a client in KiB; null/absent = Caddy default (64). Caddy v2.11.6+. */
  maxWriteChunkKb?: number | null;
  /** Names Caddy manages certificates for although no host serves them. */
  certificateNames: string[];
  /** Client request headers with "_" or "." in the name that Caddy keeps instead of dropping; a trailing * is a prefix. Caddy v2.11.6+. */
  keptRequestHeaders: string[];
  /** Name of this proxy in the Proxy-Status header of a refused incremental message; null/absent = no header. Caddy v2.11.7+. */
  proxyStatusName?: string | null;
  /** Also start a new per-host access log file every this many days; null/absent = by size only. */
  accessLogRollDays?: number | null;
  /** Cookie names whose values are written as a short hash in per-host access logs. */
  accessLogHashedCookies: string[];
  logLevel: string;
  adminListen: string;
  certificateStorePath?: string | null;
  /** Hidden (absent) for non-admins. */
  serverOptionsJson?: string | null;
  /** JSON object of extra top-level Caddy apps for plugins (hidden for non-admins). */
  extraAppsJson?: string | null;
  /** A secret ACME issuer JSON object is stored (e.g. DNS challenge provider credentials). */
  hasAcmeIssuerJson: boolean;
  /** JSON object merged into every TLS connection policy. */
  tlsConnectionPolicyJson?: string | null;

  // ---- Round 3: DNS-01
  defaultAcmeChallenge: AcmeChallengeType;
  /** caddy-dns provider name, e.g. "cloudflare"; absent = none. */
  dnsProvider?: string | null;
  /** Non-secret provider fields by JSON field name. */
  dnsProviderOptions: Record<string, string>;
  /** Names of secret provider fields that have a stored value (values are never returned). */
  dnsProviderSecretFields: string[];
  dnsPropagationDelaySeconds?: number | null;
  /** null = Caddy default (2 min); -1 = skip the propagation check. */
  dnsPropagationTimeoutSeconds?: number | null;
  dnsTtlSeconds?: number | null;
  dnsResolvers: string[];

  // ---- Round 3: storage (clustering)
  storageBackend: StorageBackend;
  storagePath?: string | null;
  redisAddresses: string[];
  redisDb: number;
  redisUsername?: string | null;
  hasRedisPassword: boolean;
  redisTls: boolean;
  redisTlsInsecure: boolean;
  redisKeyPrefix: string;
  hasRedisEncryptionKey: boolean;
  hasStorageJson: boolean;

  // ---- Round 3: traffic statistics
  trafficStatsEnabled: boolean;

  // ---- More Caddy options (CaddyOptions.cs)
  tls: TlsOptions;
  certificates: CertificateOptions;
  internalCa: InternalCaOptions;
  server: ServerOptions;
  logs: LogOptions;
  tracing: TracingOptions;
  hasTracingHeaders: boolean;
}

export type CaddySettingsInput = Omit<
  CaddySettings,
  'hasEabMacKey' | 'hasAcmeIssuerJson' | 'dnsProviderSecretFields' | 'hasRedisPassword' | 'hasRedisEncryptionKey' | 'hasStorageJson' | 'hasTracingHeaders'
> & {
  /** Write-only: absent/null = unchanged, "" = clear, other = set. */
  tracingHeaders?: string | null;
  eabMacKey?: string | null;
  /** Write-only: absent/null = unchanged, "" = clear, other = set. */
  acmeIssuerJson?: string | null;
  /** Write-only per field: non-empty = set, "" = remove that field, absent keys unchanged. */
  dnsProviderSecrets?: Record<string, string> | null;
  /** Remove every stored secret field (applied before dnsProviderSecrets). */
  dnsProviderSecretsClear?: boolean;
  redisPassword?: string | null;
  redisEncryptionKey?: string | null;
  /** Custom storage module JSON object (text or object). absent/null = unchanged, "" = clear. */
  storageJson?: string | null;
};

/** Field of a caddy-dns provider (GET /api/settings/caddy/dns-providers). "duration" = seconds in the UI. */
export interface DnsProviderField {
  name: string;
  label: string;
  secret: boolean;
  required: boolean;
  type: 'string' | 'number' | 'boolean' | 'duration';
  placeholder?: string | null;
  help?: string | null;
}

export interface DnsProviderInfo {
  name: string;
  label: string;
  /** Go package for the Caddy build, e.g. github.com/caddy-dns/cloudflare. */
  package: string;
  /** Caddy module id, e.g. dns.providers.cloudflare. */
  module: string;
  docsUrl: string;
  /** The module is compiled into the installed Caddy binary. */
  installed: boolean;
  notes?: string | null;
  fields: DnsProviderField[];
}

export interface BinarySettings {
  plugins: string[];
  autoCheckUpdates: boolean;
  checkIntervalHours: number;
  lastCheckedAt?: IsoDate | null;
  outboundProxy?: string | null;
  /** Also give Caddy the proxy (HTTPS_PROXY/HTTP_PROXY) so ACME works behind a corporate proxy. */
  proxyCaddyTraffic: boolean;
  /** NO_PROXY for Caddy when proxyCaddyTraffic is on. */
  noProxy: string;
  /** Check GitHub for new versions of Caddy Proxy Manager itself. */
  checkManagerUpdates: boolean;
  /** GitHub "owner/repo" checked for new manager versions; empty = the official repository. */
  managerReleaseRepo?: string | null;
}

/** POST /api/files/browse: names of folders and files on the server. */
export interface BrowseInput {
  /** '' = the drives. */
  path: string;
  website: boolean;
  /** null = folders only, [] = every file. */
  extensions: string[] | null;
  /** List the nearest existing parent when the path does not exist. */
  nearest: boolean;
}
export interface BrowseResult {
  path: string;
  parent?: string | null;
  /** Why this folder cannot be chosen. */
  problem?: string | null;
  entries: { name: string; path: string; folder: boolean }[];
  truncated: boolean;
}

export interface NotificationSettings {
  smtpEnabled: boolean;
  smtpHost: string;
  smtpPort: number;
  smtpSecurity: SmtpSecurity;
  smtpAuth: SmtpAuthMode;
  smtpUsername?: string | null;
  hasSmtpPassword: boolean;
  oAuthTenantId?: string | null;
  oAuthClientId?: string | null;
  hasOAuthClientSecret: boolean;
  smtpFrom: string;
  recipients: string[];
  allowInvalidCertificate: boolean;
  webhookEnabled: boolean;
  webhookUrl?: string | null;
  webhookFormat: WebhookFormat;
  writeWindowsEventLog: boolean;
  alertCaddyDown: boolean;
  /** Minutes between notifications while the problem lasts (0–10080). */
  repeatCaddyDownMinutes: number;
  alertConfigFailure: boolean;
  alertUpstreamUnhealthy: boolean;
  repeatUpstreamUnhealthyMinutes: number;
  alertCertificateExpiry: boolean;
  certificateExpiryDays: number;
  repeatCertificateExpiryMinutes: number;
  alertUpdateAvailable: boolean;
  alertReadinessFailure: boolean;
  /** A cluster node stopped answering the primary. */
  alertServerOffline: boolean;
  autoRestartCaddy: boolean;
  sendRecoveryNotices: boolean;
}

export type NotificationSettingsInput = Omit<NotificationSettings, 'hasSmtpPassword' | 'hasOAuthClientSecret'> & {
  smtpPassword?: string | null;
  oAuthClientSecret?: string | null;
};

export interface UiSettings {
  port: number;
  bindAddress: string;
  httpsEnabled: boolean;
  /** When HTTPS is enabled, redirect plain-HTTP UI requests to HTTPS. */
  redirectHttpToHttps: boolean;
  httpsPort: number;
  httpsPfxPath?: string | null;
  hasHttpsPfxPassword: boolean;
  sessionHours: number;
  displayName?: string | null;
}

export type UiSettingsInput = Omit<UiSettings, 'hasHttpsPfxPassword'> & { httpsPfxPassword?: string | null };

/** Directory sign-in (GET/PUT /api/settings/ldap, Ops-owned document). */
export interface LdapSettings {
  enabled: boolean;
  server: string;
  port: number;
  security: LdapSecurity;
  allowInvalidCertificate: boolean;
  bindDn?: string | null;
  hasBindPassword: boolean;
  baseDn: string;
  /** "{0}" is replaced with the escaped user name. */
  userFilter: string;
  adminGroupDn?: string | null;
  operatorGroupDn?: string | null;
  viewerGroupDn?: string | null;
  nestedGroups: boolean;
}

export type LdapSettingsInput = Omit<LdapSettings, 'hasBindPassword'> & { bindPassword?: string | null };

export interface LdapTestResult {
  ok: boolean;
  role?: UserRole;
  displayName?: string;
  email?: string;
  groups?: string[];
  error?: string;
}

/** Scheduled backups (GET/PUT /api/settings/backup, Ops-owned document). */
export interface BackupSettings {
  enabled: boolean;
  /** Local hour of day 0–23. */
  hourLocal: number;
  /** Local path or UNC share; empty = DataDir\backups. */
  directory?: string | null;
  /** Number of backups kept, 1–365. */
  keep: number;
  /** An AES-256 zip password is stored. */
  hasPassword: boolean;
}

export type BackupSettingsInput = Omit<BackupSettings, 'hasPassword'> & { password?: string | null };

export interface BackupFile {
  name: string;
  size: number;
  createdAt: IsoDate;
}

// ---------------------------------------------------------------- Contracts/Dtos.cs

export interface CaddyStatus {
  binaryInstalled: boolean;
  serviceInstalled: boolean;
  state: CaddyRunState;
  processId?: number;
  version?: string;
  adminReachable: boolean;
  startedAt?: IsoDate;
  binaryPath: string;
  configPath: string;
  /** "windows-service" or "process" (dev). */
  hostMode: string;
  serviceStartType?: string;
  lastError?: string;
}

export interface InstalledBinary {
  version: string;
  path: string;
  installedAt?: IsoDate;
  plugins: string[];
  modules: string[];
}

export interface ReleaseInfo {
  version: string;
  /** Release title as published on GitHub. */
  name?: string;
  publishedAt?: IsoDate;
  url: string;
  /** Markdown body (truncated). */
  notes?: string;
  /** GitHub's rendering of the notes. Untrusted HTML: only ever displayed through the ReleaseNotes sanitizer. */
  notesHtml?: string;
  assets?: ReleaseAsset[];
}

export interface ReleaseAsset {
  name: string;
  size: number;
  /** github.com browser_download_url */
  downloadUrl: string;
  contentType?: string;
  /** Lower-case hex SHA-256 (GitHub asset digest), when available. */
  sha256?: string;
}

/** GET /api/system/manager-update (POST /api/system/manager-update/check forces a fresh GitHub request). */
export interface ManagerUpdateInfo {
  /** False when checking for manager updates is switched off. */
  enabled: boolean;
  repo?: string;
  repoIsDefault: boolean;
  releasesUrl?: string;
  /** Installed version, no leading "v". */
  currentVersion: string;
  updateAvailable: boolean;
  /** Newest stable release (may equal the installed version). */
  latest?: ReleaseInfo;
  /** Stable releases newer than the installed one, newest first. */
  newerReleases: ReleaseInfo[];
  checkedAt?: IsoDate;
  error?: string;
  /** Caddy version the newest release installs (e.g. "v2.11.9"); null when its notes do not state one. */
  caddyVersion?: string | null;
  /** A release newer than the installed one brings a Caddy version with security fixes. */
  caddySecurityFixes: boolean;
}

export interface BinaryOverview {
  installed?: InstalledBinary;
  /** The one Caddy release this manager version is tested with and installs. */
  pinned: ReleaseInfo;
  /** The installed Caddy is older than `pinned`. */
  updateAvailable: boolean;
  /** The installed Caddy is not `pinned` (older or newer). */
  versionMismatch: boolean;
  desiredPlugins: string[];
  /** Plugins in the tested Caddy build that is published with this manager version. */
  bundledPlugins: string[];
  /** Desired plugins that are not in that build: only an uploaded Caddy can provide them. */
  pluginsNeedingUpload: string[];
  /** False when no build with plugins was published for this manager version. */
  pluginBuildAvailable: boolean;
  pluginsOutOfSync: boolean;
  platform: string;
  /** A previous binary exists and POST /api/caddy/binary/rollback is possible. */
  canRollback: boolean;
  previousVersion?: string;
  /** Version of Caddy Proxy Manager itself. */
  managerVersion?: string;
  managerLatestVersion?: string;
  managerLatestUrl?: string;
  managerUpdateAvailable: boolean;
}

export interface PluginPackage {
  path: string;
  repo?: string;
  downloads: number;
  modules: string[];
}

export interface ApplyResult {
  success: boolean;
  error?: string;
  revisionId?: string;
  writtenOnly: boolean;
  warnings: string[];
}

export interface UpstreamHealth {
  address: string;
  numRequests: number;
  fails: number;
  /** Only meaningful when monitored: Caddy reports an unchecked upstream as healthy whatever its state. */
  healthy: boolean;
  /** A health check measures this upstream (an active check, or passive checks on a host with several upstreams). */
  monitored?: boolean;
}

export interface CertificateInfo {
  id: string;
  kind: CertificateKind;
  name: string;
  subjects: string[];
  issuer: string;
  notBefore: IsoDate;
  notAfter: IsoDate;
  daysRemaining: number;
  certPath?: string;
  keyPath?: string;
  /** "uploaded" | "filePath" | "pfxFile" | "windowsStore" for custom certificates; issuer directory name otherwise. */
  source?: string;
  usedByHostIds: string[];
  error?: string;
  notes?: string;
}

export interface ReadinessCheck {
  id: string;
  category: string;
  title: string;
  status: CheckStatus;
  summary: string;
  details?: string;
  remediation?: string;
  script?: string;
  fixable: boolean;
}

export interface NetworkProfileInfo {
  interfaceAlias: string;
  name: string;
  category: string;
}

export interface MachineInfo {
  hostname: string;
  fqdn?: string;
  osDescription: string;
  isWindows: boolean;
  domainJoined: boolean;
  domain?: string;
  computerDn?: string;
  ipAddresses: string[];
  networkProfiles: NetworkProfileInfo[];
}

export interface ReadinessReport {
  ranAt: IsoDate;
  machine: MachineInfo;
  checks: ReadinessCheck[];
  pass: number;
  warn: number;
  fail: number;
}

export interface JobInfo {
  id: string;
  kind: string;
  title: string;
  state: JobState;
  startedAt: IsoDate;
  finishedAt?: IsoDate;
  log: string[];
  error?: string;
}

export interface Page<T> {
  items: T[];
  total: number;
}

// ---------------------------------------------------------------- Endpoint-specific shapes (SPEC "HTTP API")

export interface SetupStatus {
  needsSetup: boolean;
  setupTokenPath: string;
}

export interface MutationResult<T> {
  item: T;
  apply: ApplyResult;
}

export interface DeleteResult {
  apply: ApplyResult;
}

export interface StreamSupport {
  supported: boolean;
  plugin: string;
}

export interface Dashboard {
  caddy: CaddyStatus;
  binary: BinaryOverview;
  counts: {
    proxy: number;
    redirect: number;
    static: number;
    response: number;
    streams: number;
    accessLists: number;
    certificates: number;
    certificatesExpiring: number;
    hostsDisabled: number;
  };
  readiness?: { ranAt?: IsoDate; pass: number; warn: number; fail: number } | null;
  upstreams: { total: number; unhealthy: number };
  recentEvents: EventEntry[];
  system: { hostname: string; os: string; managerVersion: string; uptimeSeconds: number; dataDir: string };
  /** Parts that could not be loaded (the rest still renders). */
  warnings?: string[];
}

export interface SystemInfo {
  version: string;
  product: string;
  hostMode: string;
  dataDir: string;
  installDir: string;
  os: string;
  machineName: string;
  uptimeSeconds: number;
  isService: boolean;
}

export interface JsonDoc {
  json: string;
  /** Generator warnings (GET /api/config/preview only). */
  warnings?: string[];
  /** Which mode produced the preview (GET /api/config/preview only). */
  mode?: ConfigMode;
}

export interface AdaptResult {
  json: string;
  warnings: string[];
}

export interface FixResult {
  message: string;
  report: ReadinessReport;
}

export interface NotificationTestResult {
  ok: boolean;
  errors: string[];
}

export interface UiSettingsSaveResult {
  item: UiSettings;
  restartRequired: boolean;
}

export interface LogResult {
  lines: string[];
  file: string;
}

export interface AccessLogResult extends LogResult {
  hosts: string[];
}

export interface RestoreResult {
  restartRequired: boolean;
  message?: string;
}

/** GET /api/certificates/windows-store item. */
export interface WindowsStoreCertificate {
  thumbprint: string;
  subject: string;
  dnsNames: string[];
  issuer: string;
  notBefore: IsoDate;
  notAfter: IsoDate;
  hasPrivateKey: boolean;
  exportable: boolean;
  /** Certificate template (AD CS), when present. */
  template?: string;
}

/** POST /api/config/caddyfile/import (nothing is saved). */
export interface CaddyfileImportResult {
  drafts: SiteHostFields[];
  unmapped: string[];
  warnings: string[];
}

/** POST /api/config/caddyfile/import/commit. */
export interface CaddyfileImportCommitResult {
  created: number;
  apply: ApplyResult;
}

export interface Health {
  status: string;
  version?: string;
  product: string;
}

export interface UserCreateInput {
  email: string;
  name: string;
  role: UserRole;
  password: string;
}

export interface UserUpdateInput {
  email: string;
  name: string;
  role: UserRole;
  disabled: boolean;
  password?: string;
}

/** RFC 7807 problem details. */
export interface ProblemDetails {
  type?: string;
  title?: string;
  detail?: string;
  status?: number;
  errors?: Record<string, string[]>;
}

// ---------------------------------------------------------------- Round 3: servers, telemetry, cluster (Contracts/Dtos.cs)

export interface ServerInfo {
  hostname: string;
  fqdn?: string | null;
  os: string;
  isWindows: boolean;
  architecture: string;
  managerVersion: string;
  caddyVersion?: string | null;
  caddyState: CaddyRunState;
  caddyStartedAt?: IsoDate | null;
  caddyPlugins: string[];
  processorCount: number;
  totalMemoryBytes: number;
  systemUptimeSeconds: number;
  managerUptimeSeconds: number;
  dataDir: string;
  ipAddresses: string[];
  domain?: string | null;
  collectedAt: IsoDate;
}

export interface DiskUsage {
  name: string;
  label: string;
  totalBytes: number;
  freeBytes: number;
}

export interface ResourceSample {
  at: IsoDate;
  cpuPercent: number;
  memoryUsedBytes: number;
  memoryTotalBytes: number;
  disks: DiskUsage[];
  networkRxBytesPerSec: number;
  networkTxBytesPerSec: number;
  caddyCpuPercent?: number | null;
  caddyMemoryBytes?: number | null;
  managerCpuPercent: number;
  managerMemoryBytes: number;
  activeConnections?: number | null;
  requestsPerSecond: number;
}

export interface TrafficTotals {
  requests: number;
  bytesIn: number;
  bytesOut: number;
  uniqueClients: number;
  status2xx: number;
  status3xx: number;
  status4xx: number;
  status5xx: number;
  statusOther: number;
  avgDurationMs: number;
}

export interface TrafficPoint {
  at: IsoDate;
  requests: number;
  bytesIn: number;
  bytesOut: number;
  uniqueClients: number;
  status4xx: number;
  status5xx: number;
}

export interface TrafficHostRow {
  host: string;
  requests: number;
  bytesIn: number;
  bytesOut: number;
  uniqueClients: number;
  status4xx: number;
  status5xx: number;
}

export interface TrafficClientRow {
  ip: string;
  requests: number;
  bytesOut: number;
  lastSeen: IsoDate;
}

export interface StatusCount {
  code: number;
  count: number;
}

export interface TrafficReport {
  range: TrafficRange;
  from: IsoDate;
  to: IsoDate;
  bucketSize: 'minute' | 'hour' | 'day';
  host?: string | null;
  enabled: boolean;
  lastIngestAt?: IsoDate | null;
  totals: TrafficTotals;
  series: TrafficPoint[];
  topHosts: TrafficHostRow[];
  topClients: TrafficClientRow[];
  statusCodes: StatusCount[];
  notes: string[];
}

export interface ServerSyncState {
  desiredRevision?: string | null;
  appliedRevision?: string | null;
  inSync: boolean;
  lastSyncAt?: IsoDate | null;
  lastError?: string | null;
  warnings: string[];
}

export interface ServerSummary {
  /** "local" for this server, otherwise the node id. */
  id: string;
  name: string;
  isLocal: boolean;
  url?: string | null;
  status: ServerStatus;
  lastSeenAt?: IsoDate | null;
  lastError?: string | null;
  info?: ServerInfo | null;
  latest?: ResourceSample | null;
  sync?: ServerSyncState | null;
  addedAt?: IsoDate | null;
  /** SHA-256 fingerprint of the node's pinned HTTPS certificate. */
  fingerprint?: string | null;
  /** When the node's current join token was issued. */
  tokenIssuedAt?: IsoDate | null;
  /** A key rotation has not reached the node yet: it still trusts its previous key. */
  keyRotationPending?: boolean;
}

export interface RegenerateTokenResult {
  joinToken: string;
  /** True when the node acknowledged the new key; false = pending (node unreachable, retried on every contact). */
  rotated: boolean;
}

export interface ClusterStatus {
  role: ClusterRole;
  serverName: string;
  primaryName?: string | null;
  lastPrimaryContactAt?: IsoDate | null;
  appliedRevision?: string | null;
  nodeCount: number;
  storageBackend: StorageBackend;
  warnings: string[];
}

export interface AddServerResult {
  server: ServerSummary;
  /** Shown once: paste on the node (Settings > Cluster > Join) or run CaddyManager.exe cluster join <token> there with the service stopped (docs/cli.md). */
  joinToken: string;
  /** SHA-256 fingerprint of the node's HTTPS certificate when pinned. */
  fingerprint?: string | null;
}
