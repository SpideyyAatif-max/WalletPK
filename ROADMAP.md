# WalletPK — Roadmap & Build Plan

Distributed mobile wallet and payments platform (JazzCash / Easypaisa style).
Backend-first, with a full frontend for the wallet, operations console and simulation control center.

The build is split into 17 modules (M0–M16). Each submodule is built, tested, committed to git, then ticked off.
By the end of M4 a full working slice exists: sign up -> wallet -> transfer -> live balance.

---

## 1. The Big Picture: 5 Phases

| Phase | Weeks | Modules | What works at the end |
| --- | --- | --- | --- |
| 1. Foundation | 1–2 | M0, M1, M2 | Infrastructure runs in Docker; users sign up and log in through the gateway |
| 2. Money core | 3–6 | M3, M4, part of M11 | Wallets, safe transfers, events flowing through Kafka, live balance in the UI |
| 3. Outside world | 6–9 | M5, M6, M7, M8, M9 | Bank transfers, bills, top-ups, QR and agents, with failures and refunds |
| 4. Intelligence & control | 10–14 | M10, rest of M11, M13, M12 | Fraud detection, the simulator, chaos testing, reconciliation |
| 5. Polish & demo | 15–16 | M16 (M15 runs throughout) | Tuned, documented, demo-ready |

---

## 2. Technologies: What Each Does and Where It Enters

| Technology | Its job in WalletPK | First used | Used again in |
| --- | --- | --- | --- |
| ASP.NET Core (.NET 10) | Every backend service | M0 | All modules |
| YARP | API gateway, the single entry point | M1 | — |
| PostgreSQL | Source of truth; one database per service on one server (isolation without extra RAM) | M0 (container), M2 (first tables) | M3 ledger, M6–M9 Saga state, M12 recon |
| EF Core | Writes: migrations, transactions, row-version concurrency | M2 | M3 onwards |
| Dapper | Fast reads from read models | M4 | M10, M12, ops dashboards |
| Redis | Short-lived, fast state (see 2.1) | M1 | M2, M3, M10, M11 |
| Kafka | Durable event log connecting services | M0 (container), M4 (real use) | Every service after M4 |
| Saga engine (our own) | Saga state machines: state in Postgres, steps over the outbox, inbox and Kafka, timeouts as scheduled rows. Chosen over MassTransit (v9 is commercial; the free v8 loses support at the end of 2026) | M6 | M7, M8 |
| Polly | Retries, timeouts, circuit breakers, bulkheads | M6 | M7, M8, M2 (NADRA calls) |
| gRPC | Fast internal service-to-service calls | M2 (limits check) | M3, M10 (fraud score) |
| SignalR | Pushes live updates to the browser | M4.7 (first live balance) | M11 (full hubs), M13, M14 |
| OpenTelemetry, Jaeger, Prometheus, Grafana, Seq | Traces, metrics, logs | M0 (setup) | Every module (M15) |
| Next.js, TypeScript, Tailwind, shadcn/ui | One web app with three portals | M2 (login screens) | Grows with every backend module |
| k6 | Load testing | M3 (race tests) | M13, M16 |
| Testcontainers, xUnit, FsCheck | Integration and property-based tests | M3 | All modules |

### 2.1 Where Redis Is Used

| Use | Module |
| --- | --- |
| Rate-limit counters (per user, device, IP) | M1.3 |
| OTP codes (hashed, 2-minute expiry) | M2.2 |
| Distributed lock per wallet (stops double-spend) | M3.6 |
| Idempotency fast-path cache | M3.7 |
| Fraud features: rolling counts and amounts per wallet | M10.1 |
| SignalR backplane so live updates work across services | M11.1 |

### 2.2 Kafka Topics

| Topic | Producer | Consumers | Starts in |
| --- | --- | --- | --- |
| identity.events | Identity | Ledger (creates wallet), Notifications | M4 |
| ledger.events | Ledger | Read models, Fraud, Notifications, Ops dashboard | M4 |
| payments.events | Payments | Notifications, Ops | M6 |
| bills.events / topup.events | Bills, Top-up | Notifications, Ops | M7, M8 |
| fraud.alerts | Fraud | Ops console, Notifications | M10 |
| *.dlq (dead-letter queues) | Any Saga | Ops DLQ console | M7 |
| sim.metrics | Simulator | Control Center | M13 |

---

## 3. Backend Techniques: Where Each Is Implemented

