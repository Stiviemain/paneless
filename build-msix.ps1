#Requires -Version 5.1
<#
  Builds a Microsoft Store (or locally self-signed test) MSIX package into .\releases:
    Paneless-<version>-<rid>.msix

  Partner Center values come from parameters or environment variables:
    MSIX_PACKAGE_NAME           (from Partner Center -> Product Identity -> Package/Identity/Name)
    MSIX_PUBLISHER              (from Partner Center -> Product Identity -> Package/Identity/Publisher, e.g. CN=...)
    MSIX_PUBLISHER_DISPLAY_NAME (from Partner Center -> Product Identity -> PublisherDisplayName)

  When omitted, placeholder identity values are used so local packaging & inspection work out of the box.
  For Partner Center submission, Microsoft signs the uploaded .msix automatically; leave -SelfSign off.
  For local sideload testing or Windows App Certification Kit (WACK), pass -SelfSign.
#>
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Rid = 'win-x64',
    [string]$PackageName = $env:MSIX_PACKAGE_NAME,
    [string]$Publisher = $env:MSIX_PUBLISHER,
    [string]$PublisherDisplayName = $env:MSIX_PUBLISHER_DISPLAY_NAME,
    [string]$MsixVersion = '',
    [switch]$SelfSign,
    [string]$OutputDir = ''
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
Set-Location $root
if ([string]::IsNullOrWhiteSpace($OutputDir)) { $OutputDir = Join-Path $root 'releases' }

$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { $env:PATH = "$env:ProgramFiles\dotnet;$env:PATH" }

$arch = switch ($Rid) {
    'win-x64' { 'x64' }
    'win-arm64' { 'arm64' }
}

$usingPlaceholder = $false
if ([string]::IsNullOrWhiteSpace($PackageName)) { $PackageName = 'Stiviemain.Paneless'; $usingPlaceholder = $true }
if ([string]::IsNullOrWhiteSpace($Publisher)) { $Publisher = 'CN=Stiviemain'; $usingPlaceholder = $true }
if ([string]::IsNullOrWhiteSpace($PublisherDisplayName)) { $PublisherDisplayName = 'Stiviemain'; $usingPlaceholder = $true }

if ($usingPlaceholder) {
    Write-Warning "Using placeholder Store identity ($PackageName / $Publisher). For Microsoft Store upload, pass -PackageName, -Publisher, and -PublisherDisplayName from Partner Center."
}

$csproj = Join-Path $root 'src\Paneless.App\Paneless.App.csproj'
$version = ([xml](Get-Content -Raw $csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw 'No <Version> in Paneless.App.csproj' }

if ([string]::IsNullOrWhiteSpace($MsixVersion)) {
    if ($version -match '^(\d+)\.(\d+)\.(\d+)(-.+)?$') {
        $MsixVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3]).0"
        if ($Matches[4]) {
            Write-Host "Note: stripped prerelease suffix '$($Matches[4])' -> MSIX Version $MsixVersion (override with -MsixVersion)"
        }
    }
    else {
        throw "Could not derive a 4-part MSIX version from '$version'. Pass -MsixVersion M.m.p.0 explicitly."
    }
}
if ($MsixVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "MsixVersion '$MsixVersion' must have 4 numeric segments (Major.Minor.Build.Revision)."
}
if (-not $MsixVersion.EndsWith('.0')) {
    Write-Warning "MsixVersion '$MsixVersion' does not end in .0 (Microsoft Store reserves the 4th segment)."
}

$assetsDir = Join-Path $root 'packaging\msix\Assets'
$manifestTemplate = Join-Path $root 'packaging\msix\AppxManifest.template.xml'
if (-not (Test-Path $manifestTemplate)) { throw "Missing manifest template: $manifestTemplate" }
if (-not (Test-Path (Join-Path $assetsDir 'StoreLogo.png'))) {
    throw "Missing MSIX PNG assets in $assetsDir. Run: .\tools\make-msix-assets.ps1"
}

# --- Locate Windows 10/11 SDK tools (makeappx.exe, makepri.exe, signtool.exe)
$kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
$sdkBin = $null
if (Test-Path $kitsRoot) {
    $sdkBin = Get-ChildItem $kitsRoot -Directory -Filter '10.*' |
        Sort-Object { try { [version]$_.Name } catch { [version]'0.0.0.0' } } -Descending |
        ForEach-Object { Join-Path $_.FullName 'x64' } |
        Where-Object { Test-Path (Join-Path $_ 'makeappx.exe') } |
        Select-Object -First 1
}
if (-not $sdkBin) {
    throw "Windows SDK makeappx.exe was not found under '$kitsRoot'. Install the Windows 10/11 SDK (UWP/Desktop Bridge packaging tools)."
}
$makeappx = Join-Path $sdkBin 'makeappx.exe'
$makepri = Join-Path $sdkBin 'makepri.exe'
$signtool = Join-Path $sdkBin 'signtool.exe'
Write-Host "Paneless $version -> MSIX $MsixVersion ($Rid, SDK $(Split-Path (Split-Path $sdkBin -Parent) -Leaf))"

# --- Verify/download pinned scrcpy release (same pinned SHA-256 as build.ps1)
$ScrcpyVersion = '5.0.1'
$ScrcpyUrl = "https://github.com/Genymobile/scrcpy/releases/download/v$ScrcpyVersion/scrcpy-win64-v$ScrcpyVersion.zip"
$ScrcpySha256 = 'b12a2c4ee8be317422451fc7dcf8ee20a71b5ea7ef9ad73ddd825a25316227a5'

