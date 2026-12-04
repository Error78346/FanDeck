# Builds FanDeck and its installer.
#   .\build.ps1            -> publish\ (self-contained app) + dist\FanDeck-Setup-<version>.exe
#   .\build.ps1 -Bump      -> also bumps the patch version in FanDeck.csproj first
#   .\build.ps1 -Minor     -> bumps the minor version instead (new features)
param([switch]$Bump, [switch]$Minor)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$proj = Join-Path $PSScriptRoot 'FanDeck.csproj'
[xml]$xml = Get-Content $proj
$version = $xml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1

if ($Bump -or $Minor) {
    $v = [version]$version
    $new = if ($Minor) { "{0}.{1}.0" -f $v.Major, ($v.Minor + 1) } else { "{0}.{1}.{2}" -f $v.Major, $v.Minor, ($v.Build + 1) }
    (Get-Content $proj -Raw) -replace "<Version>$([regex]::Escape($version))</Version>", "<Version>$new</Version>" |
        Set-Content $proj -NoNewline
    $version = $new
}
Write-Host "FanDeck $version" -ForegroundColor Cyan

$publish = Join-Path $PSScriptRoot 'publish'
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

dotnet publish $proj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -o $publish
if ($LASTEXITCODE) { throw "dotnet publish failed" }

# Prefer Inno Setup 7, fall back to 6; per-user or machine-wide installs.
$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup (ISCC.exe) not found" }

& $iscc /Q "/DAppVersion=$version" "/DPublishDir=$publish" (Join-Path $PSScriptRoot 'installer\FanDeck.iss')
if ($LASTEXITCODE) { throw "Inno Setup failed" }

$out = Join-Path $PSScriptRoot "dist\FanDeck-Setup-$version.exe"
Write-Host "Installer: $out ($([math]::Round((Get-Item $out).Length / 1MB, 1)) MB)" -ForegroundColor Green