| Technique | Problem it solves | Module |
| --- | --- | --- |
| Clean Architecture (Domain / Application / Infrastructure / API) | Keeps business rules separate from frameworks | M0, every service |
| JWT + rotating refresh tokens | Authentication | M1.2, M2.3 |
| Token-bucket rate limiting | Abuse, OTP brute force | M1.3 |
| HMAC SHA-256 webhooks | Fake provider callbacks | M1.4, M5.2 |
| Argon2id hashing | MPIN storage | M2.2 |
| AES-256-GCM field encryption | CNIC and IBAN at rest | M2.5 |
| Double-entry bookkeeping | Money can never appear or vanish | M3.4 |
| Database constraints and triggers | Last line of defence against bugs | M3.2 |
| Holds (authorise -> capture/release) | Safe multi-step payments | M3.5 |
| Redis distributed lock + optimistic concurrency | Double-spend under parallel requests | M3.6 |
| Idempotency keys | Double taps and client retries | M3.7 |
| Sharded hot accounts | Fee/settlement accounts becoming a lock bottleneck | M3.3 |
| Hash-chained audit log | Tamper detection | M3.10 |
| Transactional Outbox | Database and Kafka falling out of sync | M3.4 (write), M4.1 (relay) |
| Inbox / idempotent consumers | Duplicate event delivery | M4.3 |
| CQRS + read models | Slow reads on a busy ledger | M4.4, M4.5 |
| Event replay | Rebuilding a broken read model | M4.6 |
| Fault injection | Testing failures on purpose | M5.1 |
| Orchestrated Saga + compensation | Multi-step bank and biller payments | M6.3, M6.4, M7.3, M8.1 |
| Retry with backoff, circuit breaker, bulkhead | Flaky providers, cascading failures | M6.5 |
| Status query before retry | Paying a bill twice after a timeout | M7.3 |
| Dead-letter queue + replay | Messages that fail permanently | M7.5 |
| Signed QR payloads | Tampered or forged QR codes | M8.3 |
| Real-time rules engine | Fraud | M10.2–M10.5 |
| Reconciliation matching | Mismatches with banks | M12.2 |
| Chaos engineering | Proving the system survives crashes | M13.4, M13.5 |
| PostgreSQL least-privilege roles | Each service owns its database and runs as a role that may only read and write rows; the Ledger's role cannot change posted journals (row-level security was considered and set aside: see SECURITY.md) | M16.2 |

---

## 4. Phase by Phase: Backend, Redis, Kafka and Frontend Together

### Phase 1 — Foundation (weeks 1–2)
- **Backend:** scaffold and shared libraries (M0); gateway with JWT, rate limits, HMAC (M1); Identity service: OTP, MPIN, tokens, devices, KYC tiers (M2).
- **Redis:** rate limiting, OTP storage.
- **Kafka:** container running, not used yet.
- **Frontend:** Next.js setup, shared layout, wallet sign-up and login screens.
- **Demo:** sign up with a phone number, verify OTP, log in.

### Phase 2 — Money core (weeks 3–6)
- **Backend:** ledger with double-entry, holds, locks, idempotency, fees, audit chain, invariant checker (M3); outbox relay, Kafka, inbox, read models (M4).
- **Redis:** wallet locks, idempotency cache.
- **Kafka:** first real topics, identity.events and ledger.events; a new user automatically gets a wallet.
- **Frontend:** wallet home with live balance (SignalR), send money, history.
- **Demo:** two browsers send money to each other and both balances update live; 50 parallel debits never go negative.

### Phase 3 — Outside world (weeks 6–9)
- **Backend:** mock providers with fault controls (M5); Raast transfers with Sagas and Polly (M6); bills with DLQ (M7); top-up and QR (M8); agents (M9).
- **Redis:** used as before; nothing new.
- **Kafka:** payment, bill and top-up events, plus dead-letter topics.
- **Frontend:** bank transfer, bill payment, top-up, QR pay, Saga tracker, merchant and agent modes; first Ops pages (Saga explorer, DLQ console).
- **Demo:** break the K-Electric mock and watch the payment retry, then refund automatically.

