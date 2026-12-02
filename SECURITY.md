# Security

This is WalletPK's security review (roadmap M16.2). It covers three things:
- each risk in the [OWASP API Security Top 10 (2023)](https://owasp.org/API-Security/editions/2023/en/0x11-t10/), checked service by service, with what protects against it;
- what the review found and fixed;
- what must change before WalletPK handles real money.

WalletPK is a portfolio project, not a licensed wallet. It is built so that going to production needs
configuration, not redesign. The [production checklist](#before-production) lists that configuration.

## How it is tested

| Check | What it proves | Where |
| --- | --- | --- |
| `load/security.js` (k6) | Covers every route in `web/openapi/*.json` (209 routes, 10 services). Anonymous callers get 401 except on 10 named public routes; customers get 403 on every staff route; a customer with an unknown ID gets 4xx, never 5xx. Cross-user flows: B cannot read, cancel, decline, pay, delete or report A's transfers, money requests, saved billers, top-ups, notifications or devices (always 404), and A's things are unchanged afterwards. | Run against a live stack |
| Ownership tests per service | Each service's integration tests include a "someone else's ID answers 404" case for its own resources | `tests/Services/*` |
| `DatabaseGuardTests` | Raw SQL cannot unbalance, rewrite or truncate the ledger. As the runtime role, it cannot update journals, delete the audit log, disable triggers or set `session_replication_role` | Ledger integration tests |
| `ProductionSecretGuardTests` | A Production process refuses to start with a development secret | `WalletPK.Web.UnitTests` |
| `HardeningTests` | Gateway headers and body-size limits | Gateway integration tests |

```bash
docker compose --profile apps up -d
docker run --rm -i --network host -v "$PWD:/repo" -w /repo grafana/k6 run load/security.js   # exits non-zero on any failure
```

Last run (2 December 2026, all 12 services on the least-privilege roles): 333 checks, 333 passed.

## Found and fixed in this review

| # | Finding | Risk | Fix |
| --- | --- | --- | --- |
| 1 | Every service connected to Postgres as `walletpk`, the server's superuser | Very high. A SQL injection or a compromised service could read every other service's database. It could also skip the ledger's append-only triggers with `SET session_replication_role = replica` and rewrite posted money. | **Least-privilege roles** (`ops/postgres/roles.sh`, the `db-roles` compose step). Each service has an owner role (`walletpk_<svc>`) used only to migrate, and a runtime role (`walletpk_<svc>_app`) that may only read and write rows in its own database. The Ledger's runtime role also cannot UPDATE, DELETE or TRUNCATE journals or delete the audit log (`LedgerDatabaseGuards.LimitAppRole`). |
| 2 | Nothing stopped a development secret from reaching Production. The JWT signing material, MPIN pepper, webhook secrets and provider keys all have development values in `appsettings.Development.json` and compose. | High: a known key lets anyone forge webhooks or reverse a pepper | `ProductionSecretGuard` runs in every service at start-up. In Production it refuses to start if any setting contains `dev-only`, if a secret-named setting equals its development value, or if a connection string reuses a development password. The error names the settings, never their values. |
| 3 | The gateway sent no protective response headers, and account data could be cached | Medium (browser caches, framing, MIME sniffing) | Every response now carries `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Content-Security-Policy: frame-ancestors 'none'`, `Referrer-Policy: no-referrer`, and `Cache-Control: no-store` (unless a service set its own). HSTS outside Development. |
| 4 | Request bodies were limited only by Kestrel's 30 MB default | Medium (memory exhaustion, OWASP API4) | 1 MB at the gateway, 8 MB for the face check's selfie frames (10 × 700 KB at most). Larger requests get 413 before reaching a service. |
| 5 | Identity had never registered the staff authorization policies (found while building Customer 360, M14.C5) | High: Identity's staff routes answered 500, so they failed closed, but only by accident | Policies registered in every service through `AddWalletPkPolicies()`. `security.js` now checks every staff route returns 403 to a customer. |

### Why least-privilege roles and not row-level security

The plan said to put Postgres row-level security (RLS) on the money tables. I chose roles instead, for two reasons:
- **RLS answers a different question.** It decides which rows a session may see. The Ledger is meant to see every account: a transfer debits one customer and credits another in one transaction, and the invariant checks sum the whole book. A useful RLS policy would need a per-request "current user" setting. The Ledger's commands come from Kafka, not from a user, so every command path would have to bypass the policy, and a wall everyone bypasses adds nothing.
- **The real threat was the superuser.** A superuser ignores RLS anyway. What a second wall must stop is a compromised or buggy service that rewrites history or reads another service's data.

So the second wall is in privileges:
- the runtime role may not change a posted journal, whatever the SQL;
- it does not own the tables, so it cannot drop the triggers;
- it is not a superuser, so it cannot switch them off.

Customer data is kept apart the same way: each service sees only its own database. RLS would make sense where many customers' rows are read through one query path driven by the caller, such as a future reporting database exposed to partners. There the policy would key on the caller's merchant or agent ID.

## OWASP API Security Top 10 (2023), service by service

### API1: Broken object level authorization (BOLA)

The most important risk for a wallet: one customer reaching another's money or data.

- **Identity comes from the token, never the request.** The user ID always comes from the JWT's `sub` claim (`ICurrentUser`). No customer route takes a user ID in its path or body. Routes that do (`/ops/customers/{userId}`, `/fraud/accounts/{userId}`) are staff-only.
- **Every ID lookup checks the owner.** Transfers, bank transfers, money requests, splits, bills, saved billers, top-ups, QR payments, agent transactions, notifications, devices and step-up approvals all check ownership. A mismatch answers **404**, exactly like a missing ID, so a caller cannot even learn the thing exists.
- **The person at each end, not just the creator.** Money requests can be read by both parties, but only the payer may pay or decline and only the requester may cancel. Splits work the same way for participants. Merchant payments can be seen by the payer and by the merchant.
- **Services check the token themselves.** Each service validates the JWT against Identity's published keys, and the gateway's forwarded `X-User-*` headers are only informational. Someone who reaches a service directly, past the gateway, gains nothing without a valid token.
- **Tested:** `security.js` flows plus each service's ownership tests.

### API2: Broken authentication

- **Sign-in.** Phone number with a texted OTP to register; the MPIN to sign in.
  - OTPs are hashed in Redis, expire after 2 minutes, and allow 5 tries.
  - MPINs are hashed with Argon2id over HMAC-SHA256(pepper, MPIN), so a stolen database alone is not enough to brute-force them.
  - 5 failed MPINs lock the account for 30 minutes.
- **Tokens.** Access tokens are RS256 JWTs that last 15 minutes. Services accept only RS256 (no `alg: none` or HS256 confusion) and check the issuer, audience and lifetime.
- **Refresh tokens** rotate on every use and belong to a family. If an old one is reused, the whole family is revoked (`auth.refresh_token_reused`).
- **Devices.** Tokens are bound to a device. A new phone must pass an OTP, and for its first days it needs a step-up for payments: SMS, approval from the old phone, or a face check against NADRA. After a SIM swap, texted codes are refused (M10.F).
- **Payments need the MPIN again.** The confirmation token is bound to the payment's Idempotency-Key and can be used once, so a stolen access token alone cannot move money.
- **Rate limits.** The gateway allows 10 auth requests per minute per IP, plus per-user and per-device limits on everything else (Redis counters).

### API3: Broken object property level authorization

- **Requests.** Every request body is a dedicated record (`MoneyRequestRequest`, `SaveBillerRequest`, …) with only the fields a caller may set. Entities are never bound from a request, so there is no mass assignment. Amounts, statuses, owners and fees are set by the domain.
- **Responses.** Every response is a view record. Customers never receive internal fields such as fraud scores, rule hits, CNICs or ledger account IDs.
- **CNICs** are encrypted in Identity's database (AES-GCM with key rotation) and searched through a keyed blind index.

### API4: Unrestricted resource consumption

- **Rate limits** at the gateway per IP, per user and per device (M1.3). The simulator's own load is limited per virtual phone, exactly like real phones.
- **Request bodies:** 1 MB, or 8 MB for selfie frames (new in this review).
- **Page sizes** are clamped on every list route: customers get at most 100 items, staff up to 200–1,000.
- **Money limits:** KYC tier limits per transaction, day and month, plus fraud velocity rules (a tenth payment within a minute goes to review).
- **Costs.** An OTP can be resent only after a 30-second cooldown. Statement PDFs are generated only for the caller's own month.

### API5: Broken function level authorization

- **Policies.** Staff routes use named policies (`operations`, `compliance`, `finance`, `admin`) built from the token's role claim. Customer routes require an authenticated customer. Every route group sets its policy explicitly.
- **Tested:** `security.js` calls every staff route (`/ops/`, `/api/fraud/*`, `/api/reconciliation/*`, `/api/simulation/*`, `/api/ledger/*`) as an ordinary verified customer and expects 403 on all of them. It also calls every route anonymously and expects 401 on all but the public ones.
- **The public routes:** registration and sign-in (6), logout, the OpenID configuration and JWKS, and the Raast webhook, which is HMAC-signed instead.
- **Chaos and simulation** routes are admin-only. The container stop/start route touches only an allowlist of the platform's own containers.

### API6: Unrestricted access to sensitive business flows

- **Automated abuse is limited at several layers:**
  - the gateway's rate limits;
  - the fraud engine's rules (M10): velocity bursts, large payments from a new device or to a new recipient, SIM-swap drains, mule fan-in and odd-hours payments, with freezes and cases;
  - KYC limits: an unverified (L0) customer can send at most Rs. 10,000 at a time and Rs. 25,000 a day, and for 24 hours after a new phone is added at most Rs. 5,000 at a time.
- **Retries never pay twice.** Idempotency keys on every money-moving request make retries safe. A Redis lock per wallet prevents double spending under concurrency. Bills and top-ups query the provider's status before retrying.
- **Agent cash-outs** need a one-time code that the customer gives the agent in person.

### API7: Server-side request forgery (SSRF)

- **No user input becomes a URL.** No endpoint fetches a URL that a caller supplies. Outbound calls go only to configured base addresses (Raast, billers, telcos, NADRA, SMS and email gateways), and the path segments come from validated codes in the catalogue.
- **Webhooks** are inbound only and are verified before routing: HMAC-SHA256 over timestamp and body, a 5-minute replay window, and a constant-time compare.

### API8: Security misconfiguration

- **Gateway headers and HSTS:** fixed in this review (#3).
- **CORS** allows only the configured web origin, with credentials, never `*`.
- **Errors** are RFC 7807 problem details. Exception messages appear only in Development; Production returns a correlation ID to quote instead.
- **Development-only features** are not mapped outside Development: the SMS inbox, the top-up, the role switch, fraud back-dating and the email/SMS outboxes.
- **Database rights:** fixed in this review (#1).
- **The simulator** mounts the Docker socket and runs as root. That gives it control of the host's Docker, so it is a development tool and must not be deployed.

### API9: Improper inventory management

- **One documented surface.** Each service publishes its OpenAPI document. The web app's types are generated from them (`npm run api:types`), so an undocumented route would not compile into the client.
- **The gateway** routes only the prefixes it lists (`GET /` shows them). Internal gRPC ports (Identity limits on 8081, Fraud scores on 8081) are never routed.
- **No old versions.** There is one API version and no deprecated hosts.
- **`security.js`** works from the same OpenAPI files, so a new route is swept automatically.

### API10: Unsafe consumption of APIs

- **Every provider call is guarded:**
  - it goes through a resilience pipeline per provider (timeout, retry with jitter, circuit breaker);
  - an unknown outcome is never treated as a success or a failure: the Saga asks for the status first, and parks the payment in "pending verification" if the provider will not say;
  - responses are parsed into typed records and validated, so unexpected fields are ignored and missing ones fail the step.
- **Inbound Raast callbacks** are signed (see API7) and matched against a transfer the platform started. A callback cannot create a payment.
- **Reconciliation** independently checks every provider's settlement file against what WalletPK sent (M12).

## Before production

WalletPK runs in Development by default (`docker compose` sets `ASPNETCORE_ENVIRONMENT=Development`). Before running it for real:

1. **Secrets.** Give every secret a real value from a secret store: the JWT signing key, MPIN pepper, encryption and blind-index keys, webhook secrets, provider API keys, the Redis password, the database passwords (`POSTGRES_PASSWORD`, `DB_SERVICE_PASSWORD`) and the gateway's simulation key. Set `ASPNETCORE_ENVIRONMENT=Production`; the secret guard will refuse to start until all of them are changed.
2. **Kafka needs authentication and ACLs.** This is the largest remaining risk. Kafka is unauthenticated on the compose network, and anyone who can reach the broker can publish `ledger.commands`, which move money. Use SASL/SCRAM or mTLS with ACLs:
   - only Payments, Bills, Top-up, Agents and the Ledger may write commands and replies;
   - each service may write only its own events topic.
3. **Internal gRPC.** Identity's limits and Fraud's risk scores (port 8081) have no authentication and rely on the network. Keep them on a private network (Kubernetes NetworkPolicy, a service mesh with mTLS) and do not publish them. Compose publishes them to the host for development only.
4. **Ports.** Publish only the gateway (behind TLS) and the web app. Compose also publishes every service's port for development; services still demand a valid token, but they would bypass the gateway's rate limits and body-size limits.
5. **Leave out the development services.** Do not deploy the simulator (Docker socket, root), the mock providers, Kafka UI, Seq or Grafana without authentication.
6. **TLS.** Terminate TLS in front of the gateway. HSTS is already sent outside Development.
7. **Database.** Keep the superuser for `db-roles` and backups only, give each service a different `DB_SERVICE_PASSWORD`-style secret, and turn on Postgres audit logging for the owner roles.
8. **Run the sweep.** Run `load/security.js` against staging after every release.

## Reporting a vulnerability

Open a private security advisory on the GitHub repository (Security → Report a vulnerability) instead of a public issue.
