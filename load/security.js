// Security sweep (M16.2): who may call what, against a running stack, through the gateway.
//
// 1. Every route in web/openapi/*.json is called anonymously: all must answer 401 except the short list of
//    public routes below (sign-up, sign-in, the token keys, the signed Raast webhook, development tools).
// 2. Every staff route is called as an ordinary customer: all must answer 403.
// 3. Every customer route with an id in its path is called with an id that does not exist: never 2xx, never 5xx.
//    (A statement's {month} is not an id: it is the caller's own statement.)
// 4. Cross-user flows (OWASP API1, BOLA): user A makes real things (a transfer, a money request, a saved biller,
//    a top-up, notifications, a device); user B asks for them, or acts on them, by id. Each must answer 404, as
//    if the thing did not exist, and A's things must be unchanged afterwards.
//
// No route may answer 5xx. Run from the repository root (it reads ../web/openapi):
//   k6 run load/security.js
//   docker run --rm -i --network host -v "$PWD:/repo" -w /repo grafana/k6 run load/security.js
// It exits non-zero when any check fails, so it can gate a pipeline.

import { check, fail, group, sleep } from 'k6';
import { call as rawCall, signUp, transfer, uuid, newPhone, MPIN } from './lib/walletpk.js';

const SERVICES = ['identity', 'ledger', 'payments', 'bills', 'topups', 'agents', 'fraud', 'notifications', 'reconciliation', 'simulation'];
const SPECS = SERVICES.map((name) => ({ name, spec: JSON.parse(open(`../web/openapi/${name}.json`)) }));

/** Routes anyone may call: getting an account and a token, the keys to check tokens with, and the bank's webhook (HMAC-signed). */
const PUBLIC = [
  'POST /api/identity/auth/register',
  'POST /api/identity/auth/register/verify-otp',
  'POST /api/identity/auth/register/set-mpin',
  'POST /api/identity/auth/login',
  'POST /api/identity/auth/login/verify-device',
  'POST /api/identity/auth/refresh',
  'POST /api/identity/auth/logout',
  'GET /.well-known/openid-configuration',
  'GET /.well-known/jwks.json',
  'POST /webhooks/raast/transfer-status',
];

/** Development-only tools (absent outside Development): not part of the contract under test. */
const isDevTool = (path) => path.includes('/dev/');

/** Staff routes: operations consoles, compliance, finance, the ledger's books and the simulator. */
const STAFF = [/\/ops(\/|$)/, /^\/api\/fraud\//, /^\/api\/reconciliation\//, /^\/api\/simulation\//, /^\/api\/ledger\//];
const isStaff = (path) => STAFF.some((pattern) => pattern.test(path));

export const options = {
  vus: 1,
  iterations: 1,
  setupTimeout: '3m',
  thresholds: { checks: ['rate==1'] },
};

function routes() {
  const list = [];
  for (const { name, spec } of SPECS) {
    for (const [path, operations] of Object.entries(spec.paths)) {
      for (const method of Object.keys(operations)) {
        if (['get', 'post', 'put', 'delete', 'patch'].includes(method)) {
          list.push({ service: name, method: method.toUpperCase(), path });
        }
      }
    }
  }
  return list;
}

/** The path with every {parameter} filled in: a fresh id, or a plausible value for the few that are not ids. */
function fill(path) {
  return path.replace(/\{([^}]+)\}/g, (_, parameter) => {
    if (parameter === 'month') return '2026-01';
    if (parameter === 'code') return 'ZZ999';
    if (parameter === 'provider') return 'biller:KE';
    if (parameter === 'name') return 'redis';
    return uuid();
  });
}

/** A call that waits out the per-phone rate limit (the sweep sends far faster than a phone would). */
function call(method, path, phone, options) {
  for (let attempt = 0; ; attempt++) {
    const response = rawCall(method, path, phone, options);
    if (response.status !== 429 || attempt >= 20) return response;
    sleep(Number(response.headers['Retry-After']) || 1);
  }
}

const statusIs = (response, expected) => (Array.isArray(expected) ? expected.includes(response.status) : response.status === expected);

function expectStatus(label, response, expected) {
  const ok = check(response, { [label]: (r) => statusIs(r, expected) });
  if (!ok) console.error(`${label}: got HTTP ${response.status} ${String(response.body).slice(0, 200)}`);
  return ok;
}

function confirmation(user, idempotencyKey) {
  const answer = call('POST', '/api/identity/mpin/confirm', user.phone, { token: user.token, body: { mpin: MPIN, idempotencyKey }, name: 'mpin/confirm' });
  if (answer.status !== 200) fail(`MPIN confirmation for ${user.phone}: HTTP ${answer.status} ${answer.body}`);
  return answer.json().confirmationToken;
}

function created(response, what) {
  if (response.status < 200 || response.status >= 300) fail(`${what}: HTTP ${response.status} ${response.body}`);
  return response.json();
}

export function setup() {
  // A and C know each other; B is the attacker, a verified customer in good standing.
  return { a: signUp(2000000), b: signUp(2000000), c: signUp(2000000) };
}

