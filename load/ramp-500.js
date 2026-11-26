// NFR-1.3: sustain 500 TPS for 10 minutes without errors.
//
//   k6 run load/ramp-500.js                             # ramp to 500/s over 2 min, hold 10 min
//   k6 run -e PEAK=100 -e HOLD=2m load/ramp-500.js      # a smaller machine
//
// The mix is what a wallet sees: mostly balance and history reads, some transfers. "Without errors"
// means no 5xx and no dropped connections (http_req_failed: 4xx business answers such as a fraud
// step-up are expected and counted apart), and k6 never fell behind the schedule (dropped_iterations).
// Run the Ledger invariant check afterwards: GET /api/ledger/invariants must pass (NFR-2.1).

import { scenario } from 'k6/execution';
import { Counter } from 'k6/metrics';
import { call, check, fresh, signUpMany, transfer } from './lib/walletpk.js';

const PEAK = Number(__ENV.PEAK || 500);
const TRANSFER_SHARE = Number(__ENV.TRANSFER_SHARE || 0.2);
// Fewer than nine transfers a minute each, or the fraud velocity rule starts reviewing them.
const USERS = Number(__ENV.USERS || Math.max(50, Math.ceil(PEAK * TRANSFER_SHARE * 60 / 8)));

const declined = new Counter('business_declines');

export const options = {
  setupTimeout: '30m',
  scenarios: {
    ramp: {
      executor: 'ramping-arrival-rate',
      startRate: 0,
      timeUnit: '1s',
      preAllocatedVUs: 200,
      maxVUs: 2000,
      stages: [
        { target: PEAK, duration: __ENV.RAMP || '2m' },
        { target: PEAK, duration: __ENV.HOLD || '10m' },
        { target: 0, duration: '15s' },
      ],
    },
  },
  thresholds: {
    http_req_failed: ['rate==0'],
    dropped_iterations: ['count==0'],
    'http_req_duration{name:/api/wallets/me}': ['p(95)<10'],
    'http_req_duration{name:p2p-transfers}': ['p(95)<150'],
  },
};

export function setup() {
  return { users: signUpMany(USERS, 20000000) };
}

export default function (data) {
  const i = scenario.iterationInTest;
  const user = fresh(data.users[i % data.users.length]);

  if (Math.random() < TRANSFER_SHARE) {
    const to = data.users[(i + 1 + (i % 3)) % data.users.length];
    const sent = transfer(user, to.phone, 10000 + 100 * (i % 50));
    if (sent.status >= 400 && sent.status < 500) declined.add(1, { code: String((sent.json() || {}).code || sent.status) });
    check(sent, { 'transfer answered': (r) => r.status === 202 || (r.status >= 400 && r.status < 500) });
    return;
  }

  const read = i % 2 === 0
    ? call('GET', '/api/wallets/me', user.phone, { token: user.token })
    : call('GET', '/api/wallets/me/transactions?limit=20', user.phone, { token: user.token, name: '/api/wallets/me/transactions' });
  check(read, { 'read answered 200': (r) => r.status === 200 });
}
