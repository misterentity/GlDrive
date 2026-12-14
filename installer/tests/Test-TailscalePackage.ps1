$ErrorActionPreference = 'Stop'
$installer = Split-Path -Parent $PSScriptRoot
. (Join-Path $installer 'TailscalePackage.ps1')
$package = Get-GlDriveTailscalePackage -Directory (Join-Path $installer 'deps')
$testDir = Join-Path ([IO.Path]::GetTempPath()) ('GlDrive-MsiTest-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $testDir
try {
    $fake = Join-Path $testDir $package.Name
    [IO.File]::WriteAllText($fake, 'invalid MSI')
    $rejected = $false
    try { Get-GlDriveTailscalePackage -Directory $testDir | Out-Null }
    catch {
        if ($_.Exception.Message -notlike '*SHA-256 mismatch*') { throw }
        $rejected = $true
    }
    if (-not $rejected) { throw 'Accepted a modified Tailscale package' }
    $setup = Get-Content -LiteralPath (Join-Path $installer 'GlDrive.iss') -Raw
    if ($setup -notmatch '(?m)^Name: "tailscale";.*Flags: unchecked checkedonce; Check: not IsTailscaleInstalled') {
        throw 'Tailscale must remain an optional task for new installs only'
    }
    if ($setup -notmatch "if not WizardIsTaskSelected\('tailscale'\) or IsTailscaleInstalled then Exit;" -or
        $setup -notmatch 'GetSHA256OfFile\(Msi\)') { throw 'Missing runtime prerequisite checks' }
    $uninstall = (($setup -split '\[UninstallRun\]')[1] -split '\[Code\]')[0]
    if ($uninstall -match 'tailscale') {
        throw 'GlDrive uninstall must not remove Tailscale'
    }
    Write-Host 'Verified package signature, checksum rejection, opt-in, existing-install guard and uninstall separation.'
} finally {
    if (Test-Path -LiteralPath $fake) { Remove-Item -LiteralPath $fake }
    Remove-Item -LiteralPath $testDir
}
