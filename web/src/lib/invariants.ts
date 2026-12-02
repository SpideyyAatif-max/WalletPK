/** The Ledger's ten invariants in a few words each (their descriptions are full sentences). */
const labels: Record<string, string> = {
  debits_equal_credits: "Debits = credits",
  trial_balance_zero: "Trial balance is zero",
  journals_balanced: "Every journal balances",
  balances_match_entries: "Balances match the entries",
  last_balance_after_matches: "Running balances agree",
  entry_sequences_gapless: "No gaps in any wallet",
  held_matches_active_holds: "Holds add up",
  no_negative_balances: "No balance below zero",
  journals_audited: "Every journal audited",
  audit_chain_intact: "Audit chain unbroken",
};

/** A check's short name, falling back to its description or its code. */
export function invariantLabel(name: string, description?: string): string {
  return labels[name] ?? description ?? name;
}

/** Why a run happened (the Ledger's InvariantTriggers). */
export const triggerNames: Record<string, string> = {
  scheduled: "Schedule",
  "on-demand": "Staff check",
  simulation: "Simulation",
  report: "Daily report",
};
