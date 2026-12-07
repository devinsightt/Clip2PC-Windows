<#
.SYNOPSIS
    Builds and signs a lightweight Sparse MSIX package (Clip2PC.msix) for Windows 11
    Direct Share (windows.shareTarget) without requiring Developer Mode.

.DESCRIPTION
    1. Auto-detects the latest Windows 10/11 SDK MakeAppx.exe and SignTool.exe.
    2. Generates (or reuses) a local self-signed Code Signing certificate matching
       the Publisher in Package.appxmanifest (CN=DevInsightt), exporting:
       - certs/Clip2PC.pfx (git-ignored private key)
       - certs/Clip2PC.cer (public cert bundled in the installer)
    3. Stages only AppxManifest.xml and Assets/ into a temporary folder.
    4. Packs Clip2PC.msix with MakeAppx.exe (/nv) and signs it (SHA256) with SignTool.exe.
#>
[CmdletBinding()]
param(
    [string]$OutputDir = "",
    [string]$CertPassword = ""
)

$ErrorActionPreference = "Stop"

$ProjectRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $ProjectRoot "Clip2PC-Release"
}

if ([string]::IsNullOrWhiteSpace($CertPassword)) {
    $CertPassword = if (-not [string]::IsNullOrWhiteSpace($env:CLIP2PC_PFX_PASSWORD)) {
        $env:CLIP2PC_PFX_PASSWORD
    } else {
        "Clip2PC_Local_Signing_Key!"
    }
}

$ManifestSource = Join-Path $ProjectRoot "Package.appxmanifest"
if (-not (Test-Path $ManifestSource)) {
    $ManifestSource = Join-Path $ProjectRoot "AppxManifest.xml"
}
if (-not (Test-Path $ManifestSource)) {
    throw "Package.appxmanifest (or AppxManifest.xml) not found in $ProjectRoot."
}

$AssetsSource = Join-Path $ProjectRoot "Assets"
if (-not (Test-Path $AssetsSource)) {
    throw "Assets folder not found at $AssetsSource."
}

# Read Publisher directly from manifest to guarantee exact match (CN=DevInsightt)
[xml]$manifestXml = Get-Content $ManifestSource
$Publisher = $manifestXml.Package.Identity.Publisher
if ([string]::IsNullOrWhiteSpace($Publisher)) {
    $Publisher = "CN=DevInsightt"
}

# 1. Auto-detect latest Windows SDK MakeAppx.exe and SignTool.exe under Windows Kits\10\bin\*\x64\
$sdkBinRoot = "${env:ProgramFiles(x86)}\Windows Kits\10\bin"
if (-not (Test-Path $sdkBinRoot)) {
    $sdkBinRoot = "$env:ProgramFiles\Windows Kits\10\bin"
}

$sdkVersionDirs = @()
if (Test-Path $sdkBinRoot) {
    $sdkVersionDirs = Get-ChildItem -Path $sdkBinRoot -Directory |
        Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
        Sort-Object { [Version]$_.Name } -Descending
}

$MakeAppx = $null
$SignTool = $null
foreach ($dir in $sdkVersionDirs) {
    $x64Dir = Join-Path $dir.FullName "x64"
    $candidateMake = Join-Path $x64Dir "MakeAppx.exe"
    $candidateSign = Join-Path $x64Dir "SignTool.exe"
    if ((Test-Path $candidateMake) -and (Test-Path $candidateSign)) {
        $MakeAppx = $candidateMake
        $SignTool = $candidateSign
        break
    }
}

if (-not $MakeAppx -or -not $SignTool) {
    throw "Could not find Windows SDK x64 MakeAppx.exe and SignTool.exe under '$sdkBinRoot\*\x64\'. Install the Windows 10/11 SDK (e.g. via Visual Studio Installer or 'winget install Microsoft.WindowsSDK.10.0.22621')."
}

