import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { setAntiforgeryUrl } from '../ClientApps/shared/api/http'
import ServiceHookSettings from '../ClientApps/dashboard/components/ServiceHookSettings.vue'

// Settings → Service hooks (pr-reviewer-and-monitor.md §2.1): the public address, Connect, and each project's result.
let sent: { path: string; body: unknown }[]

beforeEach(() => {
  setActivePinia(createPinia())
  setAntiforgeryUrl('/bff/antiforgery')
  sent = []
  vi.stubGlobal('fetch', vi.fn(async (req: Request) => {
    const url = new URL(req.url)
    if (url.pathname === '/api/settings/service-hooks') {
      return new Response(JSON.stringify({ url: null, suggestedUrl: 'https://agentd.example.com/hooks/azure-devops', secret: { set: false }, lastHookAt: null }))
    }
    if (url.pathname === '/api/settings/service-hooks/connect') {
      sent.push({ path: url.pathname, body: JSON.parse(await req.text()) })
      return new Response(JSON.stringify([
        { organization: 'ermsystem', project: 'Portal', subscriptions: 8, error: null },
        { organization: 'contoso', project: 'Shop', subscriptions: 0, error: 'Azure DevOps returned 403: no Edit subscriptions permission' },
      ]))
    }
    return new Response(JSON.stringify({ token: 't' }))
  }))
})
afterEach(() => vi.unstubAllGlobals())

describe('Settings → Service hooks', () => {
  it('suggests the public address, connects, and shows each project', async () => {
    const w = mount(ServiceHookSettings)
    await flushPromises()

    expect(w.get('[data-testid=hooks-status]').text()).toBe('Secret: made on Connect · Last hook: none since agentd started')
    expect((w.get('input[aria-label="Public address"]').element as HTMLInputElement).value).toBe('https://agentd.example.com/hooks/azure-devops')
    await w.findAll('button').find((b) => b.text() === 'Connect service hooks')!.trigger('click')
    await flushPromises()

    expect(sent).toEqual([{ path: '/api/settings/service-hooks/connect', body: { url: 'https://agentd.example.com/hooks/azure-devops' } }])
    const lines = w.get('[role=status]').findAll('li').map((l) => l.text())
    expect(lines).toEqual(['ermsystem/Portal: 8 subscriptions', 'contoso/Shop: Azure DevOps returned 403: no Edit subscriptions permission'])
  })
})
