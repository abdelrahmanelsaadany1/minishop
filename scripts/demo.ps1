# Shows every topic working. Run after .\scripts\run-all.ps1
$gw = "http://localhost:5000"

function Show($title) { Write-Host "`n=== $title ===" -ForegroundColor Cyan }
function Call($method, $url, $body = $null) {
    try {
        $params = @{ Method = $method; Uri = $url; UseBasicParsing = $true; ContentType = "application/json" }
        if ($body) { $params.Body = ($body | ConvertTo-Json) }
        $r = Invoke-WebRequest @params
        [pscustomobject]@{ Status = [int]$r.StatusCode; Instance = $r.Headers["X-Instance"]; Track = $r.Headers["X-Track-Id"]; Body = $r.Content }
    } catch {
        $resp = $_.Exception.Response
        if ($resp) {
            $reader = New-Object System.IO.StreamReader($resp.GetResponseStream())
            [pscustomobject]@{ Status = [int]$resp.StatusCode; Instance = $resp.Headers["X-Instance"]; Track = $resp.Headers["X-Track-Id"]; Body = $reader.ReadToEnd() }
        } else { [pscustomobject]@{ Status = 0; Instance = ""; Track = ""; Body = $_.Exception.Message } }
    }
}

Show "1. Load balancing: 6 calls, which Catalog copy answered?"
1..6 | ForEach-Object { (Call GET "$gw/api/products/1").Instance } | Group-Object | ForEach-Object { "{0}: {1} calls" -f $_.Name, $_.Count }

Show "2. Expected error: product 999 does not exist (404)"
$r = Call GET "$gw/api/products/999"; "$($r.Status)  $($r.Body)"

Show "3. Expected error: quantity 0 (400)"
$r = Call POST "$gw/api/orders" @{ productId = 1; quantity = 0 }; "$($r.Status)  $($r.Body)"

Show "4. Happy order: 2 keyboards (450 each) -> Paid"
$r = Call POST "$gw/api/orders" @{ productId = 4; quantity = 2 }; "$($r.Status)  $($r.Body)"; "TrackId: $($r.Track)"

Show "5. Declined card: a laptop (15000 > 5000 fake limit)"
$r = Call POST "$gw/api/orders" @{ productId = 1; quantity = 1 }; "$($r.Status)  $($r.Body)"

Show "6. Rate limiting: 30 fast calls, limit is 20 per 10 seconds"
$codes = 1..30 | ForEach-Object { (Call GET "$gw/api/products").Status }
$codes | Group-Object | ForEach-Object { "HTTP {0}: {1} times" -f $_.Name, $_.Count }

Write-Host "`nNow follow ONE order in the logs: search the TrackId from step 4 in src\*\logs\*.log"
