import type { Capabilities } from '../api.ts';
import type { LedgerItem } from '../ledger.ts';
import { ledgerFault, type LedgerFault } from './ledgerFault.ts';

// A ledger of the host's list as the Ledger Selector draws it: its name from the list, and the rest from what the
// ledger last said of itself. A ledger that has not been asked yet is `unknown`, and reads as its name alone.
export interface LedgerRow {
  name: string;
  isHome: boolean;
  displayName: string | null;
  provider: string | null;
  fault: LedgerFault | null;
  state: 'ok' | 'unknown' | LedgerFault['kind'];
}

/** What a ledger answered when asked who it is, or the error that came in place of an answer. */
export interface LedgerAnswer {
  capabilities?: Capabilities;
  error?: unknown;
}

export function ledgerRow(item: LedgerItem, answer: LedgerAnswer | undefined): LedgerRow {
  const fault = answer?.error === undefined ? null : ledgerFault(answer.error);
  const capabilities = fault ? undefined : answer?.capabilities;
  return {
    name: item.ledgerName ?? '',
    isHome: item.isHome,
    displayName: capabilities?.ledger?.displayName ?? null,
    provider: capabilities?.provider ?? null,
    fault,
    state: fault ? fault.kind : capabilities ? 'ok' : 'unknown'
  };
}

/** Whether a ledger needs a look before it can be worked with. A sign-in it does not accept is no trouble of its own. */
export const needsAttention = (row: LedgerRow): boolean => row.fault !== null && row.fault.kind !== 'unauthorized';

/** The rows with the ledgers that need attention first, each part in the host's own order. */
export function troubleFirst(rows: LedgerRow[]): LedgerRow[] {
  return [...rows.filter(needsAttention), ...rows.filter((row) => !needsAttention(row))];
}

/** A gate that lets at most `limit` of the runs handed to it be under way at once; the rest wait their turn, in order. */
export function bounded(limit: number): (run: () => Promise<void>) => Promise<void> {
  let free = limit;
  const waiting: (() => void)[] = [];
  return async (run) => {
    if (free > 0) free--;
    else await new Promise<void>((turn) => waiting.push(turn));
    try {
      await run();
    } finally {
      const next = waiting.shift();
      if (next) next();
      else free++;
    }
  };
}
