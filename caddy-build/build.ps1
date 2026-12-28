<#
.SYNOPSIS
    Compiles the Caddy build with plugins that is published with each Caddy Proxy Manager release, and its manifest.
.DESCRIPTION
    caddyserver.com's build server always builds the newest Caddy, so the manager cannot get the version it is pinned to
    (CaddyVersion.Tested) from there once plugins are needed. This script builds main.go with the versions locked in
    go.mod/go.sum, for every platform the manager runs on:
      caddy-with-plugins_<caddy version>_windows_<arch>.zip   caddy.exe, LICENSE (Caddy), THIRD-PARTY-LICENSES.txt
      caddy-plugin-build.json                                 names and SHA-512 of the archives; build.ps1 embeds it in the manager
    To move to another Caddy or newer plugins: go get <module>@<version>, go mod tidy, and commit go.mod and go.sum.
    Needs Go (the version in go.mod or newer).
#>
[CmdletBinding()]
param(
    # Release tag of Caddy Proxy Manager the archives are attached to, e.g. v1.7.0.
    [Parameter(Mandatory)] [ValidatePattern('^v\d+\.\d+\.\d+(-[0-9A-Za-z.\-]+)?$')] [string] $Tag,
    # GitHub repository of that release (owner/name).
    [string] $Repository = 'Pimzino/caddy-proxy-manager',
    [string] $OutDir = '',
    [string[]] $Architectures = @('amd64', 'arm64')
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $root 'artifacts/caddy' }
$OutDir = (New-Item -ItemType Directory -Force -Path $OutDir).FullName
$tags = 'nobadger,nomysql,nopgx' # as xcaddy and the official builds

function Invoke-Go {
    $output = & go @args
    if ($LASTEXITCODE -ne 0) { throw "go $($args -join ' ') failed (exit code $LASTEXITCODE)." }
    $output
}

$source = Get-Content -LiteralPath (Join-Path $root 'src/CaddyManager.Platform/Binary/CaddyVersion.cs') -Raw
$m = [regex]::Match($source, 'public const string Tested = "(v\d+\.\d+\.\d+)";')
if (-not $m.Success) { throw 'CaddyVersion.Tested was not found in CaddyVersion.cs.' }
$caddy = $m.Groups[1].Value

$saved = @{ GOOS = $env:GOOS; GOARCH = $env:GOARCH; CGO_ENABLED = $env:CGO_ENABLED }
$work = Join-Path $OutDir 'work'
Push-Location -LiteralPath $PSScriptRoot
try {
    $env:GOOS = 'windows'; $env:CGO_ENABLED = '0'
    $locked = Invoke-Go list -m -f '{{.Version}}' github.com/caddyserver/caddy/v2
    if ($locked -ne $caddy) { throw "caddy-build/go.mod has Caddy $locked, but CaddyVersion.Tested is $caddy. Update them together." }

    # The licenses of everything that is compiled in must accompany the binary.
    $env:GOARCH = $Architectures[0]
    Invoke-Go mod download | Out-Null
    $modules = Invoke-Go list -deps -tags $tags -f '{{with .Module}}{{if not .Main}}{{.Path}}|{{.Version}}|{{.Dir}}{{end}}{{end}}' . |
        Where-Object { $_ } | Sort-Object -Unique
    $licenses = [System.Text.StringBuilder]::new()
    [void]$licenses.AppendLine("Caddy $caddy with plugins, compiled by Caddy Proxy Manager. Licenses of the $($modules.Count) Go modules in this binary:")
    $unlicensed = @()
    foreach ($entry in $modules) {
        $path, $version, $dir = $entry -split '\|', 3
        [void]$licenses.AppendLine("`n$('=' * 100)`n$path $version`n$('=' * 100)")
        $files = @(Get-ChildItem -LiteralPath $dir -File | Where-Object { $_.Name -match '^(licen[sc]e|copying|notice|unlicense)' } | Sort-Object Name)
        if (-not ($files | Where-Object { $_.Name -notmatch '^notice' })) {
            $unlicensed += $path
            [void]$licenses.AppendLine("No license file in the module; see the headers of its source files: https://$path")
        }
        foreach ($f in $files) { [void]$licenses.AppendLine((Get-Content -LiteralPath $f.FullName -Raw)) }
    }
    # Code without a license may not be redistributed. ntlm-transport has no license file, but its source is under Apache 2.0.
    $unlicensed = @($unlicensed | Where-Object { $_ -ne 'github.com/caddyserver/ntlm-transport' })
    if ($unlicensed) { throw "These modules have no license, so they may not be published: $($unlicensed -join ', ')" }
    $caddyDir = Invoke-Go list -m -f '{{.Dir}}' github.com/caddyserver/caddy/v2

    $assets = [ordered]@{}
    foreach ($arch in $Architectures) {
        $env:GOARCH = $arch
        Remove-Item -Recurse -Force -LiteralPath $work -ErrorAction SilentlyContinue
        New-Item -ItemType Directory -Path $work | Out-Null
        Invoke-Go build -mod=readonly -trimpath -ldflags '-w -s' -tags $tags -o (Join-Path $work 'caddy.exe') . | Out-Null
        Copy-Item -LiteralPath (Join-Path $caddyDir 'LICENSE') -Destination (Join-Path $work 'LICENSE')
        Set-Content -LiteralPath (Join-Path $work 'THIRD-PARTY-LICENSES.txt') -Value $licenses.ToString() -Encoding utf8NoBOM
        $name = "caddy-with-plugins_$($caddy.TrimStart('v'))_windows_$arch.zip"
        $zip = Join-Path $OutDir $name
        Compress-Archive -Path (Join-Path $work '*') -DestinationPath $zip -Force
        $assets["windows_$arch"] = [ordered]@{ name = $name; sha512 = (Get-FileHash -LiteralPath $zip -Algorithm SHA512).Hash.ToLowerInvariant() }
        Write-Host ('{0} ({1:n1} MB)' -f $zip, ((Get-Item -LiteralPath $zip).Length / 1MB))
    }
    $manifest = Join-Path $OutDir 'caddy-plugin-build.json'
    [ordered]@{ caddyVersion = $caddy; repository = $Repository; tag = $Tag; assets = $assets } | ConvertTo-Json -Depth 4 |
        Set-Content -LiteralPath $manifest -Encoding utf8NoBOM
    Write-Host $manifest
} finally {
    Pop-Location
    foreach ($k in $saved.Keys) { [Environment]::SetEnvironmentVariable($k, $saved[$k]) }
    Remove-Item -Recurse -Force -LiteralPath $work -ErrorAction SilentlyContinue
}
