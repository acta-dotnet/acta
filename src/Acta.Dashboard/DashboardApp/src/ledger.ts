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

// The list a page leaves for the one loaded in its place on another ledger. That page draws its sidebar from it in its
// first frame, where it would draw none until the host had listed its ledgers, and it reads the list again as every
// page does. It is this tab's alone, is read once, and is too old to use seconds later: a load that never came, since
// the reader went elsewhere first, leaves nothing for a later page.
const KEPT_KEY = 'acta-ledgers-v1';
const KEPT_FOR_MS = 10_000;

/** Keeps the host's list for the page about to load in this one's place. */
export function keepLedgers(): void {
  try {
    sessionStorage.setItem(KEPT_KEY, JSON.stringify({ at: Date.now(), items: listed }));
  } catch {
    // A browser that refuses the storage costs the next page its first frame, nothing else.
  }
}

/** The list the page before this one kept, or null where it kept none. Gone once read. */
export function takeKeptLedgers(): LedgerItem[] | null {
  try {
    const text = sessionStorage.getItem(KEPT_KEY);
    sessionStorage.removeItem(KEPT_KEY);
    const kept = text === null ? null : (JSON.parse(text) as { at?: unknown; items?: unknown } | null);
    if (typeof kept?.at !== 'number' || Math.abs(Date.now() - kept.at) > KEPT_FOR_MS) return null;
    const items = kept.items;
    const isItem = (item: unknown) =>
      typeof item === 'object' && item !== null
      && ((item as LedgerItem).ledgerName === null || typeof (item as LedgerItem).ledgerName === 'string')
      && typeof (item as LedgerItem).isHome === 'boolean';
    return Array.isArray(items) && items.every(isItem) ? (items as LedgerItem[]) : null;
  } catch {
    return null;
  }
}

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
