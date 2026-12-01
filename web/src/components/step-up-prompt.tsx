"use client";

import { useMutation, useQuery } from "@tanstack/react-query";
import { Loader2, MessageSquareText, ScanFace, ShieldCheck, Smartphone } from "lucide-react";
import { useEffect, useRef, useState, type FormEvent } from "react";
import { DevSmsPanel } from "@/components/dev-sms-panel";
import { FaceCheck } from "@/components/face-check";
import { Button } from "@/components/ui/button";
import { Alert, Card } from "@/components/ui/card";
import { Field, Input } from "@/components/ui/input";
import { formatDay, formatTime } from "@/lib/dates";
import { useSession } from "@/lib/session";
import { cn } from "@/lib/utils";
import { orderMethods, stepUpApi, type StepUpMethod } from "@/lib/wallet-api";

/** How long the confirmation takes to reach the fraud service (identity.events) before the payment is sent again. */
const SETTLE_MS = 1_200;

/** How often the new phone asks whether the old one has answered. */
const APPROVAL_POLL_MS = 2_000;

const labels: Record<StepUpMethod, { label: string; icon: typeof ShieldCheck }> = {
  sms: { label: "Text me a code", icon: MessageSquareText },
  device: { label: "My other phone", icon: Smartphone },
  face: { label: "My face", icon: ScanFace },
};

/**
 * Confirming a payment the fraud engine stepped up (M10.4, M10.F). Identity says which ways this phone may use:
 * a texted code, except on a new phone or after a SIM change, where the texts may be a fraudster's; there the
 * payment is approved on the customer's other phone or with a face check. Then the payment is sent again
 * (onConfirmed) or the user is told to.
 */
export function StepUpPrompt({ reason, onConfirmed, onCancel }: { reason: string | null; onConfirmed?: () => void; onCancel?: () => void }) {
  const methods = useQuery({ queryKey: ["identity", "step-up", "methods"], queryFn: stepUpApi.methods, staleTime: 0, gcTime: 0 });
  const [picked, setPicked] = useState<StepUpMethod | null>(null);
  const [confirmed, setConfirmed] = useState(false);

  const available = methods.data ? orderMethods(methods.data.methods) : [];
  const method = picked && available.includes(picked) ? picked : (available[0] ?? null);

  function done() {
    setConfirmed(true);
    if (onConfirmed) setTimeout(onConfirmed, SETTLE_MS);
  }

  if (confirmed) {
    return (
      <Card className="space-y-3 text-center">
        <ShieldCheck className="mx-auto h-12 w-12 text-brand-600" aria-hidden />
        <p className="font-semibold">Payment confirmed</p>
        <p className="text-sm text-ink-600">{onConfirmed ? "Sending it again…" : "Send the payment again within 5 minutes from this device."}</p>
      </Card>
    );
  }

  return (
    <Card className="space-y-4">
      <div className="flex items-start gap-3">
        <ShieldCheck className="mt-0.5 h-6 w-6 shrink-0 text-brand-600" aria-hidden />
        <div>
          <h2 className="font-semibold">Confirm this payment</h2>
          <p className="mt-1 text-sm text-ink-600">{reason ?? "This payment needs an extra check."} No money has left your wallet.</p>
          {methods.data?.reason === "new_phone" && (
            <p className="mt-1 text-sm text-ink-600">This phone is new on your account, so a texted code cannot confirm payments from it.</p>
          )}
          {methods.data?.reason === "sim_changed" && (
            <p className="mt-1 text-sm text-ink-600">Your SIM was changed recently, so a texted code cannot confirm payments.</p>
          )}
        </div>
      </div>

      {methods.isPending && <Loader2 className="mx-auto h-6 w-6 animate-spin text-brand-600" aria-label="Loading" />}
      {methods.error && <Alert>{methods.error.message}</Alert>}

      {available.length > 1 && (
        <div className="grid gap-2" style={{ gridTemplateColumns: `repeat(${available.length}, minmax(0, 1fr))` }} role="tablist" aria-label="How to confirm">
          {available.map((option) => {
            const { label, icon: Icon } = labels[option];
            return (
              <button
                key={option}
                type="button"
                role="tab"
                aria-selected={option === method}
                onClick={() => setPicked(option)}
                className={cn(
                  "flex flex-col items-center gap-1 rounded-xl border px-2 py-2.5 text-xs font-medium",
                  option === method ? "border-brand-600 bg-brand-50 text-brand-800" : "border-ink-200 text-ink-700 hover:bg-ink-50",
                )}
              >
                <Icon className="h-5 w-5" aria-hidden />
                {label}
              </button>
            );
          })}
        </div>
      )}

      {method === "sms" && <TextedCode key="sms" onConfirmed={done} />}
      {method === "device" && <OtherPhone key="device" onConfirmed={done} />}
      {method === "face" && <FaceStep key="face" onConfirmed={done} />}
      {methods.data && available.length === 0 && (
        <Alert tone="info">
          This phone cannot confirm payments yet.{" "}
          {methods.data.coolingOffUntil
            ? `Verify your CNIC in Account & limits to use a face check, or wait until ${formatDay(methods.data.coolingOffUntil)}, ${formatTime(methods.data.coolingOffUntil)}.`
            : "Verify your CNIC in Account & limits to use a face check."}
        </Alert>
      )}

      {onCancel && (
        <Button
          type="button"
          variant="outline"
          className="w-full"
          onClick={() => {
            // Best effort: the other phone stops asking; the question lapses by itself anyway.
            if (method === "device") void stepUpApi.withdraw().catch(() => undefined);
            onCancel();
          }}
        >
          Cancel
        </Button>
      )}
    </Card>
  );
}

