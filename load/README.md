# Load tests (k6)

Three [k6](https://k6.io) scripts check the performance targets in the proposal against a running stack, and a
fourth (`security.js`) checks who may call what (see [SECURITY.md](../SECURITY.md)).
They go through the gateway like the phones do, and sign their own users up in `setup()`.

| Script | Target | Default load |
| --- | --- | --- |
| `reads.js` | NFR-1.1: balance and history reads, p95 < 10 ms | 200 reads/s for 2 min, 50 users |
| `p2p.js` | NFR-1.2: P2P transfer end to end (request → Completed), p95 < 150 ms | 20 transfers/s for 2 min |
| `ramp-500.js` | NFR-1.3: 500 TPS for 10 minutes without errors | ramp 2 min, hold 10 min; 80 % reads, 20 % transfers |
| `security.js` | M16.2: every route refuses anonymous callers and every staff route refuses customers; cross-user (BOLA) checks | one pass, about a minute |

`reads.js` and `p2p.js` start with 15 seconds of light warm-up (the services compile code and fill their
pools on the first requests); the thresholds only look at the main run. k6 fails the run (exit code 99) when
a threshold is missed, so the scripts can gate a pipeline.

## Running

The stack must run in Development (the `docker compose` default): sign-up reads the code from the
development SMS inbox and funds wallets with the development top-up.

```bash
docker compose --profile apps up -d

# k6 installed
k6 run load/reads.js

# or with Docker (on Linux; on Docker Desktop use -e BASE_URL=http://host.docker.internal:5000 instead of --network host)
docker run --rm -i --network host -v "$PWD/load:/load" grafana/k6 run /load/p2p.js

# security.js reads the OpenAPI files in web/openapi, so mount the whole repository
docker run --rm -i --network host -v "$PWD:/repo" -w /repo grafana/k6 run load/security.js
```

Settings, all optional (`-e NAME=value`):

| Setting | Default | Meaning |
| --- | --- | --- |
| `BASE_URL` | `http://localhost:5000` | The gateway |
| `SIM_KEY` | `dev-only-simulation-key` | The gateway's `RateLimiting:SimulationKey` (see below) |
| `RATE`, `DURATION`, `USERS` | per script | `reads.js` and `p2p.js` |
| `PEAK`, `RAMP`, `HOLD`, `USERS`, `TRANSFER_SHARE` | 500, 2m, 10m, …, 0.2 | `ramp-500.js` |

Things that are easy to trip over:

- **Rate limits.** Every request from one machine shares one per-IP limit at the gateway. The scripts send
  the simulation key with an `X-Simulated-Client` header per user, so each virtual user is limited as
  its own phone, with the same limits as a real phone (the M13 simulator does the same). Without the key
  the gateway ignores the header, so a forged one gains nothing.
- **Fraud rules apply.** The velocity rule sends a user's tenth payment within a minute to review. The
  scripts spread transfers over enough users (fewer than nine a minute each) unless `USERS` says
  otherwise, and send small amounts between a few regular contacts.
- **KYC limits apply.** Users are L1: at most Rs. 500,000 in the wallet and Rs. 100,000 out a day. Each is
  funded with Rs. 200,000 and sends Rs. 100–150 at a time.
- **Measured at the client.** The latencies include the gateway hop and the test machine. When k6 runs
  on the same machine as the stack, it competes with the services for the CPU: give it its own machine
  for numbers that mean something. The service-side figures are in Grafana.
- **After a run**, check the books: `GET /api/ledger/invariants` (as staff) must pass (NFR-2.1).

For scenarios with faults and assertions (provider outages, a broker crash, a SIM-swap ring) use the
simulator instead: `POST /api/simulation/scenarios/{S1..S8}/run` (see the main README).
