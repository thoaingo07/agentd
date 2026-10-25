import type { RouteLocationRaw } from 'vue-router'

/**
 * A work item's page. A number is unique only within its Azure DevOps organization, so the organization goes along when
 * it's known (`?org=`); without it the page shows the latest job's work item with that number.
 */
export function workItemRoute(id: number, organization?: string | null, run?: number): RouteLocationRaw {
  const query: Record<string, string> = {}
  if (organization) query.org = organization
  if (run !== undefined) query.run = String(run)
  return { name: 'work-item', params: { id }, query }
}

/** `contoso#7`, `#7`, a plain `7` or the work item's link → its organization (null: not given) and number. */
export function parseWorkItem(text: string): { organization: string | null; id: number } | null {
  const value = text.trim()
  const link = /^https:\/\/dev\.azure\.com\/([^/\s]+)\/[^/\s]+\/_workitems\/edit\/(\d+)\/?$/i.exec(value)
  const short = /^(?:([A-Za-z0-9][A-Za-z0-9-]*)#|#)?(\d{1,10})$/.exec(value)
  const [, organization, digits] = link ?? short ?? []
  const id = Number(digits)
  return digits && id > 0 ? { organization: organization ? decodeURIComponent(organization).toLowerCase() : null, id } : null
}