$cache = Join-Path $root 'build-cache'
New-Item -ItemType Directory -Path $cache -Force | Out-Null
$zip = Join-Path $cache "scrcpy-win64-v$ScrcpyVersion.zip"
if (-not (Test-Path $zip)) {
    Write-Host "Downloading scrcpy $ScrcpyVersion"
    Invoke-WebRequest $ScrcpyUrl -OutFile $zip -UseBasicParsing
}
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($hash -ne $ScrcpySha256) {
    Remove-Item $zip -ErrorAction SilentlyContinue
    throw "scrcpy download doesn't match the pinned SHA-256 ($hash). Not using it."
}

# --- Stage self-contained app + scrcpy + MSIX Assets + AppxManifest.xml
$stage = Join-Path $cache "msix-stage-$Rid"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
dotnet publish $csproj -c Release -r $Rid --self-contained true -o $stage -nologo -v q
if ($LASTEXITCODE) { throw 'dotnet publish failed' }

Get-ChildItem $stage -Filter '*.pdb' -Recurse -File | Remove-Item -Force -ErrorAction SilentlyContinue

$unz = Join-Path $cache "msix-scrcpy-unzip-$Rid"
if (Test-Path $unz) { Remove-Item $unz -Recurse -Force }
Expand-Archive $zip -DestinationPath $unz
$inner = Get-ChildItem $unz -Directory | Select-Object -First 1
Move-Item $inner.FullName (Join-Path $stage 'scrcpy')
Remove-Item $unz -Recurse -Force
foreach ($junk in 'open_a_terminal_here.bat', 'scrcpy-noconsole.vbs') {
    Remove-Item (Join-Path $stage "scrcpy\$junk") -ErrorAction SilentlyContinue
}

Copy-Item $assetsDir (Join-Path $stage 'Assets') -Recurse -Force

$esc = { param([string]$v) [System.Security.SecurityElement]::Escape($v) }
$manifestText = (Get-Content -Raw -Encoding UTF8 $manifestTemplate) `
    -replace '__PACKAGE_NAME__', (& $esc $PackageName) `
    -replace '__PUBLISHER__', (& $esc $Publisher) `
    -replace '__MSIX_VERSION__', (& $esc $MsixVersion) `
    -replace '__ARCH__', (& $esc $arch) `
    -replace '__PUBLISHER_DISPLAY_NAME__', (& $esc $PublisherDisplayName)

$manifestOut = Join-Path $stage 'AppxManifest.xml'
[System.IO.File]::WriteAllText($manifestOut, $manifestText, (New-Object System.Text.UTF8Encoding($false)))

# --- Generate resources.pri in stage root (keeping priconfig outside stage)
if (Test-Path $makepri) {
    $priConfig = Join-Path $cache "priconfig-$Rid.xml"
    $priOut = Join-Path $stage 'resources.pri'
    & $makepri createconfig /cf $priConfig /dq en-US_de-DE_fr-FR /o | Out-Null
    if ($LASTEXITCODE) { throw "makepri createconfig failed ($LASTEXITCODE)" }
    & $makepri new /pr $stage /cf $priConfig /mn $manifestOut /of $priOut /o | Out-Null
    if ($LASTEXITCODE) { throw "makepri new failed ($LASTEXITCODE)" }
}

# --- Pack .msix
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$msixPath = Join-Path $OutputDir "Paneless-$version-$Rid.msix"
if (Test-Path $msixPath) { Remove-Item $msixPath -Force }
& $makeappx pack /d $stage /p $msixPath /o
if ($LASTEXITCODE) { throw "makeappx pack failed ($LASTEXITCODE)" }

# --- Optional local self-signing (for sideloading & WACK only; Partner Center signs uploads automatically)
if ($SelfSign) {
    if (-not (Test-Path $signtool)) { throw "signtool.exe not found at '$signtool'" }
    $cert = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object { $_.Subject -eq $Publisher -and $_.HasPrivateKey -and ($_.EnhancedKeyUsageList | Where-Object { $_.ObjectId -eq '1.3.6.1.5.5.7.3.3' }) } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1
    if (-not $cert) {
        $cert = New-SelfSignedCertificate -Type Custom -Subject $Publisher -KeyUsage DigitalSignature `
            -CertStoreLocation 'Cert:\CurrentUser\My' `
            -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
        Write-Host "Created self-signed code-signing cert $($cert.Thumbprint) for $Publisher"
    }
    $cerPath = [System.IO.Path]::ChangeExtension($msixPath, '.cer')
    Export-Certificate -Cert $cert -FilePath $cerPath | Out-Null
    & $signtool sign /fd SHA256 /sha1 $cert.Thumbprint $msixPath
    if ($LASTEXITCODE) { throw "signtool sign failed ($LASTEXITCODE)" }
    Write-Host "Self-signed for local testing. To install locally or run WACK, trust '$cerPath' in LocalMachine\TrustedPeople (as Administrator). Do not rely on self-signing for Store distribution — upload an unsigned .msix to Partner Center so Microsoft signs it."
}

$item = Get-Item $msixPath
Write-Host ("Built {0} ({1:N1} MB)" -f $item.FullName, ($item.Length / 1MB))
