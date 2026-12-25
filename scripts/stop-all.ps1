# Stops only the processes that run-all.ps1 started (their ids are in scripts\out\pids.txt).
param([string]$Only = "")

$pidFile = Join-Path $PSScriptRoot "out\pids.txt"
if (-not (Test-Path $pidFile)) { Write-Host "Nothing to stop."; exit 0 }

$remaining = @()
foreach ($line in Get-Content $pidFile) {
    $id, $name = $line -split " ", 2
    if ($Only -and $name -ne $Only) { $remaining += $line; continue }
    $p = Get-Process -Id $id -ErrorAction SilentlyContinue
    if ($p) { Stop-Process -Id $id -Force; Write-Host "stopped $name (pid $id)" }
}
if ($remaining.Count -gt 0) { Set-Content $pidFile $remaining } else { Remove-Item $pidFile }
