import { ApiError } from '../api.ts';

/** The sentence of the API's refusal of a ref addressed to another ledger, a 400 it answers the same way every time; null for any other error. */
export function ledgerMismatch(error: unknown): string | null {
  return error instanceof ApiError && error.reasonCode === 'ledger-mismatch' ? error.detail : null;
}
