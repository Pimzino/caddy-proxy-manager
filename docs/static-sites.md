# Static sites

A static site serves files from a folder on the server or on a network share, including single-page applications built with React, Angular or Vue. Viewers can open static sites read-only. Creating and changing them needs the Operator or Admin role, and a network share (UNC path) as the root folder needs the Admin role.

## The Static Sites page

Open **Sites › Static Sites**. The page works like the [Proxy Hosts page](proxy-hosts.md#the-proxy-hosts-page). The **Folder** column shows the root folder, with a **SPA** badge when the single-page application fallback is on and a **Browse** badge when directory browsing is on.

The search box also matches the root folder.

## Add a static site

1. Copy the site's files into a dedicated folder, for example `D:\Sites\intranet`.
2. Open **Sites › Static Sites** and select **Add static site**.
3. On the **Details** tab, add the names in **Domain names**. See [Domain names](proxy-hosts.md#domain-names).
4. Enter the **Root folder**.
5. Turn on **Single-page application fallback** if the site is a single-page application with client-side routes.
6. Select **Create**.

## Files settings

![The Details tab of a static site with the root folder, directory browsing with a time format for plain-text listings, and the single-page application fallback](images/static-site-details.webp)

| Field | Default | Description |
|---|---|---|
| Root folder | empty | Required. An absolute local path or UNC share that holds the site's files. Select **Browse** to [choose it on the server](management-ui.md#choose-a-file-or-folder-on-the-server). |
| Directory browsing | off | Lists the folder contents when a folder has no index file. |
| Time format of plain-text listings | empty | Shown with **Directory browsing** on. How plain-text listings write the time a file was changed. Empty uses Caddy's format, such as `November 5, 2026 at 09:30:12`. See [Plain-text listings](#plain-text-listings). |
| Single-page application fallback | off | Serves `/index.html` for paths that do not exist, so client-side routes work. |
| Compression | on | Compresses responses with zstd or gzip when the client supports it. |

- For a folder, Caddy serves `index.html` (or `index.txt`) when it exists.
- With the single-page application fallback on, an existing file or folder is still served as usual. Only paths that do not exist get `/index.html`.

Three groups below the switches are closed until you need them: **PHP** (see [PHP](php.md)), **File options** and **Templates**. **Compression options** under **Performance** are described in [Host options](host-options.md#compression-options).

## File options

| Field | Default | Description |
|---|---|---|
| Files shown for a folder | `index.html`, `index.txt` | File names in the order they are tried. |
| Hidden files | empty | Files and folders that answer `404` and are not listed. A name or pattern such as `*.bak` applies everywhere; a path such as `/private` starts at the root folder. Upper and lower case do not matter. |
| Use compressed copies | none | Sends `app.js.br`, `app.js.zst` or `app.js.gz` instead of `app.js` when that file exists and the browser supports it. |
| Correct the slash at the end of addresses | on | Redirects `/folder` to `/folder/` and `/file/` to `/file`. |
| Status of every file | `200` | For example `503` for a maintenance site. |
| Files with ETags | empty | Extension of files that contain the ETag, in quotes, of the file they are named after: `app.js.etag` for `app.js`. |

With **Directory browsing** on, the group also has:

| Field | Default | Description |
|---|---|---|
| Sort listings by | name | Name, name with folders first, size or date. Visitors can still change the order. |
| Largest, newest or last first | off | Reverses the order. |
| Most entries in a listing | `10000` | The rest is left out. |
| Show where links point to | off | Shows the target of symbolic links. |
| Listing page of your own | empty | Admin only. Path of a Go HTML template that replaces Caddy's listing page. Its folder must be one that [may be served](#folders-you-can-use). |

## Templates

With **Execute templates** on, Caddy executes Go templates in the text files of the site before it sends them, for example `{{include "/header.html"}}` or `{{now | date "2006"}}`. See https://caddyserver.com/docs/caddyfile/directives/templates for the functions.

| Field | Default | Description |
|---|---|---|
| Content types | `text/html`, `text/plain`, `text/markdown` | Files of these types are executed. |
| Opening delimiter, Closing delimiter | `{{`, `}}` | Change both when the files use `{{ }}` for something else, such as Vue. |

> [!WARNING]
> A template can read every file in the root folder and the environment variables of the Caddy service, so only admins can turn templates on or change them, and only admins can change the root folder of a site that uses them. Turn templates on only for folders whose authors you trust. They cannot be combined with PHP, because text that a visitor enters could then be executed.

## Plain-text listings

A client that sends `Accept: text/plain`, such as a script, gets the listing as text instead of HTML: one line per entry with the name, the size and the time it was changed, separated by tabs. For example:

```powershell
curl.exe -H "Accept: text/plain" https://downloads.corp.example.com/
```

**Time format of plain-text listings** sets how that time is written. Write the format with Go's reference time, `Mon Jan 2 15:04:05 MST 2006`: each part of it stands for the same part of the file's time. With [templates](#templates) on, only admins can change it, and it may only contain letters, digits, spaces and `: / . , _ + - ( )`.

| Format | Example |
|---|---|
| `2006-01-02 15:04` | `2026-11-05 09:30` |
| `2006-01-02T15:04:05Z07:00` | `2026-11-05T09:30:12Z` |
| `02/01/2006 15:04:05 MST` | `05/11/2026 09:30:12 UTC` |
| `Jan 2, 2006 3:04 PM` | `Nov 5, 2026 9:30 AM` |

- A format without any part of the reference time, such as `YYYY-MM-DD` or `dd.MM.yyyy`, is refused, because Caddy would print it as it is.
- The format can have up to 64 characters, and no tabs or line breaks.
- The HTML listing that browsers see is not affected.
- The format needs Caddy `v2.11.9` or later. With an older Caddy, plain-text listings use Caddy's format, and saving shows a warning.

## Folders you can use

Caddy runs as the LocalSystem account, so it reads the folder as the computer.

- For a share, enter the UNC path, such as `\\fileserver\web\intranet`, and grant read access to the computer account (`DOMAIN\SERVER$`).
- Only admins can set a UNC path, or a drive letter that is mapped to a share. An operator can edit a static site whose UNC root an admin set, as long as the root stays the same.

These roots are refused for everyone:

- a drive root such as `D:\`;
- an administrative share such as `\\server\C$`;
- the Windows folder, the Program Files folders and the Caddy Proxy Manager program folder;
- the Caddy Proxy Manager data folder, Caddy's storage folder, the certificate store and the shared Caddy storage folder of a cluster;
- any folder inside or above one of those folders;
- paths without a drive letter such as `/sites`, relative paths, paths with `..`, paths with a placeholder (`{…}`), short names such as `PROGRA~1`, and device paths that start with `\\?\` or `\\.\`.

Symbolic links and junctions on local drives are resolved before the check. A link that leads to a share counts as a UNC path. A root is refused when it contains a link whose target cannot be checked, for example a link that leads back to itself; enter the folder the link leads to instead.

> [!NOTE]
> If a root becomes one of these folders later, for example after the certificate store moves, the site answers `403` with "403 Forbidden - this folder may not be served" until you change the root folder.

## Hidden files

Caddy never serves some files, whether or not directory browsing is on:

- files and folders whose names start with a dot, such as `.git`, `.env` or `.htpasswd`, get `404`;
- `web.config` gets `404`;
- dotfiles are left out of directory listings.

Hide more files with **Hidden files** under [File options](#file-options). Scripts have their own rules: see [PHP](php.md#script-files-stay-private).

The `/.well-known/` folder is served, so files such as `security.txt` work. Dotfiles and `web.config` inside it are still hidden, and it is never listed.

## Related

- [PHP](php.md)
- [Host options](host-options.md)
- [Proxy hosts](proxy-hosts.md)
- [Security](security.md)
