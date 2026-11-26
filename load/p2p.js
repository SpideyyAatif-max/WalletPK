// NFR-1.2: a P2P transfer end to end, p95 < 150 ms.
//
//   k6 run load/p2p.js                                  # 20 transfers/s for 2 minutes, 150 users
//   k6 run -e RATE=100 -e DURATION=5m load/p2p.js       # 750 users (USERS= to choose)
//
// "End to end" is from the transfer request to the transfer reading Completed: Payments accepts it,
// the Ledger posts it (Kafka both ways) and the saga finishes. The MPIN confirmation before it is
// measured on its own (mpin_confirm): it is the user proving who they are, and on purpose slow
// (Argon2id, ~50 ms a hash on one core; the identity service runs at most one hash per core).

import { scenario } from 'k6/execution';
import { Counter, Trend } from 'k6/metrics';
import { check, fresh, follow, signUpMany, transfer } from './lib/walletpk.js';

const RATE = Number(__ENV.RATE || 20);
// The fraud velocity rule reviews a user's tenth payment within a minute: spread the transfers so each
// user sends fewer than nine a minute.
const USERS = Number(__ENV.USERS || Math.max(20, Math.ceil(RATE * 60 / 8)));

const endToEnd = new Trend('p2p_end_to_end', true);
const outcomes = new Counter('p2p_outcomes');

export const options = {
  setupTimeout: '15m',
  scenarios: {
    // Warm-up first (the services' first requests compile code and fill pools); the thresholds ignore it.
    warmup: {
      executor: 'constant-arrival-rate',
      rate: 1,
      timeUnit: '1s',
      duration: '15s',
      preAllocatedVUs: 5,
      maxVUs: 20,
    },
    p2p: {
      executor: 'constant-arrival-rate',
      startTime: '15s',
      rate: RATE,
      timeUnit: '1s',
      duration: __ENV.DURATION || '2m',
      preAllocatedVUs: 50,
      maxVUs: 500,
    },
  },
  thresholds: {
    'p2p_end_to_end{scenario:p2p}': ['p(95)<150'],
    'http_req_duration{name:p2p-transfers,scenario:p2p}': ['p(95)<100'],
    'checks{check:transfer completed,scenario:p2p}': ['rate>0.99'],
  },
};

export function setup() {
  // Rs. 200,000 each (an L1 wallet holds at most Rs. 500,000) against Rs. 100–150 transfers: nobody runs
  // dry or reaches the daily limit, and no fraud rule is about amounts this small.
  return { users: signUpMany(USERS, 20000000) };
}

export default function (data) {
  const i = scenario.iterationInTest;
  const from = fresh(data.users[i % data.users.length]);
  const to = data.users[(i + 1 + (i % 3)) % data.users.length];

  const started = Date.now();
  const sent = transfer(from, to.phone, 10000 + 100 * (i % 50));
  if (!check(sent, { 'transfer accepted': (r) => r.status === 202 })) {
    outcomes.add(1, { outcome: `http_${sent.status}` });
    return;
  }

  const done = follow(from, sent.json().id, started);
  outcomes.add(1, { outcome: done.state });
  if (check(done, { 'transfer completed': (d) => d.state === 'Completed' })) {
    endToEnd.add(done.ms);
  }
}
