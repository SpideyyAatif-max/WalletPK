"use client";

import { Activity, ArrowLeft, FileText, FlaskConical, Gauge, Loader2, LogOut, ShieldAlert, Users, Zap } from "lucide-react";
import Link from "next/link";
import { usePathname, useRouter } from "next/navigation";
import { useEffect, type ReactNode } from "react";
import { Brand } from "@/components/brand";
import { Card } from "@/components/ui/card";
import { devToolsEnabled } from "@/lib/config";
import { formatLocal } from "@/lib/phone";
import { isAdmin, isStaff, roleNames } from "@/lib/roles";
import { useSession } from "@/lib/session";
import { cn } from "@/lib/utils";

const sections = [
  { href: "/sim", label: "Control Center", icon: Gauge },
  { href: "/sim/traffic", label: "Users and traffic", icon: Users },
  { href: "/sim/chaos", label: "Chaos", icon: Zap },
  { href: "/sim/scenarios", label: "Scenarios", icon: FlaskConical },
  { href: "/sim/runs", label: "Run reports", icon: FileText },
];

/**
 * The Simulation Control Center (M14.D): drive WalletPK with virtual users, break its providers and
 * infrastructure on purpose, run the scenarios and watch it cope. All staff may watch; only admins drive, and
 * the Simulation service enforces the same. The platform must run in Development.
 */
export default function SimLayout({ children }: { children: ReactNode }) {
  const session = useSession();
  const router = useRouter();
  const pathname = usePathname();

  useEffect(() => {
    if (session.status === "signedOut") router.replace(`/login?next=${encodeURIComponent(pathname)}`);
  }, [session.status, router, pathname]);

  if (session.status !== "signedIn") {
    return (
      <div className="grid min-h-dvh place-items-center">
        <Loader2 className="h-6 w-6 animate-spin text-brand-600" aria-label="Loading" />
      </div>
    );
  }

  const user = session.user;
  if (!isStaff(user)) {
    return (
      <div className="mx-auto grid min-h-dvh max-w-md place-items-center px-5">
        <Card className="space-y-3 text-center">
          <ShieldAlert className="mx-auto h-10 w-10 text-amber-600" aria-hidden />
          <h1 className="text-lg font-semibold">Staff only</h1>
          <p className="text-sm text-ink-600">The Simulation Control Center is for WalletPK staff.</p>
          {devToolsEnabled && <p className="text-sm text-ink-500">Development: give yourself the admin role under Account &amp; limits.</p>}
          <Link href="/wallet" className="inline-block text-sm font-medium text-brand-700 hover:underline">
            Back to your wallet
          </Link>
        </Card>
      </div>
    );
  }

  const role = user.roles.map((name) => roleNames[name] ?? name).join(", ");

  return (
    <div className="flex min-h-dvh bg-ink-50">
      <aside className="sticky top-0 flex h-dvh w-60 shrink-0 flex-col border-r border-ink-100 bg-white px-3 py-5">
        <div className="px-2">
          <Brand />
          <p className="mt-1 text-xs font-semibold tracking-wide text-ink-500 uppercase">Simulation</p>
        </div>
        <nav className="mt-6 flex-1 space-y-1" aria-label="Simulation">
          {sections.map(({ href, label, icon: Icon }) => {
            const active = href === "/sim" ? pathname === href : pathname.startsWith(href);
            return (
              <Link
                key={href}
                href={href}
                aria-current={active ? "page" : undefined}
                className={cn("flex items-center gap-2.5 rounded-lg px-3 py-2 text-sm font-medium", active ? "bg-brand-50 text-brand-800" : "text-ink-700 hover:bg-ink-50")}
              >
                <Icon className="h-4 w-4" aria-hidden />
                {label}
              </Link>
            );
          })}
          <Link href="/ops" className="mt-4 flex items-center gap-2.5 rounded-lg px-3 py-2 text-sm font-medium text-ink-700 hover:bg-ink-50">
            <Activity className="h-4 w-4" aria-hidden />
            Operations portal
          </Link>
        </nav>
        <div className="space-y-2 border-t border-ink-100 px-2 pt-4 text-xs text-ink-500">
          <p>
            {user.phoneNumber ? formatLocal(user.phoneNumber) : "Staff"} · {role}
          </p>
          {!isAdmin(user) && <p className="text-amber-700">Watching only (admins drive)</p>}
          <div className="flex items-center justify-between">
            <Link href="/wallet" className="inline-flex items-center gap-1 font-medium text-brand-700 hover:underline">
              <ArrowLeft className="h-3.5 w-3.5" aria-hidden /> Wallet
            </Link>
            <button onClick={() => void session.logout()} className="inline-flex items-center gap-1 hover:text-ink-800">
              <LogOut className="h-3.5 w-3.5" aria-hidden /> Log out
            </button>
          </div>
        </div>
      </aside>
      <main className="min-w-0 flex-1 p-6">{children}</main>
    </div>
  );
}
