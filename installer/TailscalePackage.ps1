# Only the setup EXE ships this prerequisite. App-only updates never install a VPN.
function Get-GlDriveTailscalePackage {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Directory)

    $name = 'tailscale-setup-1.106.4-amd64.msi'
    $expected = '9686848637E3F499532EF714BFE30709B15515F2B9A7173DA95CC0CA549AC3AD'
    $file = Join-Path $Directory $name
    $download = -not (Test-Path -LiteralPath $file -PathType Leaf)
    $candidate = $file
    if ($download) {
        $candidate = Join-Path $Directory ("tailscale-setup-{0}-amd64.msi" -f [guid]::NewGuid())
    }
    try {
        if ($download) {
            Invoke-WebRequest -Uri "https://pkgs.tailscale.com/stable/$name" -OutFile $candidate -UseBasicParsing -ErrorAction Stop
        }
        if ((Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash -ne $expected) {
            throw 'Tailscale MSI SHA-256 mismatch. Check the pinned version and the official installer.'
        }
        $signature = Get-AuthenticodeSignature -LiteralPath $candidate
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '^CN=Tailscale Inc\.,') {
            throw 'Expected a valid Tailscale Inc. signature on the MSI.'
        }
        if ($download) { [IO.File]::Move($candidate,$file) }
        return [pscustomobject]@{ Name = $name; SHA256 = $expected }
    }
    finally {
        if ($download -and (Test-Path -LiteralPath $candidate)) {
            Remove-Item -LiteralPath $candidate -ErrorAction SilentlyContinue
        }
    }
}
