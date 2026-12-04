import { ApiError } from '../api.ts';

// Why a ledger the host lists gave no answer, as the host relayed or refused the request: the word for its state, the
// tone of that word, and the sentence that says what happened. A fault of one ledger is that ledger's alone.
export interface LedgerFault {
  kind: 'unreachable' | 'mismatch' | 'unauthorized' | 'error';
  word: string;
  tone: 'bad' | 'warn' | 'dim';
  reason: string;
}

export function ledgerFault(error: unknown): LedgerFault | null {
  if (error === null || error === undefined) return null;
  if (error instanceof ApiError) {
    if (error.reasonCode === 'ledger-unreachable') {
      return { kind: 'unreachable', word: 'Unreachable', tone: 'warn', reason: 'It did not answer. Its jobs are not affected by that; this host cannot show them.' };
    }
    if (error.reasonCode === 'ledger-mismatch') {
      return { kind: 'mismatch', word: 'Identity mismatch', tone: 'bad', reason: 'The URL configured for this ledger is answered by a ledger of another name.' };
    }
    if (error.status === 401 || error.status === 403) {
      return { kind: 'unauthorized', word: 'No access', tone: 'dim', reason: 'It did not accept this sign-in.' };
    }
  }
  return { kind: 'error', word: 'Error', tone: 'bad', reason: error instanceof Error ? error.message : String(error) };
}
