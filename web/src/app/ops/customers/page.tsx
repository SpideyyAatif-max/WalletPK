"use client";

import { useQuery } from "@tanstack/react-query";
import { Search } from "lucide-react";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { Suspense, useEffect, useState, type FormEvent } from "react";
import { PageHeader, Table, When } from "@/components/ops/ui";
import { Button } from "@/components/ui/button";
import { Alert } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { customerApi, customerKeys, queryKind } from "@/lib/customers";
import { formatLocal } from "@/lib/phone";
import { cn } from "@/lib/utils";

const kindHints = {
  phone: "Searching by mobile number",
  cnic: "Searching by CNIC (it is matched without being decrypted)",
  id: "Searching by user ID",
  name: "Searching by the name on the CNIC",
};

/** Customer 360 (M14.C5): find a customer by mobile number, CNIC, name or user ID. */
export default function CustomersPage() {
  return (
    <Suspense>
      <CustomerSearch />
    </Suspense>
  );
}

function CustomerSearch() {
  const router = useRouter();
  const params = useSearchParams();
  const asked = params.get("q") ?? "";
  const [text, setText] = useState(asked);
  const kind = queryKind(text);
  const results = useQuery({ queryKey: customerKeys.search(asked), queryFn: () => customerApi.search(asked), enabled: asked.length > 0 });

  const submit = (event: FormEvent) => {
    event.preventDefault();
    if (!kind) return;
    router.replace(`/ops/customers?q=${encodeURIComponent(text.trim())}`);
  };

  // One match by number, CNIC or ID: open it straight away.
  const single = results.data?.length === 1 && results.data[0]?.matchedBy !== "name" ? results.data[0] : undefined;
  const openId = single?.userId;
  useEffect(() => {
    if (openId) router.replace(`/ops/customers/${openId}`);
  }, [openId, router]);

  return (
    <div className="space-y-5">
      <PageHeader
        title="Customers"
        description="Everything about one customer in one place: profile and phones, wallets and limits, payments, fraud and what they were told. Every search and every customer opened is logged with your name."
      />
      <form onSubmit={submit} className="flex max-w-2xl flex-col gap-1">
        <div className="flex gap-2">
          <Input
            autoFocus
            value={text}
            onChange={(event) => setText(event.target.value)}
            placeholder="0300 1234567, 35202-1234567-1, Ayesha Khan or a user ID"
            aria-label="Search customers"
          />
          <Button type="submit" disabled={!kind} loading={results.isFetching}>
            <Search className="h-4 w-4" aria-hidden /> Search
          </Button>
        </div>
        <p className={cn("text-xs", kind ? "text-ink-500" : "text-ink-400")}>{kind ? kindHints[kind] : "A mobile number, a 13-digit CNIC, a user ID, or at least 3 letters of a name."}</p>
      </form>

      {results.error && <Alert>{results.error.message}</Alert>}
      {asked && results.data && !single && (
        <Table head={["Customer", "Mobile", "KYC", "Status", "Role", "Joined", "Found by"]} empty={results.data.length === 0 && `Nobody matches “${asked}”.`}>
          {results.data.map((match) => (
            <tr key={match.userId} className="hover:bg-ink-50">
              <td className="px-4 py-2.5">
                <Link href={`/ops/customers/${match.userId}`} className="font-medium text-brand-700 hover:underline">
                  {match.fullName ?? "No verified name"}
                </Link>
              </td>
              <td className="tabular px-4 py-2.5">{formatLocal(match.phoneNumber)}</td>
              <td className="px-4 py-2.5">{match.kycTier}</td>
              <td className={cn("px-4 py-2.5", match.status !== "Active" && "font-semibold text-red-700")}>{match.status}</td>
              <td className="px-4 py-2.5">{match.role}</td>
              <td className="px-4 py-2.5 text-ink-600">
                <When at={match.createdAt} />
              </td>
              <td className="px-4 py-2.5 text-ink-500">{match.matchedBy}</td>
            </tr>
          ))}
        </Table>
      )}
    </div>
  );
}
