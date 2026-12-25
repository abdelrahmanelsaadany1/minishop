# Starts the whole shop: 3 x Catalog, Order, Payment, Gateway.
# Usage:  .\scripts\run-all.ps1            (Payment provider = Fake)
#         .\scripts\run-all.ps1 -Provider Paymob   (needs user-secrets, see README)
param([string]$Provider = "Fake")

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$outDir = Join-Path $PSScriptRoot "out"
New-Item -ItemType Directory -Force $outDir | Out-Null
$pidFile = Join-Path $outDir "pids.txt"
if (Test-Path $pidFile) { Write-Host "Already running? Run .\scripts\stop-all.ps1 first."; exit 1 }

Write-Host "Building..."
dotnet build "$root\MiniShop.sln" -nologo -v q | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

$env:ASPNETCORE_ENVIRONMENT = "Development"

function Start-Service($name, $project, $url, $extraArgs = @()) {
    $dir = Join-Path $root "src\$project"
    $dll = Join-Path $dir "bin\Debug\net8.0\$project.dll"
    # The path has spaces ("MY PROJECTS UPGRADE"), so the dll path must be quoted.
    $args = @("`"$dll`"", "--urls", $url) + $extraArgs
    $p = Start-Process dotnet -ArgumentList $args -WorkingDirectory $dir -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $outDir "$name.out.txt") -RedirectStandardError (Join-Path $outDir "$name.err.txt")
    Add-Content $pidFile "$($p.Id) $name"
    Write-Host ("started {0,-10} {1}  (pid {2})" -f $name, $url, $p.Id)
}

# Catalog copy 1 first: it creates and seeds the database. The other copies share the same file.
Start-Service "catalog-1" "MiniShop.Catalog" "http://localhost:5101" @("--Instance:Name=catalog-1")
Start-Sleep -Seconds 4
Start-Service "catalog-2" "MiniShop.Catalog" "http://localhost:5102" @("--Instance:Name=catalog-2")
Start-Service "catalog-3" "MiniShop.Catalog" "http://localhost:5103" @("--Instance:Name=catalog-3")
Start-Service "payment"   "MiniShop.Payment" "http://localhost:5300" @("--Payment:Provider=$Provider")
Start-Service "order"     "MiniShop.Order"   "http://localhost:5200"
Start-Service "gateway"   "MiniShop.Gateway" "http://localhost:5000"

Start-Sleep -Seconds 6
Write-Host "`nGateway:  http://localhost:5000   (try /api/products)"
Write-Host "Stop all: .\scripts\stop-all.ps1"
