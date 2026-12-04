// A reference is a lowercase type tag, an underscore, and a UUIDv7's 32 hex digits in any casing. On a named ledger the
// server hands out an address: the reference, `@`, and the ledger's name, as in job_0195c3e8a4f17d2e9b6a51c072c9e1a4@eu.
// Stored text, an event's details, an actor, a checkpoint's name, holds the bare reference.
const REF = /^(job|wrk|alr)_([0-9a-fA-F]{32})(?:@([a-z](?:[a-z0-9-]{0,14}[a-z0-9])?))?$/;

export type RefKind = 'job' | 'wrk' | 'alr';

export interface ParsedRef {
  kind: RefKind;
  hex: string;
  /** The ledger an address names; null for a bare reference. */
  ledger: string | null;
}

export function parseRef(value: string): ParsedRef | null {
  const match = REF.exec(value);
  return match ? { kind: match[1] as RefKind, hex: match[2], ledger: match[3] ?? null } : null;
}

/** The reference without its ledger's name, its digits lowercase as the server writes them; any other value as it is. */
export function bareRef(value: string): string {
  const ref = parseRef(value);
  return ref ? `${ref.kind}_${ref.hex.toLowerCase()}` : value;
}

/** Whether two values name one thing, an address and the bare reference read from stored text alike; never two addresses on different ledgers. */
export function sameRef(a: string | null | undefined, b: string | null | undefined): boolean {
  if (a == null || b == null || bareRef(a) !== bareRef(b)) return false;
  const [onA, onB] = [parseRef(a)?.ledger, parseRef(b)?.ledger];
  return !onA || !onB || onA === onB;
}

/** The compact label: the type, an ellipsis, and the last eight hex digits, as in job…72c9e1a4; any other value as it is. */
export function compactRef(value: string): string {
  const ref = parseRef(value);
  return ref ? ref.kind + '…' + ref.hex.slice(24) : value;
}
