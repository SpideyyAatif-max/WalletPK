import { describe, expect, it } from "vitest";
import { deviceState, queryKind, usedPercent, type CustomerDevice } from "./customers";
import { invariantLabel, triggerNames } from "./invariants";

const now = Date.parse("2026-12-02T12:00:00Z");
const device = (overrides: Partial<CustomerDevice> = {}): CustomerDevice => ({
  deviceId: "0193f1c4-0000-7000-8000-000000000001",
  name: "Pixel 8",
  status: "Trusted",
  trustedAt: "2026-11-01T10:00:00Z",
  lastSeenAt: "2026-12-02T11:00:00Z",
  coolingOffUntil: null,
  simChangedAt: null,
  revokedAt: null,
  reportedAt: null,
  ...overrides,
});

describe("Customer 360", () => {
  it("tells how a search text will be read", () => {
    expect(queryKind("0300 1234567")).toBe("phone");
    expect(queryKind("+923001234567")).toBe("phone");
    expect(queryKind("35202-1234567-1")).toBe("cnic");
    expect(queryKind("3520212345671")).toBe("cnic");
    expect(queryKind("0193f1c4-9a2b-7c3d-8e4f-0123456789ab")).toBe("id");
    expect(queryKind("Ayesha")).toBe("name");
    expect(queryKind("عائشہ خان")).toBe("name");
    expect(queryKind("ab")).toBeNull();
    expect(queryKind("12345")).toBeNull();
  });

  it("says how a phone stands, worst first", () => {
    expect(deviceState(device(), now)).toEqual({ label: "Trusted", tone: "good" });
    expect(deviceState(device({ coolingOffUntil: "2026-12-03T00:00:00Z" }), now).label).toBe("New phone");
    expect(deviceState(device({ coolingOffUntil: "2026-12-01T00:00:00Z" }), now).label).toBe("Trusted");
    expect(deviceState(device({ coolingOffUntil: "2026-12-03T00:00:00Z", simChangedAt: "2026-12-02T08:00:00Z" }), now).label).toBe("SIM changed");
    expect(deviceState(device({ simChangedAt: "2026-11-20T08:00:00Z" }), now).label).toBe("Trusted");
    expect(deviceState(device({ status: "Revoked", revokedAt: "2026-12-02T09:00:00Z" }), now).label).toBe("Removed");
    expect(deviceState(device({ status: "Revoked", revokedAt: "2026-12-02T09:00:00Z", reportedAt: "2026-12-02T09:00:00Z" }), now).tone).toBe("bad");
  });

  it("works out how much of a limit is used", () => {
    const money = (paisa: number) => ({ minorUnits: paisa, currency: "PKR" }) as never;
    expect(usedPercent({ used: money(2_500_000), limit: money(10_000_000) })).toBe(25);
    expect(usedPercent({ used: money(12_000_000), limit: money(10_000_000) })).toBe(100);
    expect(usedPercent({ used: money(0), limit: money(0) })).toBe(0);
  });
});

describe("invariant history", () => {
  it("names checks and triggers in a few words", () => {
    expect(invariantLabel("debits_equal_credits")).toBe("Debits = credits");
    expect(invariantLabel("something_new", "A new check.")).toBe("A new check.");
    expect(invariantLabel("something_new")).toBe("something_new");
    expect(triggerNames["on-demand"]).toBe("Staff check");
  });
});