export default function ({ a, b, c }) {
  const all = routes();
  const as = (user, method, path, body, name) => call(method, path, user.phone, { token: user.token, body, key: uuid(), name: name || path });

  group('anonymous callers are turned away', () => {
    for (const route of all) {
      const id = `${route.method} ${route.path}`;
      if (PUBLIC.includes(id) || isDevTool(route.path)) continue;
      const response = call(route.method, fill(route.path), newPhone(), { body: route.method === 'GET' || route.method === 'DELETE' ? undefined : {}, key: uuid(), name: route.path });
      expectStatus(`anonymous ${id} → 401`, response, 401);
    }
  });

  group('customers are kept out of staff routes', () => {
    for (const route of all) {
      if (!isStaff(route.path) || isDevTool(route.path)) continue;
      const response = as(b, route.method, fill(route.path), route.method === 'GET' || route.method === 'DELETE' ? undefined : {}, route.path);
      expectStatus(`customer ${route.method} ${route.path} → 403`, response, 403);
    }
  });

  group('unknown ids are answered as unknown, never with a crash', () => {
    for (const route of all) {
      const id = `${route.method} ${route.path}`;
      if (!route.path.includes('{') || route.path.includes('{month}') || isStaff(route.path) || isDevTool(route.path) || PUBLIC.includes(id)) continue;
      const response = as(b, route.method, fill(route.path), route.method === 'GET' || route.method === 'DELETE' ? undefined : {}, route.path);
      check(response, { [`customer ${id} with an unknown id → 4xx`]: (r) => r.status >= 400 && r.status < 500 })
        || console.error(`${id}: got HTTP ${response.status} ${String(response.body).slice(0, 200)}`);
    }
  });

  group("one customer cannot see or touch another's things (BOLA)", () => {
    // A transfer from A to C.
    const sent = transfer(a, c.phone, 12300);
    const transferId = created(sent, 'transfer A → C').id;
    expectStatus('B reads A\'s transfer → 404', as(b, 'GET', `/api/payments/p2p-transfers/${transferId}`, undefined, 'p2p-transfers/{id}'), 404);
    expectStatus('A reads A\'s transfer → 200', as(a, 'GET', `/api/payments/p2p-transfers/${transferId}`, undefined, 'p2p-transfers/{id}'), 200);
    check(as(b, 'GET', '/api/payments/p2p-transfers', undefined), {
      "A's transfer is not in B's list": (r) => r.status === 200 && !String(r.body).includes(transferId),
    });

    // A asks C for money; B tries to read, decline and cancel it.
    const request = created(as(a, 'POST', '/api/payments/requests', { fromWalletNumber: c.phone, amountPaisa: 5000, note: 'tea', expiresInHours: 24 }), 'money request A ← C');
    expectStatus('B reads A\'s money request → 404', as(b, 'GET', `/api/payments/requests/${request.id}`, undefined, 'requests/{id}'), 404);
    expectStatus('B declines a request meant for C → 404', as(b, 'POST', `/api/payments/requests/${request.id}/decline`, {}, 'requests/{id}/decline'), 404);
    expectStatus('B cancels A\'s request → 404', as(b, 'POST', `/api/payments/requests/${request.id}/cancel`, {}, 'requests/{id}/cancel'), 404);
    const payKey = uuid();
    const payAttempt = call('POST', `/api/payments/requests/${request.id}/pay`, b.phone, {
      token: b.token, key: payKey, body: {}, extra: { 'X-Mpin-Confirmation': confirmation(b, payKey) }, name: 'requests/{id}/pay',
    });
    expectStatus('B pays a request meant for C → refused (403/404)', payAttempt, [403, 404]);
    check(as(a, 'GET', `/api/payments/requests/${request.id}`, undefined, 'requests/{id}'), {
      "A's request is still pending": (r) => r.status === 200 && r.json().status === 'Pending',
    });

    // A saves a biller; B tries to delete it.
    const saved = created(as(a, 'POST', '/api/bills/saved', { biller: 'KE', consumerNumber: '0400012345671', nickname: 'Home' }), 'saved biller');
    expectStatus('B deletes A\'s saved biller → 404', as(b, 'DELETE', `/api/bills/saved/${saved.id}`, undefined, 'bills/saved/{id}'), 404);
    check(as(a, 'GET', '/api/bills/saved', undefined), { "A's saved biller is still there": (r) => r.status === 200 && String(r.body).includes(saved.id) });

    // A tops up a phone; B asks for it.
    const topUpKey = uuid();
    const topUp = call('POST', '/api/topups', a.phone, {
      token: a.token, key: topUpKey, extra: { 'X-Mpin-Confirmation': confirmation(a, topUpKey) },
      body: { msisdn: a.phone, amountPaisa: 10000, bundleCode: null, bundleName: null }, name: '/api/topups',
    });
    const topUpId = created(topUp, 'top-up').id;
    expectStatus('B reads A\'s top-up → 404', as(b, 'GET', `/api/topups/${topUpId}`, undefined, 'topups/{id}'), 404);

    // A's notifications (from the transfer and the request); B tries to mark one read.
    const inbox = created(as(a, 'GET', '/api/notifications', undefined), "A's notifications");
    const items = Array.isArray(inbox) ? inbox : inbox.items || [];
    if (items.length > 0) {
      const note = items[0];
      expectStatus('B marks A\'s notification read → 404', as(b, 'POST', `/api/notifications/${note.id}/read`, {}, 'notifications/{id}/read'), 404);
    } else {
      console.warn('A has no notifications yet: the notification check was skipped');
    }

    // A's device; B tries to remove or report it.
    const devices = created(as(a, 'GET', '/api/identity/devices', undefined), "A's devices");
    const device = (Array.isArray(devices) ? devices : devices.items || [])[0];
    expectStatus('B removes A\'s device → 404', as(b, 'DELETE', `/api/identity/devices/${device.id}`, undefined, 'devices/{id}'), 404);
    expectStatus('B reports A\'s device lost → 404', as(b, 'POST', `/api/identity/devices/${device.id}/report`, {}, 'devices/{id}/report'), 404);
    check(as(a, 'GET', '/api/wallets/me/balance', undefined), { 'A is still signed in on that device': (r) => r.status === 200 });
  });
}