### Phase 4 — Intelligence & control (weeks 10–14)
- **Backend:** fraud engine (M10); full notification hubs (M11); simulator and chaos engine (M13); reconciliation, statements, reports (M12).
- **Redis:** fraud features, SignalR backplane.
- **Kafka:** fraud.alerts, sim.metrics, cross-account consumers that detect fraud rings.
- **Frontend:** Ops dashboard, fraud queue and rule editor, customer 360, reconciliation, and the full Simulation Control Center (traffic, chaos panel, scenarios, money-flow map, invariant tiles).
- **Demo:** run scenarios S1–S8 from the Control Center and get pass/fail reports.

### Phase 5 — Polish & demo (weeks 15–16)
- Performance tuning, security review (including row-level security), seed data, documentation, demo recording.

### Throughout — M15
Each module ships with its tests, traces and metrics, never added at the end.

### How the Frontend Tracks the Backend

| Backend module done | Frontend screens added |
| --- | --- |
| M2 Identity | Sign up, OTP, MPIN, login, KYC page |
| M3–M4 Ledger + CQRS | Home with live balance, send to wallet, history |
| M6 Payments | Bank transfer, Saga tracker, request money |
| M7 Bills | Pay bills, saved billers, DLQ console (Ops) |
| M8–M9 Top-up, QR, Agents | Top-up, scan QR, merchant mode, agent mode |
| M10 Fraud | Fraud queue, case view, rule editor (Ops) |
| M11 Notifications | Notification centre, Ops live dashboard |
| M12 Reconciliation | Recon results, statements, audit viewer |
| M13 Simulation | The whole Control Center |

---

## 5. Repository Structure

```text
WalletPK/
├── WalletPK.sln
├── docker-compose.yml              # infra + all services
├── docker-compose.infra.yml        # Postgres, Redis, Kafka, Jaeger, Prometheus, Grafana, Seq
├── src/
│   ├── BuildingBlocks/
│   │   ├── WalletPK.Common/        # Result, Money, errors, clock, IDs
│   │   ├── WalletPK.Messaging/     # Outbox, Inbox, Kafka producer/consumer
│   │   ├── WalletPK.Web/           # idempotency, correlation ID, problem details, auth
│   │   ├── WalletPK.Observability/ # OpenTelemetry + Serilog setup
│   │   ├── WalletPK.Contracts/     # event and gRPC contracts (.proto)
│   │   └── WalletPK.Persistence/   # shared EF Core outbox (table + interceptor)
│   ├── Gateway/WalletPK.Gateway/
│   ├── Services/
│   │   ├── Identity/   Ledger/   Payments/   Bills/   TopupMerchant/
│   │   └── Agents/     Fraud/    Notifications/   Reconciliation/   Simulation/
│   └── MockProviders/WalletPK.MockProviders/
├── web/                            # Next.js app: /wallet, /ops, /sim
├── tests/                          # unit, integration, architecture, contract
├── load/                           # k6 scripts
├── ops/                            # Grafana dashboards, Prometheus config
└── docs/                           # ADRs, API docs, diagrams
```

Each service uses Clean Architecture: Domain, Application, Infrastructure, Api.

---

## 6. Full Module and Submodule Checklist

### M0 — Foundation & BuildingBlocks (week 1)
- [x] M0.1 Solution scaffold: .sln, Directory.Build.props, central package versions, .editorconfig, .gitignore
- [x] M0.2 Infrastructure compose: Postgres 17, Redis 7, Kafka (KRaft) + Kafka UI, Jaeger, Prometheus, Grafana, Seq
- [x] M0.3 WalletPK.Common: Money (paisa as long), Result<T>, domain errors, TimeProvider + Pakistan business dates, strongly-typed UUIDv7 IDs, Entity/AggregateRoot/DomainEvent
- [x] M0.4 WalletPK.Web: correlation ID (middleware + outgoing HttpClient handler), ProblemDetails from Result/Error, global exception handler, /health/live + /health/ready, ICurrentUser from token claims (JWT bearer validation itself lands with M1.2/M2.3)
- [x] M0.5 WalletPK.Observability: AddWalletPkObservability() = Serilog (console + Seq, correlation-ID enricher, per-request summary) + OpenTelemetry traces (Jaeger, OTLP gRPC) and metrics (Prometheus, OTLP HTTP); WalletPK.* ActivitySource/Meter convention
- [x] M0.6 WalletPK.Messaging: IntegrationEvent + [IntegrationEvent(name, topic, Version)], KafkaTopics (checked against create-topics.sh), EventEnvelope, IntegrationEventRegistry, JsonEventSerializer, IOutbox/IInbox/IEventPublisher/IIntegrationEventHandler; Money JSON converter in Common
- [x] M0.7 CI pipeline (GitHub Actions): restore (NuGet cache), Release build with warnings as errors, all tests, Docker Compose + script validation; Dependabot weekly updates; README badge

