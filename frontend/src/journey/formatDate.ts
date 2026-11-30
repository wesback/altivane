export const DEFAULT_TIME_ZONE = 'Europe/Brussels';

/** Formats an ISO timestamp with explicit timezone for audit-relevant records (e.g. "18 Nov 2026, 09:42 CET"). */
export function formatAuditTimestamp(iso: string, timeZone: string = DEFAULT_TIME_ZONE): string {
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return iso;
  return new Intl.DateTimeFormat('en-GB', {
    day: 'numeric',
    month: 'short',
    year: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
    hour12: false,
    timeZone,
    timeZoneName: 'short',
  }).format(date);
}

/** Formats recent timestamps relatively ("2 h ago") and older ones with explicit timezone ("18 Nov 2026, 09:42 CET"). */
export function formatRelativeOrAudit(iso: string, now: Date = new Date(), timeZone: string = DEFAULT_TIME_ZONE): string {
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return iso;
  const diffMs = now.getTime() - date.getTime();
  if (diffMs >= 0 && diffMs < 60_000) return 'Just now';
  if (diffMs >= 60_000 && diffMs < 3_600_000) {
    const mins = Math.floor(diffMs / 60_000);
    return `${mins} m ago`;
  }
  if (diffMs >= 3_600_000 && diffMs < 86_400_000) {
    const hours = Math.floor(diffMs / 3_600_000);
    return `${hours} h ago`;
  }
  return formatAuditTimestamp(iso, timeZone);
}

/** Computes a formatted calendar date at a relative day offset from `now` in the default timezone. */
export function formatRelativeCalendarDate(offsetDays: number, now: Date = new Date(), timeZone: string = DEFAULT_TIME_ZONE): string {
  const shifted = new Date(now.getTime() + offsetDays * 86_400_000);
  return new Intl.DateTimeFormat('en-GB', {
    day: 'numeric',
    month: 'short',
    year: 'numeric',
    timeZone,
  }).format(shifted);
}