Write-Host "==> Using MakeAppx: $MakeAppx" -ForegroundColor Cyan
Write-Host "==> Using SignTool: $SignTool" -ForegroundColor Cyan

# 2. Ensure Code Signing certificate exists and export .pfx + .cer to certs/
$CertsDir = Join-Path $ProjectRoot "certs"
New-Item -ItemType Directory -Path $CertsDir -Force | Out-Null

$PfxPath = Join-Path $CertsDir "Clip2PC.pfx"
$CerPath = Join-Path $CertsDir "Clip2PC.cer"
$SecurePwd = ConvertTo-SecureString -String $CertPassword -Force -AsPlainText

if (-not (Test-Path $PfxPath)) {
    $cert = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object {
            $_.Subject -eq $Publisher -and
            $_.HasPrivateKey -and
            $_.NotAfter -gt (Get-Date).AddDays(7)
        } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1

    if (-not $cert) {
        Write-Host "==> Generating self-signed Code Signing certificate ($Publisher)..." -ForegroundColor Cyan
        $cert = New-SelfSignedCertificate `
            -Type Custom `
            -Subject $Publisher `
            -KeyUsage DigitalSignature `
            -FriendlyName "Clip2PC Code Signing" `
            -CertStoreLocation "Cert:\CurrentUser\My" `
            -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}") `
            -NotAfter (Get-Date).AddYears(5)
    } else {
        Write-Host "==> Reusing existing certificate from CurrentUser\My: $($cert.Thumbprint)" -ForegroundColor Green
    }

    Export-PfxCertificate -Cert $cert -FilePath $PfxPath -Password $SecurePwd | Out-Null
    Export-Certificate -Cert $cert -FilePath $CerPath -Type CERT | Out-Null
    Write-Host "==> Exported PFX ($PfxPath) and CER ($CerPath)" -ForegroundColor Green
} elseif (-not (Test-Path $CerPath)) {
    $pfxCert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(
        $PfxPath,
        $CertPassword,
        [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::Exportable)
    Export-Certificate -Cert $pfxCert -FilePath $CerPath -Type CERT | Out-Null
    Write-Host "==> Exported public CER from existing PFX: $CerPath" -ForegroundColor Green
} else {
    Write-Host "==> Using existing signing certificate files in $CertsDir" -ForegroundColor Green
}

# 3. Stage ONLY AppxManifest.xml and Assets/ in a clean temp directory
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$MsixPath = Join-Path $OutputDir "Clip2PC.msix"
$StagingDir = Join-Path ([System.IO.Path]::GetTempPath()) ("Clip2PC_SparseMsix_" + [Guid]::NewGuid().ToString("N"))

try {
    New-Item -ItemType Directory -Path $StagingDir -Force | Out-Null
    Copy-Item -Path $ManifestSource -Destination (Join-Path $StagingDir "AppxManifest.xml") -Force
    Copy-Item -Path $AssetsSource -Destination (Join-Path $StagingDir "Assets") -Recurse -Force

    Write-Host "==> Packing sparse MSIX package..." -ForegroundColor Cyan
    & $MakeAppx pack /nv /d $StagingDir /p $MsixPath /o
    if ($LASTEXITCODE -ne 0) {
        throw "MakeAppx.exe failed with exit code $LASTEXITCODE."
    }

    Write-Host "==> Signing Clip2PC.msix (SHA256)..." -ForegroundColor Cyan
    & $SignTool sign /fd SHA256 /f $PfxPath /p $CertPassword $MsixPath
    if ($LASTEXITCODE -ne 0) {
        throw "SignTool.exe failed with exit code $LASTEXITCODE."
    }

    # Also copy AppxManifest.xml to OutputDir for reference
    Copy-Item -Path $ManifestSource -Destination (Join-Path $OutputDir "AppxManifest.xml") -Force

    Write-Host "==> Built and signed sparse package: $MsixPath" -ForegroundColor Green
} finally {
    if (Test-Path $StagingDir) {
        Remove-Item -Path $StagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
