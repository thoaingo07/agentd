import { describe, expect, it } from 'vitest'
import { parseWorkItem, workItemRoute } from '../ClientApps/dashboard/workItemRoute'

describe('work item addresses', () => {
  it('reads a number, org#number or the work item link', () => {
    expect(parseWorkItem(' 5613 ')).toEqual({ organization: null, id: 5613 })
    expect(parseWorkItem('#5613')).toEqual({ organization: null, id: 5613 })
    expect(parseWorkItem('Contoso#7')).toEqual({ organization: 'contoso', id: 7 })
    expect(parseWorkItem('https://dev.azure.com/Contoso/Shop/_workitems/edit/7')).toEqual({ organization: 'contoso', id: 7 })
    for (const bad of ['', 'nope', '0', 'a b#7', '#']) expect(parseWorkItem(bad)).toBeNull()
  })

  it('links the work item page with its organization and run when known', () => {
    expect(workItemRoute(7, 'contoso', 12)).toEqual({ name: 'work-item', params: { id: 7 }, query: { org: 'contoso', run: '12' } })
    expect(workItemRoute(7, null)).toEqual({ name: 'work-item', params: { id: 7 }, query: {} })
  })
})
