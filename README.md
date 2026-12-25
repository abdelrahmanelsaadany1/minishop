# Mini Shop (practice project)

One small shop that uses every topic: microservices, typed HttpClient, Serilog, error handling,
load balancing, rate limiting, unit tests, and a payment provider (Paymob test mode, or a Fake one).

```
Customer -> Gateway (YARP :5000) -> Catalog x3 (:5101 :5102 :5103)
                                 -> Order (:5200) -> Catalog (through the gateway, so it is load balanced too)
                                                  -> Payment (:5300) -> Fake provider  OR  Paymob
```

## Run it
```powershell
.\scripts\run-all.ps1      # builds and starts 6 processes (hidden). Logs: scripts\out\*.txt and src\*\logs\
.\scripts\demo.ps1         # shows every topic working
.\scripts\stop-all.ps1     # stops only what run-all started
dotnet test MiniShop.sln   # 58 unit tests
```

## Where each topic lives
| Topic | Look at |
|---|---|
| Microservices (own DB, own models) | `src/MiniShop.*` , each has its own `*.db` (SQLite) |
| Typed HttpClient | `Order/Clients.cs` (`CatalogClient`, `PaymentClient`), registered in `Order/Program.cs` |
| Logging | `appsettings.json` "Serilog" section, `TrackIdMiddleware` in each service, `UseSerilogRequestLogging` |
| One TrackId per order | search the id in `src/*/logs/*.log`: Gateway, Catalog, Order, Payment all show it |
| Error handling | `if` for expected (404, 400, declined) in the services; `GlobalExceptionHandler` for unexpected; `DependencyUnavailableException` -> 503 |
| Load balancing + health checks | `Gateway/appsettings.json` "ReverseProxy" (RoundRobin, active health check `/health`) |
| Rate limiting (server side) | `Gateway/Program.cs` per-IP fixed window, 429 |
| Rate limiting (client side) | `Payment/Gateways.cs` `RateLimitingHandler` (limits our calls to Paymob) |
| Unit tests | `tests/*` (fake repository, fake HttpMessageHandler, handler tests, 200 -> 429 test) |


## Docker
`.\scripts\docker-up.ps1` (Fake payments) or `.\scripts\docker-up.ps1 -Provider Stripe` starts 7 containers (3 Catalog, Order, Payment, Gateway, web).
Open http://localhost:4200. Only ports 4200 and 5000 are open to your PC; the other services are reachable only inside the Docker network.
Stop with `docker compose down` (keeps the databases; `down -v` deletes them). Log files: `docker-logs\<service>\`.
Files: `docker/Dockerfile.service` (one file for the 4 .NET services), `minishop-web/Dockerfile`, `docker-compose.yml`, `src/MiniShop.Gateway/appsettings.Docker.json`.

## Guide (PDF)
`docs\MiniShop-Guide.pdf` explains everything in 10 pages: the picture, one purchase step by step, Docker, commands, limits.
## Frontend (Angular)
`minishop-web/`: one page, 5 small products, buy button, last orders. It calls **only the Gateway** (`http://localhost:5000/api`),
the URL is the constant `API_URL` in `src/app/shop-api.ts`. Backend errors (400, 404, 429, 503) are shown as short friendly messages with the Track ID.
```powershell
cd minishop-web
npm start          # http://localhost:4200  (the gateway allows this origin: Cors:Origins in Gateway/appsettings.json)
```

## Stripe sandbox (real payment API, play money)
`.\scripts\run-all.ps1 -Provider Stripe` uses a **Stripe test sandbox**. Stripe's built-in test payment methods are used
(`pm_card_visa` = paid, `pm_card_chargeDeclined` = declined, chosen by the same "amount over 5000" rule), so no card number is typed.
- The secret key is in **user-secrets** of `MiniShop.Payment` (names: `Stripe:SecretKey`, `Stripe:PublishableKey`). Never in files.
- It is an **unclaimed sandbox that expires on 2026-12-31**. The claim link is in `stripe-sandbox-claim.txt` (private, git-ignored).
  After it expires, create a new one: `stripe sandbox create --email <your learning email> --non-interactive`, then set the new keys with `dotnet user-secrets set`.
- Tested for real on 2026-12-24: a 450 EGP order came back Paid, a 15000 EGP order came back Declined (Stripe's "Your card was declined").
- Not done: a Stripe Checkout page (customer types a card on Stripe's page) and Stripe webhooks.

## Paymob (test mode)
Default provider is **Fake** (amount over 5000 is declined, otherwise paid) so everything runs with no account.

To use Paymob later, put the keys in **user-secrets** (never in files, never in chat):
```powershell
cd src\MiniShop.Payment
dotnet user-secrets set "Paymob:SecretKey" "<your test secret key>"
dotnet user-secrets set "Paymob:PublicKey" "<your test public key>"
dotnet user-secrets set "Paymob:IntegrationId" "<your test integration id>"
```
Then `.\scripts\run-all.ps1 -Provider Paymob`.

What is verified and what is not:
- From the Paymob docs (read 2026-12-24): header `Authorization: Token <secret key>`, amount in piasters,
  `payment_methods` is an integer integration id, answer has `client_secret`, checkout URL is
  `https://eg.checkout.paymob.com/?publicKey=...&clientSecret=...`.
- **Not verified:** the exact create-intention path (`Paymob:IntentionPath`, default `v1/intention/`),
  which billing fields are required, and the transaction-inquiry API (`GetStatusAsync` is a TODO, a Pending payment stays Pending).
- **Not tested against real Paymob** (no keys yet). The unit tests use a fake HttpMessageHandler.
- Test cards (from the Paymob FAQ): Visa 4111111111111111, Mastercard 5123456789012346, expiry 01/39, CVV 123.
  No declined-card test case was found in the docs.

## Known limits (honest list, good next lessons)
- Order saved, then Payment down: the order stays `Pending` and the customer gets 503 (needs retry / saga / outbox).
- Double click on Pay can create two payments (needs idempotency key).
- No retries or circuit breaker yet (resilience lesson).
- `/internal/catalog/*` on the gateway is open and not rate limited (lab only).
- After a Catalog copy stops, one request can still get 502 until the health check marks it unhealthy (about 10 s). Passive health checks would shorten this.
- `retainedFileCountLimit: null` is in appsettings.json to keep logs forever; I did not prove Serilog reads the null (only 1 day of logs exists).
- Webhook (Paymob callback) is not built: it needs a tunnel to reach localhost.

