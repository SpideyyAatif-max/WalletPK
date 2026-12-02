import { api } from "./api";
import type { components as Identity } from "./api-types/identity";
import type { components as Ledger } from "./api-types/ledger";
import type { components as Notifications } from "./api-types/notifications";
import type { StatementLine, StatementPage } from "./types";

export type CustomerMatch = Identity["schemas"]["CustomerMatch"];
export type CustomerProfile = Identity["schemas"]["CustomerProfile"];
export type CustomerDevice = Identity["schemas"]["CustomerDevice"];
export type LimitUsage = Identity["schemas"]["LimitUsageView"];
export type CustomerWallet = Ledger["schemas"]["WalletView"];
export type CustomerMoney = { wallets: CustomerWallet[]; transactions: StatementPage | null };
export type CustomerNotifications = Notifications["schemas"]["CustomerNotifications"];
export type StaffDelivery = Notifications["schemas"]["StaffDeliveryView"];

/** Customer 360 (M14.C5): one customer as Identity, the Ledger and Notifications know them. */
export const customerApi = {
  search: (query: string) => api<CustomerMatch[]>(`/api/identity/ops/customers?q=${encodeURIComponent(query)}`),
  profile: (userId: string) => api<CustomerProfile>(`/api/identity/ops/customers/${userId}`),
  money: (userId: string) => api<CustomerMoney>(`/api/ledger/ops/customers/${userId}`),
  transactions: (userId: string, before?: number) =>
    api<StatementPage>(`/api/ledger/ops/customers/${userId}/transactions?limit=20${before ? `&before=${before}` : ""}`),
  notifications: (userId: string) => api<CustomerNotifications>(`/api/notifications/ops/customers/${userId}?limit=15`),
};

export const customerKeys = {
  search: (query: string) => ["ops", "customers", "search", query] as const,
  profile: (userId: string) => ["ops", "customer", userId, "profile"] as const,
  money: (userId: string) => ["ops", "customer", userId, "money"] as const,
  transactions: (userId: string) => ["ops", "customer", userId, "transactions"] as const,
  notifications: (userId: string) => ["ops", "customer", userId, "notifications"] as const,
};

/** What a search text looks like, so the box can say how it will search. */
export function queryKind(text: string): "phone" | "cnic" | "id" | "name" | null {
  const trimmed = text.trim();
  if (/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(trimmed)) return "id";
  if (/^[\d\s+-]+$/.test(trimmed)) {
    const digits = trimmed.replace(/\D/g, "");
    if (digits.length === 13 && !trimmed.startsWith("+")) return "cnic";
    if (digits.length >= 10 && digits.length <= 12) return "phone";
    return null;
  }

  return (trimmed.match(/\p{L}/gu)?.length ?? 0) >= 3 ? "name" : null;
}

export type DeviceState = { label: string; tone: "good" | "warn" | "bad" | "neutral"; detail?: string };

/** How a phone on the account stands, worst first: reported, revoked, SIM just changed, cooling off, trusted. */
export function deviceState(device: CustomerDevice, now: number): DeviceState {
  if (device.reportedAt) return { label: "Reported", tone: "bad", detail: "The customer said it was not theirs" };
  if (device.revokedAt || device.status === "Revoked") return { label: "Removed", tone: "neutral" };
  const simChanged = device.simChangedAt ? now - Date.parse(device.simChangedAt) : null;
  if (simChanged !== null && simChanged < 48 * 3_600_000) return { label: "SIM changed", tone: "warn", detail: "The number moved to a new SIM in the last 48 hours" };
  if (device.coolingOffUntil && Date.parse(device.coolingOffUntil) > now) return { label: "New phone", tone: "warn", detail: "In its 24-hour cooling-off" };
  return { label: "Trusted", tone: "good" };
}

/** Used share of a limit, 0–100. */
export function usedPercent(usage: Pick<LimitUsage, "used" | "limit">): number {
  const limit = usage.limit.minorUnits;
  return limit <= 0 ? 0 : Math.min(Math.round((usage.used.minorUnits / limit) * 100), 100);
}

/** Wallet kinds as staff call them. */
export const walletNames: Record<string, string> = {
  CustomerWallet: "Wallet",
  MerchantWallet: "Merchant wallet",
  AgentWallet: "Agent float",
};

/** The statement lines the API returned, as the shared transaction list shows them. */
export const linesOf = (page: StatementPage | null | undefined): StatementLine[] => page?.items ?? [];
