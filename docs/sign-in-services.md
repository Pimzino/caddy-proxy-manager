# Sign-in services

A sign-in service asks visitors to sign in before they reach a site, and remembers them for all your sites. You run the
service yourself, for example Authelia, authentik or OAuth2 Proxy. Caddy asks it about every request. You set it up in an
[access list](access-lists.md), which needs the **Operator** role.

## How it works

1. A visitor opens a page of a protected site.
2. Caddy asks the service whether the visitor is signed in. It sends the address and the cookies of the request, but not
   its content.
3. If the service answers with a 2xx status, the request goes to the site. Caddy adds the headers that say who the visitor
   is, for example `Remote-User`.
4. Otherwise the visitor gets the service's answer, usually a redirect to its sign-in page.

The site stays closed when something is wrong:

- If the service cannot be reached, visitors get an error (`502`).
- If its settings in the list cannot be used, every request gets `403 Forbidden`, and the configuration shows a warning.

## Set up a sign-in service

1. Set up the service itself, and give its own sign-in page a [proxy host](proxy-hosts.md) without this access list when
   the product needs one.
2. Open **Security › Access Lists** and select **Add access list**, or open an existing list.
3. Under **Sign-in service**, choose your product in **Service**. The paths and headers it documents are filled in.
4. Enter the **Address** and **Port** of the service as Caddy reaches it, for example `auth.corp.local` and `9091`.
5. Select **Create** or **Save**.
6. Choose the list on the **Access** tab of each host.
7. Open the site in a private browser window. You must be asked to sign in.

![The sign-in service of an access list with the product, its address and how it is asked](images/access-list-sign-in.webp)

## Products

The settings follow each product's own instructions for Caddy. Product settings change, so compare them with the linked
page when something does not work.

### Authelia

- Port `9091` by default. Caddy asks `/api/authz/forward-auth`.
- Give Authelia's portal its own proxy host, for example `auth.example.com`.
- Set the portal's address as `authelia_url` in the session cookies of Authelia's configuration. Authelia then redirects
  visitors itself, so **Sign-in page** stays empty.
- The site gets `Remote-User`, `Remote-Groups`, `Remote-Email` and `Remote-Name`.

Authelia's instructions: https://www.authelia.com/integration/proxies/caddy/

### authentik

- Enter the address of the *outpost*, port `9000` by default. The embedded outpost has the address of authentik itself.
- In authentik, create an application with a proxy provider in a forward auth mode for the site, and assign it to the
  outpost.
- Requests below `/outpost.goauthentik.io` go to the outpost on every protected site, for signing in and out.
- The site gets the `X-Authentik-…` headers. To send a user name and password from authentik to the site as well, add
  `Authorization` to **Headers for the site**.

authentik's instructions: https://docs.goauthentik.io/add-secure-apps/providers/proxy/server_caddy/

### OAuth2 Proxy

- Port `4180` by default. Caddy asks `/oauth2/auth` and accepts only the status `202`.
- Start OAuth2 Proxy with `--reverse-proxy=true`. Set `--trusted-proxy-ip` to the address of this server.
- Add `--set-xauthrequest` to pass the user to the site in the `X-Auth-Request-…` headers.
- Requests below `/oauth2` go to OAuth2 Proxy on every protected site. Browsers without a session are sent to
  `/oauth2/sign_in`.
- `Set-Cookie` is passed to the visitor, so that OAuth2 Proxy can renew its session (`--cookie-refresh`).

OAuth2 Proxy's instructions: https://oauth2-proxy.github.io/oauth2-proxy/configuration/integrations/caddy

### Another service

Any service works that answers a `GET` request with 2xx for signed-in visitors, and with another status for everybody else.
It gets the original request in these headers: `X-Forwarded-Method`, `X-Forwarded-Proto`, `X-Forwarded-Host`,
`X-Forwarded-Uri`, `X-Forwarded-For` and `X-Real-IP`.

> [!CAUTION]
> Enter the path that *checks* a request, not a page of the service. A page answers 2xx to everybody, and the site would be
> open. **Header the answer must have** protects against this mistake.

## Field reference

| Field | Default | Description |
|---|---|---|
| Service | None | The product. It fills in the fields below. |
| Scheme, Address, Port | `http` | Where Caddy reaches the service. Caddy's admin API is refused, and for operators also this console. |
| Path that checks a request | By product | Path, and query if needed, that answers whether a request is signed in. The visitor's own query is not added. |
| Path of the service on every site | By product | Requests below this path go to the service without a login. |
| Headers for the site | By product | One header of the service's answer per line, or `Name>New-Name` to rename it. |
| Sign-in page | By product | Where browsers are sent when the service answers `401`. `{url}` is replaced by the address the visitor wanted. Scripts and API clients get the `401` instead. |
| Headers for the visitor | By product | Headers of a positive answer that are added to the site's response. |
| Status that means signed in | Any 2xx | With a value, any other 2xx answer is refused with `403`. |
| Header the answer must have | None | A 2xx answer without this header is refused with `403`. |
| Longest wait for the service (seconds) | No limit | After this time the request fails. 1–300. |

With **https**, **HTTPS to the service** has a trusted CA for a certificate that Windows does not trust, the name in the
certificate, and **Accept any certificate of the service**.

## Combine it with IP rules, users and certificates

- **Satisfy all**: the address must be allowed, and each login in the list is needed.
- **Satisfy any**: an allowed address gets in directly. Others sign in through the service. A request with a user name and
  password is checked against the list's users instead.
- **Paths without login** and **A client certificate is enough** also apply to the service. See
  [Login options](access-lists.md#login-options).

## Protection of the site

- The headers in **Headers for the site** are removed from every request before Caddy adds the service's values. This also
  covers spellings with `_` or `.` instead of `-`, which some web servers treat as the same header.
- They are also removed for visitors who get in without the service, for example from an allowed address.
- The site must only be reachable through Caddy. Anybody who can connect to it directly can send these headers.

## Related

- [Access lists](access-lists.md)
- [Host options](host-options.md#client-certificates)
- [Security](security.md)