/** The SMS step-up (M10.4): a code texted to the user's number. */
function TextedCode({ onConfirmed }: { onConfirmed: () => void }) {
  const { user } = useSession();
  const [code, setCode] = useState("");
  const asked = useRef(false);

  const start = useMutation({ mutationFn: stepUpApi.start });
  const verify = useMutation({ mutationFn: (value: string) => stepUpApi.verify(value), onSuccess: onConfirmed });

  // One code when this opens; "Send a new code" asks again.
  useEffect(() => {
    if (asked.current) return;
    asked.current = true;
    start.mutate();
  }, [start]);

  function submit(event: FormEvent) {
    event.preventDefault();
    const clean = code.replace(/\D/g, "");
    if (clean.length !== 6) return;
    verify.mutate(clean);
  }

  return (
    <form onSubmit={submit} className="space-y-3" noValidate>
      <p className="text-sm text-ink-600">We sent a 6-digit code to your phone.</p>
      <Field label="Code" htmlFor="step-up-code">
        <Input
          id="step-up-code"
          inputMode="numeric"
          autoComplete="one-time-code"
          maxLength={6}
          placeholder="123456"
          value={code}
          onChange={(event) => setCode(event.target.value)}
          className="tabular text-center text-lg tracking-widest"
          autoFocus
        />
      </Field>
      {start.error && <Alert>{start.error.message}</Alert>}
      {verify.error && <Alert>{verify.error.message}</Alert>}
      <div className="grid grid-cols-2 gap-3">
        <Button type="button" variant="outline" onClick={() => start.mutate()} disabled={start.isPending || verify.isPending}>
          Send a new code
        </Button>
        <Button type="submit" loading={verify.isPending} disabled={code.replace(/\D/g, "").length !== 6}>
          Confirm
        </Button>
      </div>
      {user?.phoneNumber && <DevSmsPanel phoneNumber={user.phoneNumber} onUseCode={setCode} />}
    </form>
  );
}

/** M10.F2: the user's other phone approves (or says "This wasn't me"). */
function OtherPhone({ onConfirmed }: { onConfirmed: () => void }) {
  const request = useMutation({ mutationFn: stepUpApi.requestApproval });
  const asked = useRef(false);
  const id = request.data?.id;
  const status = useQuery({
    queryKey: ["identity", "step-up", "approval", id],
    queryFn: () => stepUpApi.approval(id!),
    enabled: Boolean(id),
    refetchInterval: (query) => (query.state.data && query.state.data.status !== "Pending" ? false : APPROVAL_POLL_MS),
  });
  const answered = status.data?.status ?? request.data?.status;
  const confirmedOnce = useRef(false);

  useEffect(() => {
    if (asked.current) return;
    asked.current = true;
    request.mutate();
  }, [request]);

  useEffect(() => {
    if (answered === "Approved" && !confirmedOnce.current) {
      confirmedOnce.current = true;
      onConfirmed();
    }
  }, [answered, onConfirmed]);

  return (
    <div className="space-y-3 text-center">
      {request.isPending || answered === "Pending" ? (
        <>
          <Smartphone className="mx-auto h-10 w-10 text-brand-600" aria-hidden />
          <p className="font-medium">Approve it on your other phone</p>
          <p className="text-sm text-ink-600">Open WalletPK on the phone you usually use and tap Approve. We are waiting for it…</p>
          <Loader2 className="mx-auto h-5 w-5 animate-spin text-brand-600" aria-label="Waiting" />
        </>
      ) : null}
      {answered === "Denied" && <Alert>Your other phone refused this payment.</Alert>}
      {answered === "Reported" && <Alert>Your other phone reported this phone as not yours. It has been removed and the wallet frozen.</Alert>}
      {answered === "Expired" && <Alert tone="info">Nobody answered in time.</Alert>}
      {request.error && <Alert>{request.error.message}</Alert>}
      {(answered === "Expired" || answered === "Denied" || request.error) && (
        <Button type="button" variant="outline" className="w-full" onClick={() => request.mutate()} loading={request.isPending}>
          Ask again
        </Button>
      )}
    </div>
  );
}

/** M10.F3: a live selfie that NADRA matches with the user's CNIC. */
function FaceStep({ onConfirmed }: { onConfirmed: () => void }) {
  const face = useMutation({ mutationFn: stepUpApi.face, onSuccess: onConfirmed });
  return (
    <div className="space-y-3">
      <FaceCheck onFrames={(frames) => face.mutate(frames)} busy={face.isPending} />
      {face.error && <Alert>{face.error.message}</Alert>}
    </div>
  );
}
