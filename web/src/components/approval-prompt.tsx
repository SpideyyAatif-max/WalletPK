"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ShieldAlert } from "lucide-react";
import { useState } from "react";
import { Button } from "@/components/ui/button";
import { Alert } from "@/components/ui/card";
import { formatTime } from "@/lib/dates";
import { approvalsApi, type Approval } from "@/lib/wallet-api";

export const approvalKeys = { pending: ["identity", "approvals"] as const };

/** Requests also arrive as a live notification; this is the fallback when the push is missed. */
const POLL_MS = 10_000;

/**
 * M10.F2 on the customer's usual phone: a payment on one of their new phones waits for an answer here.
 * Identity only shows requests to a phone past its cooling-off, so a fraudster's new phone never sees this.
 * "This wasn't me" removes the new phone for good and freezes the wallet until support has spoken to them.
 */
export function ApprovalPrompt() {
  const queryClient = useQueryClient();
  const pending = useQuery({ queryKey: approvalKeys.pending, queryFn: approvalsApi.pending, refetchInterval: POLL_MS });
  const request = pending.data?.[0];
  if (!request) return null;
  return <Question key={request.id} request={request} onAnswered={() => void queryClient.invalidateQueries({ queryKey: approvalKeys.pending })} />;
}

function Question({ request, onAnswered }: { request: Approval; onAnswered: () => void }) {
  const [reporting, setReporting] = useState(false);
  const approve = useMutation({ mutationFn: () => approvalsApi.approve(request.id), onSuccess: onAnswered });
  const deny = useMutation({ mutationFn: (thisWasntMe: boolean) => approvalsApi.deny(request.id, thisWasntMe), onSuccess: onAnswered });
  const busy = approve.isPending || deny.isPending;

  return (
    <section role="alertdialog" aria-labelledby="approval-title" className="mb-4 space-y-3 rounded-2xl border border-amber-300 bg-amber-50 p-4">
      <div className="flex items-start gap-3">
        <ShieldAlert className="mt-0.5 h-6 w-6 shrink-0 text-amber-700" aria-hidden />
        <div>
          <h2 id="approval-title" className="font-semibold text-ink-900">
            Approve a payment from {request.deviceName}?
          </h2>
          <p className="mt-1 text-sm text-ink-700">
            Someone is making a payment from your wallet on {request.deviceName}, a phone added to your account recently. Approve it only if that is you.
            The question lapses at {formatTime(request.expiresAt)}.
          </p>
        </div>
      </div>
      {(approve.error ?? deny.error) && <Alert>{(approve.error ?? deny.error)!.message}</Alert>}
      {reporting ? (
        <div className="space-y-2">
          <p className="text-sm font-medium text-ink-800">We will remove {request.deviceName} from your account and freeze your wallet straight away. Call WalletPK support to unfreeze it.</p>
          <div className="grid grid-cols-2 gap-2">
            <Button type="button" variant="outline" onClick={() => setReporting(false)} disabled={busy}>
              Back
            </Button>
            <Button type="button" variant="danger" onClick={() => deny.mutate(true)} loading={deny.isPending}>
              Remove and freeze
            </Button>
          </div>
        </div>
      ) : (
        <div className="space-y-2">
          <div className="grid grid-cols-2 gap-2">
            <Button type="button" variant="outline" onClick={() => deny.mutate(false)} loading={deny.isPending && !reporting} disabled={busy}>
              Deny
            </Button>
            <Button type="button" onClick={() => approve.mutate()} loading={approve.isPending} disabled={busy}>
              Approve
            </Button>
          </div>
          <button type="button" onClick={() => setReporting(true)} className="w-full text-center text-sm font-semibold text-red-700 hover:underline" disabled={busy}>
            This wasn&apos;t me
          </button>
        </div>
      )}
    </section>
  );
}
