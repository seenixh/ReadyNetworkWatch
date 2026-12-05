# Builds a self-contained copy of Ready Network Watch in .\dist\ReadyNetworkWatch (no .NET install needed to run it).
#   .\publish.ps1            → self-contained (about 150 MB, runs on any 64-bit Windows 10/11)
#   .\publish.ps1 -Small     → framework-dependent (needs the .NET 10 Desktop + ASP.NET Core runtimes)
param([switch]$Small)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root 'dist\ReadyNetworkWatch'
$proj = Join-Path $root 'src\ReadyNetworkWatch\ReadyNetworkWatch.csproj'
$selfContained = if ($Small) { 'false' } else { 'true' }
dotnet publish $proj -c Release -r win-x64 --self-contained $selfContained -o $out -p:DebugType=None
Write-Host ""
Write-Host "Done: $out\ReadyNetworkWatch.exe"
Write-Host "Run it as administrator for full capture (per-app bytes, DNS names), or normally for limited mode."
