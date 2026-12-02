"use client";

import { useEffect, useState } from "react";

/** The time, updated every `intervalMs`, for "how long ago" and running clocks without reading the clock in render. */
export function useNow(intervalMs = 1_000): number {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), intervalMs);
    return () => clearInterval(timer);
  }, [intervalMs]);
  return now;
}
