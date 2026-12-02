<#
.SYNOPSIS
  Baut agil-zeit-mcp.exe als eigenständige Ein-Datei-Anwendung (win-x64, .NET eingebettet).
  Ergebnis: artifacts\agil-zeit-mcp.exe, artifacts\agil-zeit-mcp-win-x64.zip, artifacts\SHA256SUMS.txt
#>
param([string]$Runtime = 'win-x64')

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root 'artifacts'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }

dotnet publish (Join-Path $root 'AGIL_Zeit_Api.Mcp/AGIL_Zeit_Api.Mcp.csproj') `
    -c Release -r $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:DebugType=none `
    -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish fehlgeschlagen ($LASTEXITCODE)" }

$zip = Join-Path $out "agil-zeit-mcp-$Runtime.zip"
Compress-Archive -Path (Join-Path $out 'agil-zeit-mcp.exe'), (Join-Path $root 'LICENSE'), (Join-Path $root 'README.md') -DestinationPath $zip
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $(Split-Path $zip -Leaf)" | Set-Content (Join-Path $out 'SHA256SUMS.txt') -Encoding ascii

Write-Host "Fertig: $zip" -ForegroundColor Green
Write-Host "SHA256: $hash"
