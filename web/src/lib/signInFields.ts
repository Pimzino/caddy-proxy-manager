import type { OptionField } from '@/components/OptionFields';

/** Fields of an access list's sign-in service. */
export const SIGN_IN_FIELDS: OptionField[] = [
  { key: 'verifyUri', label: 'Path that checks a request', kind: 'text', placeholder: '/verify', hint: 'Caddy asks this path before every request. A 2xx answer lets the request through.' },
  { key: 'servicePath', label: 'Path of the service on every site', kind: 'text', placeholder: '/oauth2', hint: 'Requests below it go to the service without a login, for its sign-in pages.' },
  { key: 'copiedHeaders', label: 'Headers for the site', kind: 'lines', placeholder: 'Remote-User', hint: 'One per line, or Name>New-Name. The site can trust them: the same headers sent by a visitor are removed.' },
  { key: 'signInUrl', label: 'Sign-in page', kind: 'text', placeholder: '/oauth2/sign_in?rd={url}', wide: true, hint: 'Browsers are sent here when the service answers 401. {url} is the address they wanted. Empty: the service’s own answer is shown.' },
  { key: 'returnedHeaders', label: 'Headers for the visitor', kind: 'lines', placeholder: 'Set-Cookie', hint: 'Added to the site’s response, so that the service can renew its cookie.' },
  { key: 'acceptedStatus', label: 'Status that means signed in', kind: 'number', min: 200, max: 299, placeholder: 'Any 2xx' },
  { key: 'requiredHeader', label: 'Header the answer must have', kind: 'text', placeholder: 'Remote-User', hint: 'Without it the request is refused, also after a 2xx answer.' },
  { key: 'timeoutSeconds', label: 'Longest wait for the service (seconds)', kind: 'number', min: 1, max: 300, placeholder: 'No limit' },
];

export const SIGN_IN_TLS_FIELDS: OptionField[] = [
  { key: 'tlsInsecure', label: 'Accept any certificate of the service', kind: 'switch', hint: 'Not recommended: somebody between Caddy and the service could sign in as anyone.' },
  { key: 'trustedCaPem', label: 'CA of the service’s certificate (PEM)', kind: 'textarea', placeholder: '-----BEGIN CERTIFICATE-----', wide: true, hint: 'For a certificate Windows does not trust.' },
  { key: 'serverName', label: 'Name in the service’s certificate', kind: 'text', placeholder: 'auth.corp.local', hint: 'When you connect by IP address.' },
];
