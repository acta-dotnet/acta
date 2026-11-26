// A reference is a lowercase type tag, an underscore, and a UUIDv7's 32 hex digits in any casing. On a named ledger the
// server hands out an address: the reference, `@`, and the ledger's name, as in job_0195c3e8a4f17d2e9b6a51c072c9e1a4@eu.
// Stored text, an event's details, an actor, a checkpoint's name, holds the bare reference.
const REF = /^((job|wrk|alr)_([0-9a-fA-F]{32}))(?:@([a-z][a-z0-9]{0,7}))?$/;

export type RefKind = 'job' | 'wrk' | 'alr';

export interface ParsedRef {
  kind: RefKind;
  hex: string;
  /** The ledger's name an address carries; null for a bare reference. */
  ledger: string | null;
}

export function parseRef(value: string): ParsedRef | null {
  const match = REF.exec(value);
  return match ? { kind: match[2] as RefKind, hex: match[3], ledger: match[4] ?? null } : null;
}

/** The reference without its ledger's name; any other value as it is. */
export function bareRef(value: string): string {
  return REF.exec(value)?.[1] ?? value;
}

/** Whether two values name one thing, an address and the bare reference read from stored text alike. */
export function sameRef(a: string | null | undefined, b: string | null | undefined): boolean {
  return a != null && b != null && bareRef(a) === bareRef(b);
}

/** The compact label: the type, an ellipsis, and the last eight hex digits, as in job…72c9e1a4; any other value as it is. */
export function compactRef(value: string): string {
  const ref = parseRef(value);
  return ref ? ref.kind + '…' + ref.hex.slice(24) : value;
}
