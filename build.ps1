# MuseDivePc ビルドスクリプト
# .NET 8 SDK が必要。無ければ winget で入れる:
#   winget install Microsoft.DotNet.SDK.8
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host ".NET SDK が見つからない。先にこれを実行して:" -ForegroundColor Yellow
    Write-Host "  winget install Microsoft.DotNet.SDK.8"
    exit 1
}

dotnet publish MuseDivePc.csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -o publish

Write-Host ""
Write-Host "できた: $PSScriptRoot\publish\MuseDivePc.exe" -ForegroundColor Green
Write-Host "実行: .\publish\MuseDivePc.exe"
