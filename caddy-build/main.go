// Caddy with the plugins the built-in features of Caddy Proxy Manager need (CaddyPluginBuild.cs lists the same packages).
//
// Left out because their repositories have no license, so we may not redistribute them (checked 2026-12-28):
// caddy-dns/digitalocean, caddy-dns/duckdns, caddy-dns/namecheap, caddy-dns/namesilo, caddy-dns/vultr.
// TODO: check again with every Caddy or plugin update (see CLAUDE.md) and add the ones that have a license by then.
package main

import (
	_ "github.com/caddy-dns/acmedns"
	_ "github.com/caddy-dns/alidns"
	_ "github.com/caddy-dns/azure"
	_ "github.com/caddy-dns/bunny"
	_ "github.com/caddy-dns/cloudflare"
	_ "github.com/caddy-dns/desec"
	_ "github.com/caddy-dns/dnsimple"
	_ "github.com/caddy-dns/gandi"
	_ "github.com/caddy-dns/godaddy"
	_ "github.com/caddy-dns/googleclouddns"
	_ "github.com/caddy-dns/ionos"
	_ "github.com/caddy-dns/linode"
	_ "github.com/caddy-dns/netlify"
	_ "github.com/caddy-dns/ovh"
	_ "github.com/caddy-dns/porkbun"
	_ "github.com/caddy-dns/powerdns"
	_ "github.com/caddy-dns/rfc2136"
	_ "github.com/caddy-dns/route53"
	caddycmd "github.com/caddyserver/caddy/v2/cmd"
	_ "github.com/caddyserver/caddy/v2/modules/standard"
	_ "github.com/caddyserver/ntlm-transport"
	_ "github.com/mholt/caddy-l4"
	_ "github.com/pberkel/caddy-storage-redis"
)

func main() { caddycmd.Main() }
