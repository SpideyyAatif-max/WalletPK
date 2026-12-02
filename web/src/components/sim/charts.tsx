import type { LivePoint } from "@/lib/simulation";
import { cn } from "@/lib/utils";

const width = 640;

/** A rounded-up top for the y axis: 1, 2, 2.5 or 5 times a power of ten. */
export function niceTop(value: number): number {
  if (!(value > 0)) return 1;
  const magnitude = 10 ** Math.floor(Math.log10(value));
  for (const step of [1, 2, 2.5, 5, 10]) if (value <= step * magnitude) return step * magnitude;
  return 10 * magnitude;
}

function Frame({ height, top, unit, children, label }: { height: number; top: number; unit: string; children: React.ReactNode; label: string }) {
  const plotTop = 8;
  const plotBottom = height - 6;
  const ticks = [0, 0.5, 1].map((share) => ({ value: top * share, y: plotBottom - (plotBottom - plotTop) * share }));
  return (
    <svg viewBox={`0 0 ${width} ${height}`} className="h-auto w-full" role="img" aria-label={label}>
      {ticks.map((tick) => (
        <g key={tick.value}>
          <line x1={40} x2={width} y1={tick.y} y2={tick.y} className="stroke-ink-100" strokeWidth={1} />
          <text x={34} y={tick.y + 3} textAnchor="end" className="fill-ink-400 text-[10px]">
            {tick.value >= 1000 ? `${tick.value / 1000}k` : Number(tick.value.toFixed(1))}
          </text>
        </g>
      ))}
      <text x={42} y={plotTop - 1} className="fill-ink-400 text-[10px]">
        {unit}
      </text>
      {children}
    </svg>
  );
}

function scale(points: number, height: number, top: number) {
  const plotTop = 8;
  const plotBottom = height - 6;
  return {
    x: (index: number) => 40 + ((width - 44) * index) / Math.max(points - 1, 1),
    y: (value: number) => plotBottom - (plotBottom - plotTop) * Math.min(Math.max(value / top, 0), 1),
    barWidth: Math.max(((width - 44) / Math.max(points, 1)) * 0.7, 1),
    bottom: plotBottom,
  };
}

const line = (values: number[], x: (index: number) => number, y: (value: number) => number) =>
  values.map((value, index) => `${index === 0 ? "M" : "L"}${x(index).toFixed(1)} ${y(value).toFixed(1)}`).join(" ");

/** Rate asked for (dashed), answered per second (green) and failures (red bars), second by second. */
export function RateChart({ series, height = 160, className }: { series: LivePoint[]; height?: number; className?: string }) {
  const top = niceTop(Math.max(...series.flatMap((point) => [point.targetTps, point.achievedTps, point.failedPerSecond]), 1));
  const { x, y, barWidth, bottom } = scale(series.length, height, top);
  return (
    <div className={cn("space-y-1", className)}>
      <Frame height={height} top={top} unit="per second" label="Requests per second">
        {series.map((point, index) =>
          point.failedPerSecond > 0 ? (
            <rect key={point.at} x={x(index) - barWidth / 2} y={y(point.failedPerSecond)} width={barWidth} height={bottom - y(point.failedPerSecond)} className="fill-red-400/70" />
          ) : null,
        )}
        {series.length > 1 && (
          <>
            <path d={line(series.map((point) => point.targetTps), x, y)} className="fill-none stroke-ink-400" strokeWidth={1.5} strokeDasharray="5 4" />
            <path d={line(series.map((point) => point.achievedTps), x, y)} className="fill-none stroke-brand-600" strokeWidth={2} strokeLinejoin="round" />
          </>
        )}
      </Frame>
      <Legend
        items={[
          { label: "Asked for", className: "border-t-2 border-dashed border-ink-400" },
          { label: "Answered", className: "border-t-2 border-brand-600" },
          { label: "Failed", className: "h-2.5 bg-red-400/70" },
        ]}
      />
    </div>
  );
}

/** p95 latency, second by second. */
export function LatencyChart({ series, height = 110, className }: { series: LivePoint[]; height?: number; className?: string }) {
  const top = niceTop(Math.max(...series.map((point) => point.p95Ms), 1));
  const { x, y } = scale(series.length, height, top);
  return (
    <div className={className}>
      <Frame height={height} top={top} unit="p95 ms" label="95th percentile latency">
        {series.length > 1 && <path d={line(series.map((point) => point.p95Ms), x, y)} className="fill-none stroke-sky-600" strokeWidth={2} strokeLinejoin="round" />}
      </Frame>
    </div>
  );
}

function Legend({ items }: { items: { label: string; className: string }[] }) {
  return (
    <ul className="flex flex-wrap gap-4 pl-10 text-xs text-ink-500">
      {items.map((item) => (
        <li key={item.label} className="flex items-center gap-1.5">
          <span className={cn("inline-block w-5", item.className)} aria-hidden />
          {item.label}
        </li>
      ))}
    </ul>
  );
}