### M1 — API Gateway (week 1)
- [x] M1.1 YARP route table and cluster health checks
- [x] M1.2 JWT validation at the edge; forward user, device and KYC tier
- [x] M1.3 Token-bucket rate limiting per user, device, IP
- [x] M1.4 HMAC SHA-256 webhook validation with replay window
- [x] M1.5 Correlation ID, request logging, CORS

### M2 — Identity & KYC (week 2)
- [x] M2.1 Domain: User (aggregate, xmin concurrency), PhoneNumber (PK mobile -> E.164), KycTier (L0/L1/L2), MpinPolicy, UserRegistered; Device in M2.4, KycProfile in M2.5
- [x] M2.2 Registration: phone -> OTP (HMAC-hashed in Redis, 2 min, 5 attempts, 30 s resend cooldown) -> single-use registration token -> MPIN (Argon2id + pepper) -> user created
- [x] M2.3 MPIN login (5 wrong -> 30 min lockout), RS256 JWT (15 min; sub, device_id, kyc_tier, role) + /.well-known JWKS, rotating refresh tokens (SHA-256 stored) with family revocation on reuse, logout
- [x] M2.4 Device binding: new device -> OTP step-up -> trusted; 24-hour cooling-off for any device after the first (cooling_off_until claim); /me, /devices, revoke device
- [x] M2.5 KYC L0 -> L1: CNIC + name + DOB (18+) -> simulated NADRA (real mock in M5.5); CNIC stored AES-256-GCM (bound to user, key rotation) + HMAC blind index (one CNIC, one wallet)
- [x] M2.6 Tier limits (per txn / daily / monthly / max balance, 5k cap while cooling off); Redis Lua reserve/release (atomic, idempotent); gRPC CheckLimit/ReserveLimit/ReleaseLimit (internal port 5201) + GET /limits
- [x] M2.7 Events identity.user_registered / device_bound / kyc_upgraded written to outbox_messages in the same transaction (EF SaveChanges interceptor); WalletPK.Contracts building block

### M3 — Wallet & Ledger Core (weeks 3–4)
- [x] M3.1 Schema: accounts, journal_transactions, journal_entries, outbox_messages (InitialLedger); holds, idempotency_keys and audit_log arrive with M3.5, M3.7 and M3.10
- [x] M3.2 Database guards: deferred balanced-journal constraint triggers, available >= 0 check constraint, append-only triggers (no UPDATE/DELETE/TRUNCATE on journals)
- [x] M3.3 Chart of accounts: BANK_FLOAT (4 shards), FEE_INCOME (8), TAX_PAYABLE (4), BILLER_SETTLEMENT (4), SUSPENSE (1); fixed IDs, seeded by the migration
- [x] M3.4 Posting engine: all-or-nothing double entry, balance-after per entry, journal + balances + ledger.journal_posted outbox in one transaction, idempotent per transaction ID
- [x] M3.5 Holds: place, capture (partial or full), release, expiry sweeper (background service)
- [x] M3.6 Concurrency: Redis lock (SET NX PX + INCR fencing token, compare-and-delete release) + row version + monotonic lock_token trigger; sorted lock order, 3 retries
- [x] M3.7 Idempotency-Key middleware (Redis fast path + Postgres record; replays the first response, 409 while in progress)
- [x] M3.8 Wallet APIs: create, balance, P2P (limits reserved at Identity over gRPC, released on failure), history (keyset paging)
- [x] M3.9 Fee engine: configurable bands (flat + percent, min/max), 16% tax on the fee, FEE_INCOME / TAX_PAYABLE shards
- [x] M3.10 Hash-chained audit log (SHA-256 chain sealed in the background, append-only guard, verifier)
- [x] M3.11 Invariant checker (debits = credits, no negatives, balances = entries, gapless entry numbers, audit chain; every 15 min + /api/ledger/invariants)
- [x] M3.12 Property-based (FsCheck) and race tests (50 parallel debits, both directions, parallel retries, hot system shard)

