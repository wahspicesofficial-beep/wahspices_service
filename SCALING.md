# Running the API on several servers (horizontal scaling)

The API is stateless and can run as N identical instances behind a load balancer.

## What is already shared (no sticky sessions needed)
| Concern | Where it lives |
|---|---|
| Auth | JWT access token + refresh session rows in SQL (any instance validates) |
| Login lockouts, OTP cooldowns, single-use 2FA / proof-of-work tokens, failed-lookup counters | `SharedState` table (`ISharedState`) — run **AddScaleOut.sql** once per database |
| Background jobs (unpaid-order expiry, licence alerts, campaign dispatcher, shipment tracking) | run on one instance at a time via `sp_getapplock` (`IDistributedLock`) |
| Partner outages (Razorpay, WhatsApp, Shiprocket, Turnstile) | circuit breaker + timeout per client (`ResilienceExtensions`), open circuit → HTTP 503 |

## Load balancer setup
- Liveness probe: `GET /health/live` (no dependencies — never restart an instance because the DB blipped)
- Readiness probe: `GET /health/ready` (DB reachable — take traffic only then)
- Round-robin is fine. Put the LB address in `Security:TrustedProxies` so client IPs (rate limits) are correct.
- Shutdown: instances drain for `Scale:ShutdownTimeoutSeconds` (default 25 s).
- All instances must share the same `Jwt:SecretKey`, `Security:DataEncryptionKey`, `Security:HumanProof:Secret` and connection string.

## Still per instance (decide before adding a 2nd server)
- **`wwwroot/uploads` and `App_Data`** (product images, return photos, company docs, WhatsApp media) are on local disk.
  Use a shared folder (SMB / Azure Files) mounted at the same path on every instance, or move them to blob storage.
- **SignalR notifications** (`/hubs/notifications`): a client only gets pushes sent from its own instance. Add a Redis
  backplane (`Microsoft.AspNetCore.SignalR.StackExchangeRedis`) or Azure SignalR when running more than one instance.
  Customers still see everything on refresh (the feed is stored in SQL).
- **Rate limiter windows** are per instance (each server enforces the same limits; total ≈ limit × instances).
  Strict auth/OTP limits are also backed by the shared lockouts above.
- **Email / WhatsApp send queues** are in-process (work is off the request thread, retried, but lost if the process
  dies mid-queue). A durable outbox table is the next step if that matters.

MonsterASP's current plan is a single IIS site, so today this all runs on one instance — the code is ready for more.
