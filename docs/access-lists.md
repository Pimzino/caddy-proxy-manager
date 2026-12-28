# Access lists

An access list restricts who can reach a host: by client IP address, by user name and password (basic
authentication), through another sign-in service, or by a combination. You create a list once on the **Access Lists** page and attach it to any number of hosts.
Every role can view access lists; creating, editing and deleting them needs the Operator role.

## How access lists work

An access list has IP rules, basic authentication users, a [sign-in service](sign-in-services.md), or several of them.

**IP rules** are checked from top to bottom, and the first rule that matches the client's address decides. When no
rule matches:

- the client is **denied** if the list has at least one Allow rule;
- the client is **allowed** if the list has only Deny rules.

**Users** make the browser ask for a user name and password. Only a hash of each
password is stored.

**A sign-in service** such as Authelia, authentik or OAuth2 Proxy signs visitors in on its own pages. See
[Sign-in services](sign-in-services.md).

When a list has IP rules and a login, **Behaviour** decides how they combine:

| Setting | IP rules allow the client | IP rules deny the client |
|---|---|---|
| Satisfy all (default) | The client must also log in. With users and a sign-in service, both logins are needed. | `403 Forbidden` |
| Satisfy any | The client gets in without logging in. | The client must log in. |

### What clients see

- A client denied by the IP rules gets `403 Forbidden` (plain text).
- A client that must log in gets the browser's login prompt. Wrong or missing credentials are refused with `401`.

## Create an access list

1. Open **Security › Access Lists** and select **Add access list**.
2. Enter a **Name**, for example `Office networks`.
3. Under **IP rules**, select **Add rule** for each rule, choose **Allow** or **Deny**, and enter an address.
   Select **Private networks only** to start from the private address ranges.
4. Under **Basic authentication users**, select **Add user** for each user and enter a user name and password.
5. To use another service, choose it under **Sign-in service**. See [Sign-in services](sign-in-services.md).
6. Under **Behaviour**, choose **Satisfy all** or **Satisfy any**, and whether to **Pass credentials to upstream**.
7. Select **Create**.

Add at least one IP rule, user or sign-in service: an empty list does not restrict anything, and the editor does not save it.

