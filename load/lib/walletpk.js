// Shared helpers for the k6 scripts: WalletPK as a phone sees it, through the gateway.
//
// Every virtual user is its own phone: with the simulation key (SIM_KEY, the gateway's
// RateLimiting:SimulationKey) the gateway rate-limits each one on its own, as it would real phones;
// without it every request from this machine shares one per-IP limit and the test hits 429s.
//
// Sign-up uses the Development-only endpoints (the SMS inbox and the dev top-up), so run against a
// stack started with ASPNETCORE_ENVIRONMENT=Development (the docker compose default).

import http from 'k6/http';
import { check, fail, sleep } from 'k6';

export const BASE_URL = (__ENV.BASE_URL || 'http://localhost:5000').replace(/\/$/, '');
export const SIM_KEY = __ENV.SIM_KEY || 'dev-only-simulation-key';
export const MPIN = __ENV.MPIN || '24680';

const PREFIXES = ['0300', '0310', '0321', '0333', '0345'];
// KYC wants a name as on a CNIC: letters and spaces only.
const FIRST = ['Ahmed', 'Ayesha', 'Bilal', 'Fatima', 'Hamza', 'Hira', 'Imran', 'Maryam', 'Usman', 'Zainab'];
const LAST = ['Khan', 'Malik', 'Qureshi', 'Siddiqui', 'Butt', 'Chaudhry', 'Sheikh', 'Raza'];

export function uuid() {
  // RFC 4122 version 4, good enough for Idempotency-Keys and installation IDs.
  return 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, (c) => {
    const r = (Math.random() * 16) | 0;
    return (c === 'x' ? r : (r & 0x3) | 0x8).toString(16);
  });
}

function pick(list) {
  return list[Math.floor(Math.random() * list.length)];
}

function digits(from, to) {
  return String(from + Math.floor(Math.random() * (to - from)));
}

/** A fresh mobile number (never ending 000, which the mock providers treat specially). */
export function newPhone() {
  let subscriber;
  do {
    subscriber = digits(1000000, 10000000);
  } while (subscriber.endsWith('000'));
  const prefix = PREFIXES[Math.floor(Math.random() * PREFIXES.length)];
  return `+92${prefix.slice(1)}${subscriber}`;
}

function headers(phone, token, extra) {
  const h = {
    'Content-Type': 'application/json',
    'X-Simulation-Key': SIM_KEY,
    'X-Simulated-Client': phone,
  };
  if (token) h.Authorization = `Bearer ${token}`;
  return Object.assign(h, extra || {});
}

/** A call as <phone>, optionally signed in. `tags.name` groups the metrics per endpoint. */
export function call(method, path, phone, { token, body, key, extra, name } = {}) {
  const params = {
    headers: headers(phone, token, Object.assign(key ? { 'Idempotency-Key': key } : {}, extra || {})),
    tags: { name: name || path.split('?')[0] },
    responseCallback: http.expectedStatuses({ min: 200, max: 499 }),
  };
  return http.request(method, `${BASE_URL}${path}`, body === undefined ? null : JSON.stringify(body), params);
}

function expect(response, what) {
  if (response.status < 200 || response.status >= 300) {
    fail(`${what}: HTTP ${response.status} ${response.body}`);
  }
  return response.json();
}

/** The code in the newest text to <phone> that is not one of <tried>. */
function otp(phone, tried = []) {
  for (let attempt = 0; attempt < 20; attempt++) {
    const inbox = call('GET', `/api/identity/dev/sms?phoneNumber=${encodeURIComponent(phone)}`, phone, { name: 'dev/sms' });
    if (inbox.status === 200) {
      const messages = inbox.json();
      const match = messages.length > 0 ? String(messages[0].message || '').match(/\b\d{6}\b/) : null;
      if (match && !tried.includes(match[0])) return match[0];
    }
    sleep(0.1);
  }
  fail(`No (new) code was texted to ${phone} (is the platform in Development?)`);
}

/** Posts a texted code; if it was not the right one (a text still on its way), tries the next one in. */
function withCode(phone, path, body, what) {
  const tried = [];
  for (let attempt = 0; attempt < 3; attempt++) {
    const code = otp(phone, tried);
    tried.push(code);
    const answer = call('POST', path, phone, { body: Object.assign({}, body, { code }) });
    if (!(answer.status === 400 && String(answer.body).includes('otp.incorrect'))) return expect(answer, what);
    sleep(0.3);
  }
  fail(`${what}: no texted code was accepted for ${phone}`);
}

function cnic() {
  return `${digits(1, 7)}${digits(1000, 10000)}${digits(1000000, 10000000)}${digits(1, 10)}`;
}

/**
 * Signs a new customer up (phone, OTP, MPIN), signs in on a new device, verifies the CNIC (KYC L1) and
 * funds the wallet. Returns { phone, token, refreshToken, expiresAt }.
 */
