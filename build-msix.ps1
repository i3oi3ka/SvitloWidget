param(
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"

$projectRoot = $PSScriptRoot
$outputDir = Join-Path $projectRoot "bin\Release\net8.0-windows10.0.22621.0\win-x64"
$distDir = Join-Path $projectRoot "dist"
$msixPath = Join-Path $distDir "VinnytsiaLightWidget.msix"
$cerPath = Join-Path $distDir "VinnytsiaLightWidget.cer"
$subject = "CN=VinnytsiaLightWidget"

if (-not $SkipBuild) {
    Write-Host "Building VinnytsiaLightWidget (Release)..."
    dotnet build (Join-Path $projectRoot "VinnytsiaLightWidget.csproj") -c Release
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed with exit code $LASTEXITCODE"
    }
}

$buildToolsRoot = Join-Path $env:USERPROFILE ".nuget\packages\microsoft.windows.sdk.buildtools"
$makeAppx = Get-ChildItem $buildToolsRoot -Recurse -Filter "makeappx.exe" -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match "\\x64\\makeappx\.exe$" } |
    Select-Object -First 1 -ExpandProperty FullName
$signTool = Get-ChildItem $buildToolsRoot -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match "\\x64\\signtool\.exe$" } |
    Select-Object -First 1 -ExpandProperty FullName

if (-not $makeAppx -or -not $signTool) {
    throw "Could not find makeappx.exe or signtool.exe in $buildToolsRoot"
}

New-Item -ItemType Directory -Force -Path $distDir | Out-Null

Write-Host "Packing MSIX..."
& $makeAppx pack /d $outputDir /p $msixPath /o
if ($LASTEXITCODE -ne 0) {
    throw "makeappx.exe failed with exit code $LASTEXITCODE"
}

$cert = Get-ChildItem "Cert:\CurrentUser\My" |
    Where-Object {
        $_.Subject -eq $subject -and
        $_.HasPrivateKey -and
        $_.NotAfter -gt (Get-Date).AddDays(7)
    } |
    Sort-Object NotAfter -Descending |
    Select-Object -First 1

if (-not $cert) {
    Write-Host "Creating self-signed code signing certificate for $subject..."
    $cert = New-SelfSignedCertificate `
        -Type Custom `
        -Subject $subject `
        -KeyUsage DigitalSignature `
        -FriendlyName "VinnytsiaLightWidget Local Signing" `
        -CertStoreLocation "Cert:\CurrentUser\My" `
        -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}") `
        -NotAfter (Get-Date).AddYears(5)
}

Export-Certificate -Cert $cert -FilePath $cerPath -Force | Out-Null

Write-Host "Signing MSIX with thumbprint $($cert.Thumbprint)..."
& $signTool sign /fd SHA256 /sha1 $cert.Thumbprint $msixPath
if ($LASTEXITCODE -ne 0) {
    throw "signtool.exe failed with exit code $LASTEXITCODE"
}

Write-Host "Done:"
Write-Host "  MSIX: $msixPath"
Write-Host "  Cert: $cerPath"
