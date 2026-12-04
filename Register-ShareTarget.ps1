<#
.SYNOPSIS
    Registers Clip2PC as a Windows 11 Share Sheet target (windows.shareTarget)
    using a Sparse Package manifest and a local self-signed developer certificate.
#>
[CmdletBinding()]
param(
    [string]$TargetDir = ""
)

$ErrorActionPreference = "Stop"

$ProjectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$ManifestSource = Join-Path $ProjectRoot "Package.appxmanifest"
$AssetsSource = Join-Path $ProjectRoot "Assets"

if (-not (Test-Path $ManifestSource)) {
    throw "Package.appxmanifest not found at: $ManifestSource"
}

if ([string]::IsNullOrWhiteSpace($TargetDir)) {
    $releaseDir = Join-Path $ProjectRoot "Clip2PC-Release"
    if (Test-Path (Join-Path $releaseDir "Clip2PC.exe")) {
        $TargetDir = $releaseDir
    } else {
        $TargetDir = $ProjectRoot
    }
}

$ExePath = Join-Path $TargetDir "Clip2PC.exe"
if (-not (Test-Path $ExePath)) {
    throw "Clip2PC.exe not found in '$TargetDir'. Run 'dotnet publish -c Release -o Clip2PC-Release' first."
}

Write-Host "==> Preparing Sparse Package layout in: $TargetDir" -ForegroundColor Cyan

# 1. Generate or reuse local developer self-signed cert (CN=DevInsightt)
$Publisher = "CN=DevInsightt"
$cert = Get-ChildItem Cert:\CurrentUser\My |
    Where-Object { $_.Subject -eq $Publisher -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(7) } |
    Sort-Object NotAfter -Descending |
    Select-Object -First 1

if (-not $cert) {
    Write-Host "==> Generating self-signed code-signing certificate ($Publisher)..." -ForegroundColor Cyan
    $cert = New-SelfSignedCertificate `
        -Type Custom `
        -Subject $Publisher `
        -KeyUsage DigitalSignature `
        -FriendlyName "Clip2PC Local Share Target Dev Cert" `
        -CertStoreLocation "Cert:\CurrentUser\My" `
        -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}") `
        -NotAfter (Get-Date).AddYears(5)
} else {
    Write-Host "==> Reusing existing certificate: $($cert.Thumbprint)" -ForegroundColor Green
}

# 2. Trust the certificate in Cert:\CurrentUser\Root
$rootStore = New-Object System.Security.Cryptography.X509Certificates.X509Store("Root", "CurrentUser")
$rootStore.Open("ReadWrite")
try {
    $alreadyTrusted = $rootStore.Certificates | Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
    if (-not $alreadyTrusted) {
        Write-Host "==> Trusting certificate in Cert:\CurrentUser\Root..." -ForegroundColor Cyan
        $rootStore.Add($cert)
    } else {
        Write-Host "==> Certificate already trusted in Cert:\CurrentUser\Root." -ForegroundColor Green
    }
} finally {
    $rootStore.Close()
}

# 3. Sign Clip2PC.exe so Windows trusts the Sparse Package host executable
try {
    $sig = Set-AuthenticodeSignature -FilePath $ExePath -Certificate $cert -HashAlgorithm SHA256
    Write-Host "==> Signed Clip2PC.exe ($($sig.Status))" -ForegroundColor Green
} catch {
    Write-Warning "Could not sign Clip2PC.exe: $($_.Exception.Message)"
}

# 4. Stage AppxManifest.xml and Assets\ in TargetDir
$AppxManifestPath = Join-Path $TargetDir "AppxManifest.xml"
Copy-Item -Path $ManifestSource -Destination $AppxManifestPath -Force

if (Test-Path $AssetsSource) {
    $AssetsDest = Join-Path $TargetDir "Assets"
    if ($AssetsSource -ne $AssetsDest) {
        New-Item -ItemType Directory -Path $AssetsDest -Force | Out-Null
        Copy-Item -Path (Join-Path $AssetsSource "*") -Destination $AssetsDest -Recurse -Force
    }
}

# 5. Remove any previous Clip2PC Appx registration and register Sparse Package
$existingPkg = Get-AppxPackage -Name "Clip2PC" -ErrorAction SilentlyContinue
if ($existingPkg) {
    Write-Host "==> Removing previous Clip2PC package registration..." -ForegroundColor Yellow
    $existingPkg | Remove-AppxPackage
}

Write-Host "==> Registering Windows 11 Share Target Sparse Package..." -ForegroundColor Cyan
Add-AppxPackage -Register $AppxManifestPath -ExternalLocation $TargetDir

Write-Host "==> Clip2PC Share Target registered successfully!" -ForegroundColor Green
Write-Host "    Right-click any file or text -> Share -> Clip2PC." -ForegroundColor Gray