export function signUp(fundPaisa = 5000000) {
  const phone = newPhone();
  expect(call('POST', '/api/identity/auth/register', phone, { body: { phoneNumber: phone } }), 'register');
  const ticket = withCode(phone, '/api/identity/auth/register/verify-otp', { phoneNumber: phone }, 'verify OTP');
  expect(call('POST', '/api/identity/auth/register/set-mpin', phone, {
    body: { registrationToken: ticket.registrationToken, mpin: MPIN, confirmMpin: MPIN },
  }), 'set MPIN');

  let login = call('POST', '/api/identity/auth/login', phone, {
    body: { phoneNumber: phone, mpin: MPIN, installationId: uuid(), deviceName: 'k6' },
  });
  let tokens = login.status === 202
    ? withCode(phone, '/api/identity/auth/login/verify-device', { challengeId: login.json().challengeId }, 'verify the device')
    : expect(login, 'log in');

  const year = 1970 + Math.floor(Math.random() * 35);
  expect(call('POST', '/api/identity/kyc', phone, {
    token: tokens.accessToken,
    body: { cnic: cnic(), fullName: `${pick(FIRST)} ${pick(LAST)}`, dateOfBirth: `${year}-0${1 + Math.floor(Math.random() * 9)}-1${Math.floor(Math.random() * 9)}` },
  }), 'KYC');
  // The token carries the KYC tier: a fresh one has L1.
  tokens = expect(call('POST', '/api/identity/auth/refresh', phone, { body: { refreshToken: tokens.refreshToken } }), 'refresh');

  const user = { phone, token: tokens.accessToken, refreshToken: tokens.refreshToken, expiresAt: Date.now() + tokens.expiresIn * 1000 };
  if (fundPaisa > 0) fund(user, fundPaisa);
  return user;
}

/** At most Rs. 100,000 per development top-up. */
const MAX_TOP_UP_PAISA = 10000000;

/** Development top-up, in parts of at most Rs. 100,000. The Ledger opens the wallet a moment after sign-up, so wait for it. */
export function fund(user, amountPaisa) {
  for (let left = amountPaisa; left > 0; left -= MAX_TOP_UP_PAISA) {
    topUp(user, Math.min(left, MAX_TOP_UP_PAISA));
  }
}

function topUp(user, amountPaisa) {
  for (let attempt = 0; attempt < 60; attempt++) {
    const funded = call('POST', '/api/wallets/me/dev/top-up', user.phone, { token: user.token, key: uuid(), body: { amountPaisa }, name: 'dev/top-up' });
    if (funded.status >= 200 && funded.status < 300) return;
    if (!String(funded.body).includes('wallet.not_found')) fail(`fund ${user.phone}: HTTP ${funded.status} ${funded.body}`);
    sleep(0.5);
  }
  fail(`The wallet of ${user.phone} never appeared`);
}

/** Signs up <count> users (setup() runs once, before the load). */
export function signUpMany(count, fundPaisa) {
  const users = [];
  for (let i = 0; i < count; i++) users.push(signUp(fundPaisa));
  return users;
}

/** Renews the user's token when it is about to run out (tokens last 15 minutes; long tests outlive them). */
export function fresh(user) {
  if (user.expiresAt - Date.now() > 60000) return user;
  const refreshed = call('POST', '/api/identity/auth/refresh', user.phone, { body: { refreshToken: user.refreshToken } });
  if (refreshed.status === 200) {
    const tokens = refreshed.json();
    user.token = tokens.accessToken;
    user.refreshToken = tokens.refreshToken;
    user.expiresAt = Date.now() + tokens.expiresIn * 1000;
  }
  return user;
}

/**
 * A P2P transfer confirmed with the MPIN (the confirmation is bound to the Idempotency-Key).
 * Returns the transfer's response (202 Accepted) or the refused confirmation.
 */
export function transfer(from, toPhone, amountPaisa) {
  const key = uuid();
  const confirmation = call('POST', '/api/identity/mpin/confirm', from.phone, { token: from.token, body: { mpin: MPIN, idempotencyKey: key }, name: 'mpin/confirm' });
  if (confirmation.status !== 200) return confirmation;
  return call('POST', '/api/payments/p2p-transfers', from.phone, {
    token: from.token,
    key,
    extra: { 'X-Mpin-Confirmation': confirmation.json().confirmationToken },
    body: { toWalletNumber: toPhone, amountPaisa, note: 'k6' },
    name: 'p2p-transfers',
  });
}

/** Polls a transfer until it is Completed or Failed; the final status and the time from <startedAt> (ms). */
export function follow(user, id, startedAt, timeoutMs = 30000) {
  while (Date.now() - startedAt < timeoutMs) {
    const status = call('GET', `/api/payments/p2p-transfers/${id}`, user.phone, { token: user.token, name: 'p2p-transfers/{id}' });
    if (status.status === 200) {
      const state = status.json().status;
      if (state === 'Completed' || state === 'Failed') return { state, ms: Date.now() - startedAt };
    }
    sleep(0.02);
  }
  return { state: 'Timeout', ms: Date.now() - startedAt };
}

export { check };
