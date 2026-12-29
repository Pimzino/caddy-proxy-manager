# PHP

A static site can run PHP applications such as WordPress. Caddy passes the scripts to a PHP that you install and keep running on the server. PHP is not part of Caddy Proxy Manager: you choose the version and install its updates yourself. Creating and changing sites needs the Operator or Admin role; the variables for PHP and the folder as PHP sees it need the Admin role.

## How it works

PHP runs as a separate program, `php-cgi.exe`, which waits for requests on a local port with the FastCGI protocol. For each request to the site, Caddy decides:

1. A script is passed to PHP, and PHP's answer goes to the visitor.
2. Any other existing file, such as an image or a style sheet, is sent by Caddy itself.
3. With **Send unknown addresses to the index script** on, everything else goes to `index.php`, which is what WordPress, Laravel and most other applications expect.

## Install PHP and keep it running

These steps run PHP with a scheduled task, which Windows includes. You need an elevated PowerShell.

1. Download the **Non Thread Safe** x64 zip of PHP from https://windows.php.net/download/ and extract it, for example to `C:\PHP`. Install the Visual C++ Redistributable that the download page names.
2. Copy `php.ini-production` to `php.ini` in the same folder, and turn on the extensions that your application needs.
3. Give the account `LOCAL SERVICE` read access to the site's folder, and write access only where the application stores uploads.
4. Create a start script, for example `C:\PHP\start-php.cmd`:

   ```text
   set PHP_FCGI_CHILDREN=8
   C:\PHP\php-cgi.exe -b 127.0.0.1:9000 -c C:\PHP\php.ini
   ```

5. Register it so that it starts with Windows, and start it now:

   ```powershell
   $action    = New-ScheduledTaskAction -Execute 'C:\PHP\start-php.cmd'
   $trigger   = New-ScheduledTaskTrigger -AtStartup
   $principal = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\LOCAL SERVICE' -LogonType ServiceAccount
   $settings  = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
   Register-ScheduledTask -TaskName 'PHP FastCGI' -Action $action -Trigger $trigger -Principal $principal -Settings $settings
   Start-ScheduledTask -TaskName 'PHP FastCGI'
   ```

`PHP_FCGI_CHILDREN` is the number of requests PHP can work on at the same time. Without it, `php-cgi.exe` answers one request after the other and ends after 500 requests. With it, the first process replaces the ones that end.

A program that runs any executable as a Windows service works too, with the same command and variable.

> [!WARNING]
> Always use `127.0.0.1` in `-b`. FastCGI has no password: whoever can reach the port can make PHP run any PHP file it can read. **Server › Readiness** warns when the port is also open on the network.

## Turn on PHP for a site

![The PHP section of a static site with the address of PHP, the switch for the index script and the variables](images/static-site-php.webp)

1. Copy the application into a dedicated folder and add it as a [static site](static-sites.md#add-a-static-site) with that folder as the **Root folder**.
2. On the **Details** tab, open **PHP** and turn on **Run PHP scripts**.
3. Enter the **PHP address**, for example `127.0.0.1:9000`, and press Enter.
4. Save. The manager asks PHP for an answer. If there is none, the site is saved with a warning that says why.

| Field | Default | Description |
|---|---|---|
| Run PHP scripts | off | Passes scripts to PHP. |
| PHP address | `127.0.0.1:9000` | Address and port of PHP. With several, each request goes to the least busy one, and one that is stopped is skipped. |
| Send unknown addresses to the index script | on | Needed by applications with their own page addresses. Turn it off for single PHP files among HTML pages; unknown addresses then get `404`. |
| Index script | `index.php` | Also used as the start page of a folder. |
| Script extensions | `.php` | Files that are passed to PHP. |
| Site folder as PHP sees it | empty | Only when PHP runs on another computer or in a container, where the folder has another path. Admin only. |
| Variables for PHP | empty | One `name = value` per line, available in `$_SERVER`. Values may contain request placeholders such as `{http.request.host}`. Admin only. |
| Longest script run (seconds) | none | Visitors get an error when PHP sends nothing for this long. `1` to `86400`. |
| Connection timeout (seconds) | `3` | Time to connect to PHP. |
| Upload timeout (seconds) | none | Time to pass a request on to PHP. |
| Uploads without a stated length up to (KiB) | `4` | PHP needs the length of an upload. Browsers state it; some programs do not. Caddy then reads the upload into memory up to this size to measure it, and answers `411` when it is longer. |
| Write PHP errors to the Caddy log | off | What PHP sends to its error output appears in the Caddy log. See [Logs](logs.md). |
| Pass the real folder when the root folder is a link | off | For deployments that switch a link between versions. |

- Every signed-in user can read the variables. Keep passwords in the configuration of the application, such as `wp-config.php`.
- A folder with both `index.html` and `index.php` shows `index.php`. With only `index.html`, turn off **Send unknown addresses to the index script**.
- PHP cannot be combined with **Single-page application fallback** or with [templates](static-sites.md#templates).
- Upload limits also exist in PHP: `upload_max_filesize` and `post_max_size` in `php.ini`. Caddy has a limit only if you set a [largest request body](host-options.md#largest-request-body).

## Script files stay private

The source of a script often contains passwords. Script files are never sent as text, whether or not PHP is set up for the site. With PHP:

- When PHP is stopped, scripts answer `502`. When **Run PHP scripts** is off again, they answer `404`.
- Files with the extensions `.php`, `.phtml`, `.phar`, `.phps` and `.inc` that PHP does not run answer `404`, and so do copies such as `config.php.bak` or `config.php~`.
- Only scripts that exist are run. An address such as `/uploads/photo.jpg/x.php` does not run the image.
- The [hidden files](static-sites.md#hidden-files) of static sites stay hidden.

A static site without PHP answers `404` for `.php`, `.phtml`, `.phps` and `.inc` files and for copies such as `config.php.bak`. Files that are meant as downloads are still sent: `.phar` files, and archives such as `plugin.php.zip`.

To offer the source of a script as a download, put it in an archive, or add a [custom Caddy route](host-options.md#custom-caddy-routes) for its path:

```json
[
  {
    "match": [{ "path": ["/examples/*.php"] }],
    "handle": [{ "handler": "file_server", "root": "D:\\sites\\www" }]
  }
]
```

## When pages show an error

| Visitors see | Check |
|---|---|
| `502` | PHP is not running, or the address is wrong. Open **Server › Readiness** and run the checks: **PHP at …** shows the reason. |
| `504`, or an error after a fixed time | The script takes longer than **Longest script run (seconds)**. |
| "No input file specified." | PHP cannot read the script. Check the access rights of the account that runs PHP, and **Site folder as PHP sees it**. |
| `404` for a script that exists | Its extension is not one of the **Script extensions**. |
| `400` | The address contains a short name such as `ADMINI~1`, a `:` or an encoded slash that would select another script. |

## Related

- [Static sites](static-sites.md)
- [Host options](host-options.md)
- [Readiness](readiness.md)
