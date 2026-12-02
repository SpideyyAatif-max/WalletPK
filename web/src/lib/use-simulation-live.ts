"use client";

import { HubConnectionBuilder, LogLevel, type HubConnection } from "@microsoft/signalr";
import { useEffect, useRef, useState } from "react";
import { publicApiUrl } from "./config";
import { useSession } from "./session";
import { addLivePoint, type LivePoint, type SimulationMetrics } from "./simulation";
import type { LiveState } from "./use-wallet-hub";

/**
 * The simulator's figures as they happen (M14.D): sim.metrics, forwarded by Notifications to /hubs/ops as
 * "Simulation" every second while traffic or a scenario runs, and nothing while it is idle. `latest` is the
 * last second received; `series` the last two minutes, for the charts.
 */
export function useSimulationLive(): { state: LiveState; latest: SimulationMetrics | null; series: LivePoint[] } {
  const { status, getAccessToken } = useSession();
  const [state, setState] = useState<LiveState>("connecting");
  const [live, setLive] = useState<{ latest: SimulationMetrics | null; series: LivePoint[] }>({ latest: null, series: [] });
  const previous = useRef<SimulationMetrics | null>(null);

  useEffect(() => {
    if (status !== "signedIn") return;
    const connection: HubConnection = new HubConnectionBuilder()
      .withUrl(`${publicApiUrl}/hubs/ops`, { accessTokenFactory: async () => (await getAccessToken()) ?? "" })
      .withAutomaticReconnect([0, 2_000, 5_000, 10_000, 20_000, 30_000])
      .configureLogging(LogLevel.Warning)
      .build();

    connection.on("Simulation", (metrics: SimulationMetrics) => {
      const before = previous.current;
      previous.current = metrics;
      setLive((current) => ({ latest: metrics, series: addLivePoint(current.series, before, metrics) }));
    });
    connection.onreconnecting(() => setState("reconnecting"));
    connection.onreconnected(() => setState("live"));
    connection.onclose(() => setState("offline"));

    let stopped = false;
    connection
      .start()
      .then(() => {
        if (!stopped) setState("live");
      })
      .catch(() => {
        if (!stopped) setState("offline");
      });

    return () => {
      stopped = true;
      void connection.stop();
    };
  }, [status, getAccessToken]);

  return { state, ...live };
}
