import { mapViewBox, pakistanOutline, project } from "@/lib/pakistan-map";
import { arcPath, cityTotals, compactRupees, flowArcs, type CityActivity, type CityFlow } from "@/lib/simulation";
import { cn } from "@/lib/utils";

/** Labels that would collide with a neighbour go on the other side. */
const labelLeft = new Set(["Rawalpindi", "Hyderabad", "Faisalabad", "Quetta"]);
const labelBelow = new Set(["Islamabad"]);

/**
 * Pakistan with the virtual users' cities and the money moving between them (M14.D4): a city's dot grows with
 * the users living there (a red ring when some are frozen), each arc's width with the amount, and dashes run in
 * the direction the money goes. Amounts are for the window the flows cover (the last 10 seconds when live).
 */
export function MoneyMap({ cities, flows, className, caption }: { cities: CityActivity[]; flows: CityFlow[] | null | undefined; className?: string; caption?: string }) {
  const places = new Map(cities.map((city) => [city.name, { ...city, ...project(city.latitude, city.longitude) }]));
  const arcs = flowArcs(flows, (name) => places.has(name));
  const totals = cityTotals(flows);
  const mostUsers = Math.max(...cities.map((city) => city.users), 1);

  return (
    <figure className={cn("relative", className)}>
      <svg viewBox={`0 0 ${mapViewBox.width} ${mapViewBox.height}`} className="h-auto w-full" role="img" aria-label="Money moving between Pakistan's cities">
        <path d={pakistanOutline} className="fill-brand-50 stroke-brand-200" strokeWidth={1.5} strokeLinejoin="round" />

        {arcs.map((arc) => {
          const from = places.get(arc.from)!;
          const to = places.get(arc.to)!;
          const d = arcPath(from, to);
          const title = `${arc.from === arc.to ? `Within ${arc.from}` : `${arc.from} → ${arc.to}`}: ${arc.count.toLocaleString("en-PK")} payment${arc.count === 1 ? "" : "s"}, ${compactRupees(arc.amountPaisa)}`;
          return (
            <g key={`${arc.from}>${arc.to}`}>
              <path d={d} fill="none" className="stroke-brand-500" strokeWidth={arc.width} strokeOpacity={arc.opacity * 0.45} strokeLinecap="round">
                <title>{title}</title>
              </path>
              <path d={d} fill="none" className="flow-dash stroke-brand-800" strokeWidth={Math.max(arc.width * 0.45, 1)} strokeOpacity={arc.opacity} strokeLinecap="round" />
            </g>
          );
        })}

        {[...places.values()].map((city) => {
          const radius = 4 + Math.sqrt(city.users / mostUsers) * 12;
          const moving = totals.get(city.name);
          const left = labelLeft.has(city.name);
          const below = labelBelow.has(city.name);
          return (
            <g key={city.name}>
              <title>
                {`${city.name}: ${city.users.toLocaleString("en-PK")} virtual users${city.frozen > 0 ? `, ${city.frozen} frozen` : ""}` +
                  (moving ? `. Out ${compactRupees(moving.out)}, in ${compactRupees(moving.in)}` : "")}
              </title>
              <circle cx={city.x} cy={city.y} r={radius} className={cn(city.users > 0 ? "fill-brand-600/80" : "fill-ink-300/70", "stroke-white")} strokeWidth={1.5} />
              {city.frozen > 0 && <circle cx={city.x} cy={city.y} r={radius + 3} className="fill-none stroke-red-500" strokeWidth={2} />}
              <text
                x={left ? city.x - radius - 5 : city.x + radius + 5}
                y={below ? city.y + radius + 12 : city.y + 4}
                textAnchor={left ? "end" : "start"}
                className="fill-ink-700 text-[13px] font-medium"
                style={{ paintOrder: "stroke" }}
                stroke="white"
                strokeWidth={3}
              >
                {city.name}
              </text>
            </g>
          );
        })}
      </svg>
      {caption && <figcaption className="mt-1 text-xs text-ink-500">{caption}</figcaption>}
    </figure>
  );
}

/** The largest flows, as a list beside the map. */
export function TopFlows({ flows, limit = 6, empty }: { flows: CityFlow[] | null | undefined; limit?: number; empty: string }) {
  const shown = (flows ?? []).slice(0, limit);
  const total = (flows ?? []).reduce((sum, flow) => sum + flow.amountPaisa, 0);
  if (shown.length === 0) return <p className="text-sm text-ink-500">{empty}</p>;
  return (
    <ol className="space-y-2">
      {shown.map((flow) => (
        <li key={`${flow.from}>${flow.to}`} className="text-sm">
          <div className="flex items-baseline justify-between gap-2">
            <span className="truncate font-medium">{flow.from === flow.to ? `Within ${flow.from}` : `${flow.from} → ${flow.to}`}</span>
            <span className="tabular shrink-0 text-ink-600">{compactRupees(flow.amountPaisa)}</span>
          </div>
          <div className="mt-1 h-1.5 rounded-full bg-ink-100">
            <div className="h-1.5 rounded-full bg-brand-500" style={{ width: `${Math.max((flow.amountPaisa / Math.max(total, 1)) * 100, 2)}%` }} />
          </div>
        </li>
      ))}
    </ol>
  );
}
