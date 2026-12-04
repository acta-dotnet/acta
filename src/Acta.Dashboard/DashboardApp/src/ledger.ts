// The ledgers a host lists, and the one this page is on. A page is on one ledger for its whole life: every request it
// sends names that ledger, and an address that names another loads the page again (App.svelte). So nothing a page
// holds, an answer in its cache, a form left open, a request on its way, reaches a ledger it was not made for.
import { parseRef } from './lib/refs.ts';

export interface LedgerItem {
  /** Null on a host whose one ledger has no name. */
  ledgerName: string | null;
  isHome: boolean;
}

let listed: LedgerItem[] = [];
let page: string | null = null;

/** Takes the host's list and puts the page on the ledger its address names, or on the first listed, the host's own. */
export function openLedgers(items: LedgerItem[], named: string | null): void {
  listed = items;
  page = isListed(named) ? named : (items[0]?.ledgerName ?? null);
}

export const ledgers = (): LedgerItem[] => listed;

export const isListed = (name: string | null): boolean => name !== null && listed.some((item) => item.ledgerName === name);

/** The ledger this page's requests name. Null where the host's one ledger has no name: such a request names none. */
export const pageLedger = (): string | null => page;

/** Whether the host lists more than one ledger. Only then does an address carry a ledger's name. */
export const isFleet = (): boolean => listed.length > 1;

/** The ledger a link opens on: the one an addressed ref names where the host lists it, else the page's. */
export function linkLedger(ref?: string): string | undefined {
  if (!isFleet()) return undefined;
  const named = ref ? (parseRef(ref)?.ledger ?? null) : null;
  return (isListed(named) ? named : page) ?? undefined;
}
