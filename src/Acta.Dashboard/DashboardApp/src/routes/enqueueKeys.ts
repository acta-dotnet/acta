// The dashboard's copy of the key rules the enqueue path enforces (KeySyntax and IdempotencyKey in Acta): a key is
// any text, trimmed and kept exact, without a control character or half of a surrogate pair, is at most 128 UTF-16 code units (a string's
// length here as in .NET) as an idempotency or concurrency key and 64 as a correlation key, and an idempotency key never
// starts with the reserved `sys.` prefix. The form
// checks before it sends, in the server's words, so a pasted key is never cut or quietly dropped; the server stays
// authoritative on what it stores. Pure functions, so node --test runs them.

export type KeyKind = 'idempotency' | 'correlation' | 'concurrency';

export const KEY_LIMITS: Record<KeyKind, number> = { idempotency: 128, correlation: 64, concurrency: 128 };

export interface KeyCheck {
  /** The key as the server would store it, or null when the field is empty or its text is not a key. */
  value: string | null;
  error: string | null;
}

const CONTROL_OR_HALF_PAIR = /[\0-\x1f\x7f-\x9f]|[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/;

export function checkKey(raw: string, kind: KeyKind): KeyCheck {
  if (raw === '') return { value: null, error: null };
  const trimmed = raw.trim();
  if (trimmed === '') return { value: null, error: 'A key needs at least one character; clear the field to leave it out.' };
  const limit = KEY_LIMITS[kind];
  if (trimmed.length > limit) return { value: null, error: `Key length ${trimmed.length} exceeds the ${limit}-char limit.` };
  if (CONTROL_OR_HALF_PAIR.test(trimmed)) {
    return { value: null, error: 'A key holds no control character, such as a tab or a line break, and no half of a surrogate pair.' };
  }
  if (kind === 'idempotency' && trimmed.toLowerCase().startsWith('sys.')) {
    return { value: null, error: "The prefix 'sys.' is reserved for the system jobs' keys." };
  }
  return { value: trimmed, error: null };
}

export function keyHint(kind: KeyKind): string {
  return `Any text up to ${KEY_LIMITS[kind]} characters; case and inner spaces count.`;
}
