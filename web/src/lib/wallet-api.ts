import { api, newIdempotencyKey } from "./api";
import type {
  DevSms,
  FeeQuote,
  OtpChallenge,
  RegisteredUser,
  RegistrationTicket,
  StatementPage,
  TransferReceipt,
  WalletBalance,
  WalletView,
} from "./types";

// ---- Sign-up (no token; straight to the gateway) ----

export const registration = {
  start: (phoneNumber: string) =>
    api<OtpChallenge>("/api/identity/auth/register/", { method: "POST", body: { phoneNumber }, authenticated: false }),
  verifyOtp: (phoneNumber: string, code: string) =>
    api<RegistrationTicket>("/api/identity/auth/register/verify-otp", { method: "POST", body: { phoneNumber, code }, authenticated: false }),
  setMpin: (registrationToken: string, mpin: string, confirmMpin: string) =>
    api<RegisteredUser>("/api/identity/auth/register/set-mpin", {
      method: "POST",
      body: { registrationToken, mpin, confirmMpin },
      authenticated: false,
    }),
};

// ---- Wallet ----

export type HistoryFilter = { type?: string; direction?: "in" | "out" };

export const walletApi = {
  me: () => api<WalletView>("/api/wallets/me"),
  balance: () => api<WalletBalance>("/api/wallets/me/balance"),
  history: (filter: HistoryFilter, before: number | null, limit = 20) => {
    const query = new URLSearchParams({ limit: String(limit) });
    if (before !== null) query.set("before", String(before));
    if (filter.type) query.set("type", filter.type);
    if (filter.direction) query.set("direction", filter.direction);
    return api<StatementPage>(`/api/wallets/me/transactions?${query}`);
  },
  quote: (amountPaisa: number) => api<FeeQuote>(`/api/wallets/transfers/quote?amountPaisa=${amountPaisa}`),
  /** One key per tap of "Send": a retry of the same tap can never send twice. */
  transfer: (toWalletNumber: string, amountPaisa: number, idempotencyKey: string) =>
    api<TransferReceipt>("/api/wallets/transfers", { method: "POST", body: { toWalletNumber, amountPaisa }, idempotencyKey }),
};

// ---- Step-up OTP (M10.4): confirming a payment the fraud engine asked to step up ----

/** The error code a payment fails with when it needs a one-time code first. */
export const STEP_UP_REQUIRED = "fraud.step_up_required";

export const needsStepUp = (failureCode: string | null | undefined): boolean => failureCode === STEP_UP_REQUIRED;

export type StepUpCode = { expiresInSeconds: number; resendAfterSeconds: number };
export type StepUpConfirmation = { validUntil: string };

/** How a stepped-up payment may be confirmed on this phone (M10.F). */
export type StepUpMethod = "sms" | "device" | "face";
export type StepUpMethods = {
  methods: StepUpMethod[];
  /** Why there is no texted code: a new phone, or a SIM changed recently. */
  reason: "new_phone" | "sim_changed" | null;
  coolingOffUntil: string | null;
  simChangedAt: string | null;
};
export type ApprovalStatus = "Pending" | "Approved" | "Denied" | "Reported" | "Withdrawn" | "Expired";
export type Approval = { id: string; status: ApprovalStatus; deviceName: string; requestedAt: string; expiresAt: string; validUntil?: string | null };

/** The order to offer them in: a texted code where it is allowed (quickest), then the other phone, then the camera. */
export function orderMethods(methods: readonly StepUpMethod[]): StepUpMethod[] {
  const rank: Record<StepUpMethod, number> = { sms: 0, device: 1, face: 2 };
  return [...methods].sort((a, b) => rank[a] - rank[b]);
}

export const stepUpApi = {
  methods: () => api<StepUpMethods>("/api/identity/step-up/methods"),
  /** Texts a code to the signed-in user's phone (refused on a new phone or after a SIM change). */
  start: () => api<StepUpCode>("/api/identity/step-up", { method: "POST" }),
  /** Checks it; the next payment from this device that needs a code then goes through (within 5 minutes). */
  verify: (code: string) => api<StepUpConfirmation>("/api/identity/step-up/verify", { method: "POST", body: { code } }),
  /** Asks the user's other phones to approve the payment. */
  requestApproval: () => api<Approval>("/api/identity/step-up/approvals", { method: "POST" }),
  approval: (id: string) => api<Approval>(`/api/identity/step-up/approvals/${id}`),
  /** Takes back this phone's waiting questions, so the other phone stops asking (on Cancel). */
  withdraw: () => api<void>("/api/identity/step-up/approvals", { method: "DELETE" }),
  /** A live selfie (3 camera frames as data URLs), matched by NADRA with the user's CNIC. */
  face: (frames: string[]) => api<StepUpConfirmation>("/api/identity/step-up/face", { method: "POST", body: { frames } }),
};

/** Requests from the user's new phones, answered on this one (an established phone, M10.F2). */
export const approvalsApi = {
  pending: () => api<Approval[]>("/api/identity/approvals"),
  approve: (id: string) => api<Approval>(`/api/identity/approvals/${id}/approve`, { method: "POST" }),
  deny: (id: string, thisWasntMe: boolean) => api<Approval>(`/api/identity/approvals/${id}/deny`, { method: "POST", body: { thisWasntMe } }),
  /** "This wasn't me": the phone is removed for good and the wallet frozen. */
  report: (deviceId: string) => api<void>(`/api/identity/devices/${deviceId}/report`, { method: "POST" }),
};

// ---- Developer tools (services in Development only) ----

export const devTools = {
  sms: (phoneNumber: string) =>
    api<DevSms[]>(`/api/identity/dev/sms?phoneNumber=${encodeURIComponent(phoneNumber)}`, { authenticated: false }),
  topUp: (amountPaisa: number) =>
    api<WalletView>("/api/wallets/me/dev/top-up", { method: "POST", body: { amountPaisa }, idempotencyKey: newIdempotencyKey() }),
};

/** TanStack Query keys, in one place so live updates touch the same cache entries the screens read. */
export const queryKeys = {
  wallet: ["wallet"] as const,
  me: ["wallet", "me"] as const,
  balance: ["wallet", "balance"] as const,
  history: (filter: HistoryFilter) => ["wallet", "history", filter.type ?? "", filter.direction ?? ""] as const,
  quote: (amountPaisa: number) => ["wallet", "quote", amountPaisa] as const,
};
