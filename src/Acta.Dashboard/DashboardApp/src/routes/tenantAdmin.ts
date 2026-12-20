// Pure helpers for the tenant admin controls (suspend/resume/details edit): CAS payload building
// and the reload-on-conflict decision, like the definition editor. Split out so node --test can
// exercise them without the Svelte compiler.
import type { AdminControlAction, AdminControlResult } from '../api.ts';

export interface TenantDetailsInput {
  displayName: string; // '' clears display_name. Both fields prefill from the tenant list row
  // (display_name + description ship on TenantListItem), so a blank field is a deliberate clear by
  // the operator, not an always-clobber of an unseen value.
  description: string; // '' clears description
}

// Full-set PUT semantics: a blank field clears that column, matching the backend's
// UpdateTenantRequest contract (null DisplayName/Description clears).
export function buildTenantDetailsPayload(input: TenantDetailsInput): { displayName: string | null; description: string | null } {
  return {
    displayName: input.displayName.trim() || null,
    description: input.description.trim() || null
  };
}

// AdminControlAction has no message field and a different action set to
// ControlAction: 'applied' and 'already-in-state' both mean the row now matches the caller's
// request (already-in-state is an idempotent no-op, still a success); 'not-found' and
// 'version-conflict' both mean the caller's local copy is stale - never silently resend the same
// expectedVersion, only warn and reload. Shared by suspend/resume and the details editor.
export function tenantAdminNeedsReload(action: AdminControlAction): boolean {
  return action === 'not-found' || action === 'version-conflict';
}

// The version a details editor saves at after its own suspend or resume, for the tenant and namespace pages. The verb
// takes no expected version and answers the row's version after it, which counts any write since the editor's values
// were read. Every write adds one to the version, so the answer is taken only where it is this verb's write alone:
// one past the editor's version once applied. Otherwise the editor keeps its version, and its next save meets the
// version conflict.
export function versionAfterStatus(editorVersion: number, result: AdminControlResult): number {
  return result.action === 'applied' && result.version === editorVersion + 1 ? result.version : editorVersion;
}
