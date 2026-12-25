# Starts the whole shop in Docker.
#   .\scripts\docker-up.ps1              -> Fake payments
#   .\scripts\docker-up.ps1 -Provider Stripe   -> real Stripe sandbox (key is read from user-secrets and
#                                                 given to Docker through an environment variable of THIS
#                                                 window only; it is never written to a file or printed)
param([string]$Provider = "Fake")

$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
$env:PAYMENT_PROVIDER = $Provider

if ($Provider -eq "Stripe") {
    $line = dotnet user-secrets list --project "$root\src\MiniShop.Payment" | Where-Object { $_ -like "Stripe:SecretKey*" }
    if (-not $line) { throw "No Stripe:SecretKey in user-secrets. See README." }
    $env:STRIPE_SECRET_KEY = ($line -split " = ", 2)[1]
}

docker compose up --build -d
Remove-Item Env:STRIPE_SECRET_KEY -ErrorAction SilentlyContinue

Write-Host "`nShop:    http://localhost:4200"
Write-Host "Gateway: http://localhost:5000/api/products"
Write-Host "Logs:    docker compose logs -f order     (or docker-logs\<service>\ files)"
Write-Host "Stop:    docker compose down"
