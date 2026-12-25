# Builds both release packages into .\dist:
#   AuroraReceiver-<version>-Portable-win-x64.zip   (unzip and run, no install)
#   AuroraReceiver-<version>-Setup.exe              (per-user installer, no admin needed)
# Needs: .NET 10 SDK, Inno Setup 6 (ISCC.exe).

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$proj = Join-Path $root 'src\AuroraReceiver\AuroraReceiver.csproj'
$dist = Join-Path $root 'dist'
$version = ([xml](Get-Content $proj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1

Remove-Item $dist -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $dist | Out-Null

# Self-contained: runs on any Windows 10 (19041+) / 11 x64 PC without installing .NET.
dotnet publish $proj -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -o (Join-Path $dist 'app')
if ($LASTEXITCODE) { throw 'publish failed' }

# Portable zip
$stage = Join-Path $dist 'portable\AuroraReceiver'
New-Item -ItemType Directory -Force $stage | Out-Null
Copy-Item (Join-Path $dist 'app\*') $stage -Recurse
Copy-Item (Join-Path $root 'installer\AI-NOTICE.txt') (Join-Path $stage 'READ-ME-FIRST (made by AI).txt')
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $stage 'LICENSE.txt')
Compress-Archive -Path $stage -DestinationPath (Join-Path $dist "AuroraReceiver-$version-Portable-win-x64.zip") -CompressionLevel Optimal

# Installer
$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 not found' }
& $iscc "/DAppVersion=$version" (Join-Path $root 'installer\AuroraReceiver.iss')
if ($LASTEXITCODE) { throw 'installer build failed' }

Get-ChildItem $dist -File | ForEach-Object { '{0}  {1:N1} MB' -f $_.Name, ($_.Length / 1MB) }
