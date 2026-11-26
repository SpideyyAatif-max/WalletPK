// NFR-1.1: balance and history reads, p95 < 10 ms.
//
//   k6 run load/reads.js                               # 200 reads/s for 2 minutes, 50 users
//   k6 run -e RATE=500 -e DURATION=5m -e USERS=200 load/reads.js
//
// The latency is measured at the client, through the gateway, so it includes the gateway hop: the
// service-side figure (walletpk_http_server_request_duration in Grafana) is lower.

import { scenario } from 'k6/execution';
import { call, check, fresh, signUpMany } from './lib/walletpk.js';

const RATE = Number(__ENV.RATE || 200);
const USERS = Number(__ENV.USERS || 50);

export const options = {
  setupTimeout: '10m',
  scenarios: {
    // Warm-up first (the services' first requests compile code and fill pools); the thresholds ignore it.
    warmup: {
      executor: 'constant-arrival-rate',
      rate: Math.max(1, Math.round(RATE / 10)),
      timeUnit: '1s',
      duration: '15s',
      preAllocatedVUs: 10,
      maxVUs: 50,
    },
    reads: {
      executor: 'constant-arrival-rate',
      startTime: '15s',
      rate: RATE,
      timeUnit: '1s',
      duration: __ENV.DURATION || '2m',
      preAllocatedVUs: 50,
      maxVUs: 400,
    },
  },
  thresholds: {
    'http_req_duration{name:/api/wallets/me,scenario:reads}': ['p(95)<10'],
    'http_req_duration{name:/api/wallets/me/transactions,scenario:reads}': ['p(95)<10'],
    'checks{scenario:reads}': ['rate>0.999'],
  },
};

export function setup() {
  return { users: signUpMany(USERS, 1000000) };
}

export default function (data) {
  const user = fresh(data.users[scenario.iterationInTest % data.users.length]);
  const read = scenario.iterationInTest % 2 === 0
    ? call('GET', '/api/wallets/me', user.phone, { token: user.token })
    : call('GET', '/api/wallets/me/transactions?limit=20', user.phone, { token: user.token, name: '/api/wallets/me/transactions' });
  check(read, { 'read answered 200': (r) => r.status === 200 });
}