### M4 — Event Pipeline & CQRS (weeks 5–6)
- [x] M4.1 Outbox relay (FOR UPDATE SKIP LOCKED, batch publish, back-off) and Kafka transport (WalletPK.Messaging.Kafka)
- [x] M4.2 Kafka topics keyed by wallet ID (ledger.wallet_entry_posted with a gapless per-wallet sequence)
- [x] M4.3 Inbox: idempotent consumers (the Ledger opens a wallet on identity.user_registered)
- [x] M4.4 Read models: balances, history, per-minute metrics
- [x] M4.5 Dapper query API (p95 < 10 ms)
- [x] M4.6 Read-model replay from Kafka
- [x] M4.7 End-to-end slice with live balance in the UI

### M5 — Mock External Providers (week 6)
- [x] M5.1 Runtime fault injection (latency, errors, timeouts, outages)
- [x] M5.2 Mock Raast and banks (HBL, Meezan, UBL, MCB) with signed callbacks
- [x] M5.3 Mock billers (K-Electric, LESCO, SNGPL, PTCL)
- [x] M5.4 Mock telcos (Jazz, Zong, Telenor, Ufone)
- [x] M5.5 Mock NADRA
- [x] M5.6 Settlement files with injectable mismatches
- [x] M5.7 Accept-but-timeout mode

### M6 — Payments: P2P & Raast (week 7)
- [x] M6.1 P2P transfer flow (Payments Saga → one Ledger journal via TransferFunds; refusals remembered, so resends are safe)
- [x] M6.2 Request money and split bill (a Saga per request: pay, decline, cancel, expire; a split = one request per share)
- [x] M6.3 Saga infrastructure (own engine, persisted state): WalletPK.Sagas, saga_instances + saga_steps, row-locked message steps, leased timers
- [x] M6.4 Raast transfer Saga (Payments service): reserve → send → bank confirms → settle, or return the money
- [x] M6.5 Polly per bank: timeout, retry + jitter, circuit breaker, bulkhead
- [x] M6.6 Queue transfers while a bank is down (given up, money returned, after 24 h)
- [x] M6.7 Saga status timeline API (and payments.bank_transfer_changed events)

