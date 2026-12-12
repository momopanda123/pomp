import type { Translate } from './i18n';
import { parseTaskApproval } from './permissionSummary';
import type { DialogRequestPayload, PermissionRequestPayload } from './protocol';

/** Title of a permission request as the card shows it (and as the record in the transcript keeps it). */
export function permissionTitle(request: PermissionRequestPayload, t: Translate): string {
  const isOmpApproval = request.source === 'ompApproval';
  if (isOmpApproval && request.toolName === 'task' && (request.tasks || parseTaskApproval(request.message))) return t('perm.task.title');
  if (!isOmpApproval) return request.title;
  return t('perm.omp.title', { tool: request.toolName });
}

export function dialogTitle(request: DialogRequestPayload, t: Translate): string {
  return request.title ?? t('dialog.title');
}