Then attach the list to hosts on their **Access** tab (see [Attach a list to a host](#attach-a-list-to-a-host)).

## Field reference

![The access list editor with IP rules, basic-authentication users and the Satisfy all or Satisfy any choice](images/access-list-dialog.webp)

| Field | Default | Description |
|---|---|---|
| Name | — | Required, up to 100 characters. Shown in the host editor. |
| IP rules | None | Allow or Deny rules, evaluated top to bottom. Use the arrow buttons to change the order. |
| Basic authentication users | None | User names and passwords that the browser asks for. |
| Sign-in service | None | See [Sign-in services](sign-in-services.md#field-reference). |
| Satisfy all | Selected | Everything in the list is needed: an allowed address and each login. |
| Satisfy any | — | Allowed IPs get in directly; others must log in in one of the ways. |
| Pass credentials to upstream | Off | Forwards the `Authorization` header to the backend, for applications that also read it. When off and the list has users, the header is removed before the request is proxied. |

### IP rule addresses

Each rule takes one of:

- a single IPv4 or IPv6 address, for example `192.168.1.10`;
- a CIDR range, for example `10.0.0.0/8` or `2001:db8::/32`;
- `all`, which matches every IPv4 and IPv6 address.

**Private networks only** fills in these rules:

| Action | Address |
|---|---|
| Allow | `10.0.0.0/8` |
| Allow | `172.16.0.0/12` |
| Allow | `192.168.0.0/16` |
| Deny | `all` |

### User names and passwords

- User names cannot contain `:` and must be unique within the list.
- Passwords can be up to 72 characters, or 1,000 with argon2id.
- New users need a password. For existing users the password field shows **Unchanged**; leave it empty to keep the
  current password. If you rename a user, enter a password again.
- Passwords are never shown again after saving.

### Login options

**Login options** is collapsed, because few lists need it.

| Field | Default | Description |
|---|---|---|
| Paths without login | None | One path per line. `/ping` is one page, `/public/*` is everything below `/public/`. IP rules still apply with **Satisfy all**. |
| A client certificate is enough | Off | Visitors with a checked certificate need no login. Needs **Satisfy any**, and **Optional** [client certificates](host-options.md#client-certificates) on the host. |
| Text of the login prompt | The list's name | Shown by some browsers when they ask for a user name and password. |
| Hash of new passwords | bcrypt | **argon2id** uses about 46 MB of memory for each check, which makes guessing stolen hashes harder. Existing passwords keep their hash. |
| Check the hash on every request | Off | By default Caddy remembers checked passwords in memory, because the check is slow on purpose. |

A path is compared after `..` and encoded characters are resolved. A request that still has an encoded `..` always needs a
login. Do not exempt a path that your application uses for more than public files.

## Attach a list to a host

On the host's **Access** tab, choose the list in **Access list**, or **Public — no restriction** to remove it. The tab
summarises the chosen list: the number of IP rules and users, its sign-in service, and whether it needs IP rules OR login, or IP rules AND
login. See [Host options](host-options.md#access-tab).

The list applies to requests over HTTPS, and over plain HTTP when the host serves HTTP (**Force HTTPS** off, or TLS mode
**None (HTTP only)**). Changes to a list apply immediately to all hosts that use it.

## The Access Lists page

![The Access Lists page with each list, its IP rules, users, mode and the hosts that use it](images/access-lists-list.webp)

| Column | What it shows |
|---|---|
| Name | The list's name. |
| IP rules | The first two rules, for example `allow 10.0.0.0/8, deny all`, and **+N** for more. Hover for all rules. |
| Users | The number of users, or **None**. |
| Sign-in service | The product, or **None**. |
| Mode | **IP or login** or **IP and login** when the list has rules and a login; otherwise **IP** or **Login**. |
| Used by | The number of hosts that use the list, or **Not used**. |
| Updated | When the list was last changed. |

Select a row to open it. Viewers see the list read-only. The search box matches names, addresses, user names and the sign-in service.

## Edit and delete

To edit a list, select its row or choose **Edit** in the row menu, change it, and select **Save**.

To delete a list, choose **Delete** in the row menu and confirm. A list that is used by a host cannot be deleted,
including by a disabled host: remove it from those hosts first. The message names how many hosts use it.

On a server managed by a cluster primary, access lists are replicated from the primary and are read-only. See
[Cluster](cluster.md).

## Client IP addresses behind a proxy

IP rules normally see the address that connects to Caddy. If Caddy is behind a load balancer, reverse proxy or CDN,
that address is the proxy's, and every client would match the same rule.

Add the proxies to **Trusted proxies** in **Settings › Caddy** (see [Caddy settings](caddy-settings.md#client-ips)).
IP rules then use the client address from the `X-Forwarded-For` header. The header is read from right to left, and the
client IP is the first address that is not a trusted proxy, so a client cannot fake its address by adding its own
entries. List every proxy in front of Caddy, or clients are seen as the last proxy.

## Limits and interactions

- Access lists apply to hosts only. Streams do not support them.
- A host whose access list no longer exists denies every request with `403 Forbidden` instead of serving the site
  openly.
- A proxy host that uses Windows authentication (NTLM/Negotiate) cannot use a list with users, because both use the
  `Authorization` header. Use a list with IP rules only; the host editor refuses the combination.
- With HTTP/3 turned on, early data (0-RTT) stays disabled, so clients of hosts with IP rules do not get `425 Too Early`.

## Related

- [Sign-in services](sign-in-services.md)
- [Host options](host-options.md)
- [Caddy settings](caddy-settings.md)
- [Security](security.md)
- [Users](users.md)
