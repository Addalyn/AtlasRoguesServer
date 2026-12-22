# Builds self-contained native binaries for both Windows (win-x64) and Linux (linux-x64).
# Output goes to ./dist/win-x64 and ./dist/linux-x64 (no .NET runtime required on target machines).
param(
    [string[]]$Runtimes = @("win-x64", "linux-x64")
)

$ErrorActionPreference = "Stop"
$project = Join-Path $PSScriptRoot "AtlasRoguesServer.csproj"

foreach ($rid in $Runtimes) {
    $outDir = Join-Path $PSScriptRoot "dist\$rid"
    if (Test-Path $outDir) {
        Remove-Item $outDir -Recurse -Force
    }
    Write-Host "=== Publishing standalone native executable for $rid -> $outDir ===" -ForegroundColor Cyan

    dotnet publish $project `
        -c Release `
        -r $rid `
        -o $outDir

    if ($LASTEXITCODE -ne 0) {
        throw "Publish failed for $rid"
    }
}

Write-Host ""
Write-Host "Done! Native builds ready in:" -ForegroundColor Green
foreach ($rid in $Runtimes) {
    Write-Host "  dist\$rid"
}
