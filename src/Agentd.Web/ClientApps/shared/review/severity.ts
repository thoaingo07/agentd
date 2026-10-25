// A finding's severity: the rubric's blocker, major and minor, and older reviews' breaks and performance.

/** Must be fixed before merging (an older review's "breaks" too). */
export const isBlocker = (severity: string): boolean => severity === 'blocker' || severity === 'breaks'

export function severityIcon(severity: string): string {
  if (isBlocker(severity)) return '🔴'
  return severity === 'minor' ? '🟡' : '🟠'
}

export function severityLabel(severity: string): string {
  if (isBlocker(severity)) return 'blocker'
  return severity === 'minor' ? 'minor' : 'major'
}