### M7 — Bill Payment (week 8)
- [x] M7.1 Biller catalog and validation (new Bill Payment service, port 5104)
- [x] M7.2 Bill inquiry
- [x] M7.3 Payment Saga with status query before retry (reserve → pay → settle to BILLER_SETTLEMENT, or return)
- [x] M7.4 Pending-verification state
- [x] M7.5 Dead-letter queue, replay, manual refund (bills.dlq, /api/bills/ops/*; also confirm-paid)
- [x] M7.6 Saved billers and reminders (bills.bill_due_reminder)

### M8 — Top-up & Merchant QR (week 9)
- [x] M8.1 Mobile top-up Saga (new Top-up & Merchant service, port 5105): reserve → top up → settle to TELCO_SETTLEMENT, or return; status query before retry, topup.dlq
- [x] M8.2 Merchant onboarding and fee plans (merchant wallet opened by the Ledger; STANDARD, KIRYANA, FOOD, FUEL)
- [x] M8.3 Signed dynamic QR (HMAC-SHA256 payload, one amount, paid once, 1-15 minutes)
- [x] M8.4 QR payment with fee split (one Ledger journal: payer → merchant net, FEE_INCOME, TAX_PAYABLE)
- [x] M8.5 Nightly merchant settlement (merchant wallet → BANK_FLOAT per merchant and day; refused ones retried the next night)

### M9 — Agent Network (week 9)
- [x] M9.1 Agent profile and float (new Agent Network service, port 5106): apply (KYC L1+), operations approve, the Ledger opens the float; float moves to and from the agent's wallet; low-float alerts
- [x] M9.2 Cash-in (float → customer wallet, free for the customer, commission accrued in the same journal)
- [x] M9.3 Cash-out (the customer's one-time six-digit code, 15 minutes, locked after 5 wrong tries; fee and tax on top)
- [x] M9.4 Commissions (COMMISSION_EXPENSE / COMMISSION_PAYABLE; paid to the float nightly, less 12% withholding)

### M10 — Fraud & Risk Engine (weeks 10–11)
- [x] M10.1 Redis feature windows (new Fraud & Risk service, port 5107, gRPC 5207): payments per user over 60 s / 1 h / 24 h, device and account age, known recipients, fan-in per recipient, a flag after a refusal
- [x] M10.2 JSON rules engine with hot reload (rules in Postgres, edited through the API; Redis pub/sub plus polling; dry-run endpoint)
- [x] M10.3 Built-in rules (velocity, new device, SIM-swap drain, mule fan-in, odd hours, new recipient, repeat after a hold or block)
- [x] M10.4 Synchronous gRPC score (< 20 ms; called by the Ledger after the limits check, fails open past 250 ms) with four actions: allow, step-up OTP (Identity `/api/identity/step-up`, one payment per code, prompt in the web app), hold for review, block and freeze
- [x] M10.5 Async ring detection on Kafka (ledger.events credits and scored transfers; 5+ senders in 10 minutes, 3+ of them held or blocked); scenario S6 (20 accounts, 3 mules) frozen and alerted in under 1 s
- [x] M10.6 Freeze/unfreeze and alerts (freeze commands to the Ledger, confirmed on ledger.replies; alerts on fraud.alerts; hash-chained audit log with verify)
- [x] M10.7 Case management API (list, open, assign, note, close as confirmed fraud or false positive with unfreeze)

#### M10.F — Device-change protection (follow-up, found by scenario S6)
A SIM swap gives a fraudster the victim's texts, so a code sent by SMS proves nothing on a new phone: in S6 the
fraudsters answered the SMS step-ups and Rs. 196,000 reached the mules before the freezes. On a new phone the
extra check must prove something the fraudster does not have: the customer's old phone or their face.
- [x] M10.F1 No SMS step-up on a phone in its cooling-off period (Identity offers only the methods the phone may use)
- [x] M10.F2 Approve from the old phone (the step-up waits for Approve / Deny on a trusted device; pushed live, with "This wasn't me")
- [x] M10.F3 Face check by camera with a liveness prompt (blink, turn), matched against NADRA's photo (mock NADRA; the selfie is not kept)
- [x] M10.F4 SIM-swap signal (CAMARA-style check on the mock telcos; a recent SIM change on a new phone needs a strong step-up for every payment)
- [x] M10.F5 New-phone alerts on the old phone and by email, with "This wasn't me, freeze my wallet"
- [x] M10.F6 Scenarios: S6 with Rs. 0 reaching the mules, S6b a genuine customer changing phones (live: S6 Rs. 0 to the mules, freeze alert 0.9 s; S6b 6 of 6 through, slowest 3.8 s)

### M11 — Notifications & Realtime (weeks 6, 11)
- [x] M11.1 SignalR WalletHub and OpsHub with Redis backplane (new Notifications service, port 5108; the live balance moved here from the Ledger)
- [x] M11.2 Event consumers (identity, ledger, payments, bills, top-up, agents, fraud and dead-letter events; Ledger wallet entries announce every payment once)
- [x] M11.3 English/Urdu templates (the user's language choice; the notification centre re-renders older messages)
- [x] M11.4 In-app, simulated SMS and email (mock SMS and email gateways; notification centre, settings and bell in the web app)
- [x] M11.5 Idempotent sends (one notification per subject; the delivery ID is the gateway's idempotency key; retries with backoff)

### M12 — Reconciliation & Reporting (week 14)
- [x] M12.1 Settlement file ingestion (new Reconciliation service, port 5109: payments tracked from payments, bills and top-up events, which now carry the provider's reference; every party's file fetched nightly at 00:30 Pakistan time, checked whole, kept as evidence)
- [x] M12.2 Matching engine and mismatch classes (missing at provider, unknown to us, duplicate, amount mismatch, settled but failed here, settled but pending here; items settled either side of midnight are not breaks; S8 proven against the mock's answer key)
- [x] M12.3 Resolution workflow (finance role: dispute, resolve as adjusted / recovered / written off / no action, reopen, each with a note; a rerun keeps a break's history and clears what is gone; hash-chained audit log)
- [x] M12.4 Daily invariant report (`/api/ledger/reports/daily`: the day's figures, balances by account, every invariant check and the audit chain)
- [x] M12.5 PDF statements (QuestPDF; `/api/wallets/me/statements/{yyyy-MM}.pdf`, Pakistan months, opening and closing balances)
- [x] M12.6 Audit chain verification (audit viewer for the Ledger, compliance and reconciliation chains, newest first, each with a badge that recomputes the chain)
- [x] M12.7 Business and suspicious-activity reports (business figures per day as JSON or CSV; alerts of a period as CSV and a case written up for filing, each export audited)

### M13 — Simulation & Chaos Engine (weeks 12–13)
- [x] M13.1 Virtual user engine through the real gateway
- [x] M13.2 Behaviour profiles (student, salaried, merchant, agent, fraudster)
- [x] M13.3 Traffic controller (TPS, ramp, pause)
- [x] M13.4 Chaos controller (provider faults, stop containers)
- [x] M13.5 Scenario presets S1–S8 with assertions
- [x] M13.6 Run reports
- [x] M13.7 k6 scripts

### M14 — Frontend Portals (built alongside the backend)
**M14.A Shared**
- [x] M14.A1 Next.js + TypeScript + Tailwind + shadcn/ui-style components (cva, tailwind-merge)
- [x] M14.A2 Typed API client from OpenAPI (openapi-typescript, `npm run api:types`) + TanStack Query
- [x] M14.A3 Auth flow and role-based route guards (/wallet signed in; /ops staff; fraud pages compliance and admin)
- [x] M14.A4 SignalR client hook (M11: /hubs/wallet, /hubs/ops)

**M14.B Customer Wallet (/wallet)**
- [x] M14.B1 Onboarding: phone -> OTP -> MPIN -> CNIC (CNIC verification under Account & limits)
- [x] M14.B2 Home: live balance, quick actions, recent activity
- [x] M14.B3 Send money (wallet / bank)
- [x] M14.B4 Bills, top-up, QR pay
- [x] M14.B5 Live Saga tracker
- [x] M14.B6 History, statements, limits, notifications (monthly PDF statements on the history page)
- [x] M14.B7 Merchant mode and agent mode

**M14.C Ops & Compliance (/ops)**
- [x] M14.C1 Live operations dashboard
- [x] M14.C2 Saga explorer with trace links
- [x] M14.C3 DLQ console (bills and top-ups: replay, refund, confirm)
- [x] M14.C4 Fraud queue, cases, rule editor
- [x] M14.C5 Customer 360 (search by number, CNIC blind index, name or ID; Identity, Ledger, Sagas, Fraud, Notifications on one page; every view logged)
- [x] M14.C6 Reconciliation and invariant history (reconciliation, reports and the audit viewer with M12; every invariant run kept, /ops/invariants)
- [x] M14.C7 Audit log viewer (delivered with M12.6)

**M14.D Simulation Control Center (/sim)**
- [x] M14.D1 Virtual users and traffic controls
- [x] M14.D2 Chaos panel
- [x] M14.D3 Scenario launcher S1–S8
- [x] M14.D4 Live money-flow map of Pakistan (live arcs from sim.metrics through /hubs/ops; Natural Earth outline)
- [x] M14.D5 Invariant tiles
- [x] M14.D6 Run report page and PDF export (GET /runs/{id}/report.pdf, QuestPDF)

### M15 — Observability & Testing (throughout)
- [x] M15.1 OpenTelemetry tracing across services, Kafka (traceparent header, kept in the outbox) and Sagas (trace ID per step)
- [x] M15.2 Prometheus metrics (OTLP push; HTTP, Kafka, Sagas incl. active-by-state gauge, Ledger postings, fraud, providers, circuits)
- [x] M15.3 Grafana dashboards (operations overview, Sagas, providers)
- [x] M15.4 Unit tests
- [x] M15.5 Integration tests (Testcontainers)
- [x] M15.6 Architecture tests (NetArchTest)
- [x] M15.7 Contract tests (event and proto snapshots with backward-compatibility rules)
- [x] M15.8 k6 load tests (delivered with M13.7, `load/`)

### M16 — Hardening, Docs & Demo (weeks 15–16)
- [ ] M16.1 Performance tuning
- [x] M16.2 Security review (SECURITY.md: OWASP API Top 10 per service, least-privilege database roles, production secret guard, gateway headers and size limits, load/security.js sweep with cross-user checks)
- [x] M16.3 Seed data (scripts/seed.ps1 runs the simulator's Demo data scenario: users, L0 customers, everyday payments, a frozen account with a case, a phone change, a stuck bill, a reconciliation break)
- [ ] M16.4 Documentation: README, ADRs, OpenAPI, ER diagram, runbook
- [ ] M16.5 Demo rehearsal and video

---

## 7. How Each Submodule Is Delivered
1. Code is written into this folder, one submodule at a time.
2. Build and tests run before it is marked done.
3. One git commit per submodule with a clear message.
4. The checkbox in this file (ROADMAP.md) is ticked.
