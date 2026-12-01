import { describe, expect, it } from "vitest";
import { dayKey, formatDay } from "./dates";
import { deviceName } from "./device";
import { readClaims } from "./jwt";
import { reportable } from "./identity";
import { needsStepUp, orderMethods } from "./wallet-api";

describe("readClaims", () => {
  const encode = (value: object) => Buffer.from(JSON.stringify(value)).toString("base64url");

  it("reads the claims the app shows", () => {
    const token = `${encode({ alg: "none" })}.${encode({ sub: "u1", phone_number: "+923001234567", role: ["customer"], kyc_tier: "L1", exp: 1_800_000_000 })}.sig`;
    expect(readClaims(token)).toEqual({
      sub: "u1",
      phoneNumber: "+923001234567",
      kycTier: "L1",
      roles: ["customer"],
      deviceId: null,
      expiresAt: 1_800_000_000_000,
    });
  });

  it("returns null for garbage", () => {
    expect(readClaims("not-a-token")).toBeNull();
    expect(readClaims("a.%%%.c")).toBeNull();
  });
});

describe("dates in Pakistan time", () => {
  it("groups by the Pakistani calendar day", () => {
    // 20:30 UTC is 01:30 the next day in Karachi (UTC+5).
    expect(dayKey("2026-11-14T20:30:00Z")).toBe("2026-11-15");
    expect(formatDay("2026-11-14T20:30:00Z", new Date("2026-11-15T08:00:00Z"))).toBe("Today");
    expect(formatDay("2026-11-14T08:00:00Z", new Date("2026-11-15T08:00:00Z"))).toBe("Yesterday");
  });
});

describe("deviceName", () => {
  it("names common browsers", () => {
    expect(deviceName("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0 Safari/537.36")).toBe("Chrome on Windows");
    expect(deviceName("Mozilla/5.0 (Windows NT 10.0) AppleWebKit/537.36 Chrome/142.0 Safari/537.36 Edg/142.0")).toBe("Edge on Windows");
    expect(deviceName("Mozilla/5.0 (Linux; Android 15) Gecko/20100101 Firefox/145.0")).toBe("Firefox on Android");
  });
});

describe("needsStepUp", () => {
  it("is true only for the fraud engine's step-up code", () => {
    expect(needsStepUp("fraud.step_up_required")).toBe(true);
    expect(needsStepUp("fraud.review")).toBe(false);
    expect(needsStepUp(null)).toBe(false);
    expect(needsStepUp(undefined)).toBe(false);
  });
});

describe("orderMethods", () => {
  it("offers a texted code first where allowed, then the other phone, then the camera", () => {
    expect(orderMethods(["device", "face", "sms"])).toEqual(["sms", "device", "face"]);
    expect(orderMethods(["face", "device"])).toEqual(["device", "face"]);
    expect(orderMethods([])).toEqual([]);
  });
});

describe("reportable", () => {
  const now = Date.parse("2026-12-02T10:00:00Z");
  const phone = (id: string, isCurrent: boolean, coolingOffUntil: string | null, status: "Trusted" | "Revoked" = "Trusted") =>
    ({ deviceId: id, name: id, status, isCurrent, trustedAt: "2026-11-01T00:00:00Z", lastSeenAt: "2026-12-02T09:00:00Z", coolingOffUntil });

  it("lets an established phone report another trusted phone, never itself", () => {
    const old = phone("old", true, null);
    expect(reportable(phone("new", false, "2026-12-03T00:00:00Z"), old, now)).toBe(true);
    expect(reportable(old, old, now)).toBe(false);
    expect(reportable(phone("gone", false, null, "Revoked"), old, now)).toBe(false);
  });

  it("does not offer it on a phone still in its cooling-off (the one a fraudster would hold)", () => {
    const fresh = phone("new", true, "2026-12-03T00:00:00Z");
    expect(reportable(phone("old", false, null), fresh, now)).toBe(false);
  });
});

