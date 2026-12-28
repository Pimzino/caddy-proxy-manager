import type { ClientCertificateOptions, SignInService } from '../api/types.ts';

type Preset = SignInService['preset'];

export const EMPTY_SIGN_IN: SignInService = {
  preset: 'generic', scheme: 'http', host: '', port: 9091, verifyUri: '', copiedHeaders: [], returnedHeaders: [], acceptedStatus: null,
  requiredHeader: null, servicePath: null, signInUrl: null, timeoutSeconds: null, tlsInsecure: false, trustedCaPem: null, serverName: null,
};

/**
 * What each product documents for Caddy (checked 28 December 2026):
 * Authelia https://www.authelia.com/integration/proxies/caddy/ ;
 * authentik https://docs.goauthentik.io/add-secure-apps/providers/proxy/server_caddy/ ;
 * OAuth2 Proxy https://oauth2-proxy.github.io/oauth2-proxy/configuration/integrations/caddy and features/endpoints.
 */
export const SIGN_IN_PRESETS: Record<Preset, { label: string; hint: string; values: Partial<SignInService> }> = {
  authelia: {
    label: 'Authelia',
    hint: 'Authelia sends visitors to its own portal. Set the portal address (authelia_url) under session cookies in Authelia.',
    values: { port: 9091, verifyUri: '/api/authz/forward-auth', copiedHeaders: ['Remote-User', 'Remote-Groups', 'Remote-Email', 'Remote-Name'] },
  },
  authentik: {
    label: 'authentik',
    hint: 'Enter the address of the outpost. The embedded outpost has the address of authentik itself. authentik needs a proxy provider with forward auth for this host.',
    values: {
      port: 9000,
      verifyUri: '/outpost.goauthentik.io/auth/caddy',
      servicePath: '/outpost.goauthentik.io',
      copiedHeaders: ['X-Authentik-Username', 'X-Authentik-Groups', 'X-Authentik-Entitlements', 'X-Authentik-Email', 'X-Authentik-Name', 'X-Authentik-Uid', 'X-Authentik-Jwt', 'X-Authentik-Meta-Jwks', 'X-Authentik-Meta-Outpost', 'X-Authentik-Meta-Provider', 'X-Authentik-Meta-App', 'X-Authentik-Meta-Version'],
    },
  },
  oAuth2Proxy: {
    label: 'OAuth2 Proxy',
    hint: 'Start OAuth2 Proxy with --reverse-proxy=true, and with --set-xauthrequest to pass the user to the site.',
    values: {
      port: 4180,
      verifyUri: '/oauth2/auth',
      servicePath: '/oauth2',
      signInUrl: '/oauth2/sign_in?rd={url}',
      acceptedStatus: 202,
      copiedHeaders: ['X-Auth-Request-User', 'X-Auth-Request-Email', 'X-Auth-Request-Groups', 'X-Auth-Request-Preferred-Username'],
      returnedHeaders: ['Set-Cookie'],
    },
  },
  generic: { label: 'Another service', hint: 'Any service that answers 2xx for a request that is signed in.', values: {} },
};

/** The preset's values with the address that was already entered. */
export const applyPreset = (preset: Preset, current: SignInService | null): SignInService => ({
  ...EMPTY_SIGN_IN, ...SIGN_IN_PRESETS[preset].values, preset, scheme: current?.scheme ?? 'http', host: current?.host ?? '',
});

export const NO_CLIENT_CERTIFICATES: ClientCertificateOptions = { mode: 'required', trustedCaPem: null, certificateId: null, trustInternalCa: false, pinnedPem: null, headers: [] };

export const CLIENT_CERTIFICATE_MODES: { value: ClientCertificateOptions['mode']; label: string }[] = [
  { value: 'required', label: 'Required — only visitors with a trusted certificate' },
  { value: 'optional', label: 'Optional — asked for and checked, not needed' },
  { value: 'requiredUnchecked', label: 'Any certificate — needed, but not checked' },
  { value: 'optionalUnchecked', label: 'Ask only — neither needed nor checked' },
];

export const CLIENT_CERTIFICATE_HEADER_FIELDS: { value: ClientCertificateOptions['headers'][number]['field']; label: string }[] = [
  { value: 'subject', label: 'Subject' },
  { value: 'issuer', label: 'Issuer' },
  { value: 'serial', label: 'Serial number' },
  { value: 'fingerprint', label: 'SHA-256 fingerprint' },
  { value: 'dnsName', label: 'First DNS name' },
  { value: 'email', label: 'First e-mail address' },
  { value: 'certificate', label: 'Certificate (Base64)' },
];
