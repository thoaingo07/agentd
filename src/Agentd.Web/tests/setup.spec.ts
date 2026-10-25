import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { createMemoryHistory, createRouter } from 'vue-router'
import { setAntiforgeryUrl } from '../ClientApps/shared/api/http'
import { useSetupStore } from '../ClientApps/shared/setup/stores/setup'
import SecretField from '../ClientApps/shared/setup/components/SecretField.vue'
import DatabaseStep from '../ClientApps/shared/setup/steps/DatabaseStep.vue'
import AzureDevOpsStep from '../ClientApps/shared/setup/steps/AzureDevOpsStep.vue'
import GitKeyStep from '../ClientApps/shared/setup/steps/GitKeyStep.vue'
import ClaudeStep from '../ClientApps/shared/setup/steps/ClaudeStep.vue'
import ChatStep from '../ClientApps/shared/setup/steps/ChatStep.vue'
import ModelsStep from '../ClientApps/shared/setup/steps/ModelsStep.vue'
import RepositoriesStep from '../ClientApps/shared/setup/steps/RepositoriesStep.vue'
import ReviewStep from '../ClientApps/shared/setup/steps/ReviewStep.vue'
import App from '../ClientApps/setup/App.vue'

const unset = { set: false, updatedAt: null, updatedBy: null }
const set = { set: true, updatedAt: '2026-10-07T10:00:00Z', updatedBy: 'setup' }

type Call = { method: string; path: string; body: unknown; xsrf: string | null }
let calls: Call[]
let routes: Record<string, () => Response>
const json = (body: unknown, status = 200) => () => new Response(JSON.stringify(body), { status })

beforeEach(() => {
  setActivePinia(createPinia())
  setAntiforgeryUrl('/api/setup/antiforgery')
  calls = []
  routes = {
    'GET /api/setup/antiforgery': json({ token: 'setup-xsrf' }),
    'GET /api/setup/session': json({ expiresAt: '2026-10-07T10:30:00Z' }),
    'GET /api/setup/database': json({ connectionString: unset }),
    'PUT /api/setup/database': json({ restartRequired: true }),
    'POST /api/setup/database/test': json({ ok: false, message: 'password authentication failed', fix: 'check the password' }),
    'POST /api/setup/database/migrate': json({ ok: true, message: 'Applied 17 migration(s).', fix: null }),
    'GET /api/setup/azure-devops': json({ organization: 'myorg', project: 'Portal', auth: 'Pat', pat: set, tenantId: null, clientId: null, clientSecret: unset, organizations: [] }),
    'PUT /api/setup/azure-devops': json({ restartRequired: true }),
    'POST /api/setup/azure-devops/test': json({ ok: true, message: 'Signed in to myorg/Portal.', fix: null }),
    'GET /api/setup/git-key': json({ exists: false, publicKey: null, fingerprint: null, path: null, overHttps: false }),
    'POST /api/setup/git-key': json({ exists: true, publicKey: 'ssh-ed25519 AAAAC3 agentd@vps', fingerprint: 'SHA256:abc', path: '/home/a/.agentd/ssh/id_ed25519' }),
    'GET /api/setup/claude': json({ token: unset, server: { installed: true, version: '2.1.300 (Claude Code)', loggedIn: false, method: null, plan: null } }),
    'PUT /api/setup/claude': json({ restartRequired: true }),
    'DELETE /api/setup/claude/token': json({ restartRequired: true }),
    'POST /api/setup/claude/test': json({ ok: true, message: 'Claude answered a test prompt in 2.1 s (the token).', fix: null }),
    'GET /api/setup/chat': json({ enabled: false, guildId: null, channelId: null, botToken: unset, users: [] }),
    'PUT /api/setup/chat': json({ restartRequired: true }),
    'POST /api/setup/chat/test': json({ ok: true, message: 'agentd posted a test message in #agentd.', fix: null }),
    'GET /api/setup/models': json({ profiles: [], steps: ['plan', 'implement', 'fix', 'handoff', 'review', 'chat'].map((step) => ({ step, model: null, effort: null, profile: null })) }),
    'PUT /api/setup/models/profiles': json({ restartRequired: true }),
    'POST /api/setup/models/profiles/test': json({ ok: true, message: 'deepseek-flash answered a test prompt in 1.2 s.', fix: null }),
    'PUT /api/setup/models/steps': json({ restartRequired: true }),
    'GET /api/setup/repositories': json([]),
    'POST /api/setup/repositories': json({ url: 'git@ssh.dev.azure.com:v3/myorg/Portal/sysmin', name: 'sysmin', baseBranch: 'develop', matchTag: 'repo:sysmin', matchAreaPaths: [] }),
    'POST /api/setup/repositories/test': json({ ok: true, message: 'Reached myorg/Portal/sysmin; its default branch is develop.', fix: null }),
    'GET /api/setup/review': json([
      { step: 'database', title: 'Database', required: true, check: { ok: true, message: 'Connected.', fix: null } },
      { step: 'claude', title: 'Claude', required: true, check: { ok: false, message: 'The test prompt failed.', fix: 'log in on the server' } },
      { step: 'chat', title: 'Chat', required: false, check: { ok: false, message: 'Bot token missing.', fix: 'finish the Chat step' } },
    ]),
    'POST /api/setup/finish': json({ completedAt: '2026-10-07T12:00:00Z' }),
    'POST /api/setup/git-key/test': json({ ok: false, message: 'Permission denied (publickey).', fix: 'add the public key to Azure DevOps' }),
  }
  vi.stubGlobal('fetch', vi.fn(async (req: Request) => {
    const path = new URL(req.url).pathname
    const body = req.method === 'GET' ? undefined : await req.clone().text()
    calls.push({ method: req.method, path, body: body ? JSON.parse(body) : undefined, xsrf: req.headers.get('X-XSRF-TOKEN') })
    const route = routes[`${req.method} ${path}`]
    return route ? route() : new Response(JSON.stringify({ title: 'Not found' }), { status: 404 })
  }))
})
afterEach(() => vi.unstubAllGlobals())

const router = () => createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { template: '<div />' } }] })

describe('setup store', () => {
  it('knows when there is no setup session', async () => {
    routes['GET /api/setup/session'] = json({ title: 'Unauthorized' }, 401)
    const setup = useSetupStore()

    await setup.loadSession()

    expect(setup.session).toBe('missing')
  })

  it('sends changes with the setup session antiforgery token and keeps no secret', async () => {
    const setup = useSetupStore()

    await setup.saveDatabase('Host=db;Password=pw-SECRET')

    const put = calls.find((c) => c.method === 'PUT')!
    expect(put).toMatchObject({ path: '/api/setup/database', body: { connectionString: 'Host=db;Password=pw-SECRET' }, xsrf: 'setup-xsrf' })
    expect(calls.some((c) => c.path === '/bff/antiforgery')).toBe(false)
    expect(setup.restartRequired).toBe(true)
    expect(JSON.stringify(setup.$state)).not.toContain('SECRET')
  })

  it('tests the saved connection string when the field is empty', async () => {
    await useSetupStore().testDatabase('  ')

    expect(calls.find((c) => c.path === '/api/setup/database/test')?.body).toEqual({ connectionString: null })
  })
})

describe('SecretField', () => {
  it('shows only the status of a set secret until Replace', async () => {
    const field = mount(SecretField, { props: { label: 'Token', status: set, modelValue: '' } })

    expect(field.find('input').exists()).toBe(false)
    expect(field.text()).toContain('Set')
    expect(field.text()).toContain('by setup')
    await field.get('button').trigger('click')
    expect(field.find('input[type="password"]').exists()).toBe(true)
  })

  it('says when a secret comes from the environment', () => {
    const field = mount(SecretField, { props: { label: 'Database', status: { set: true, updatedAt: null, updatedBy: 'environment' }, modelValue: '' } })

    expect(field.text()).toContain('from the environment')
  })

  it('is a password input when nothing is set', () => {
    const field = mount(SecretField, { props: { label: 'Token', status: unset, modelValue: '' } })

    expect(field.get('input').attributes('type')).toBe('password')
    expect(field.get('label').attributes('for')).toBe(field.get('input').attributes('id'))
  })
})

describe('steps', () => {
  it('database: Test shows the failure and its fix; Save clears the field', async () => {
    const step = mount(DatabaseStep, { global: { plugins: [router()] } })
    await flushPromises()

    await step.findAll('button').find((b) => b.text() === 'Test')!.trigger('click')
    await flushPromises()
    expect(step.text()).toContain('password authentication failed')
    expect(step.text()).toContain('Fix: check the password')

    await step.get('input').setValue('Host=db;Password=pw-SECRET')
    await step.findAll('button').find((b) => b.text() === 'Save')!.trigger('click')
    await flushPromises()
    expect(step.text()).toContain('Connection string saved.')
    expect(calls.some((c) => c.method === 'PUT' && c.path === '/api/setup/database')).toBe(true)
  })

  it('azure devops: prefills the saved settings and hides the token for az login', async () => {
    const step = mount(AzureDevOpsStep, { global: { plugins: [router()] } })
    await flushPromises()

    const [organization, project] = step.findAll('input:not([type="radio"])')
    expect((organization!.element as HTMLInputElement).value).toBe('myorg')
    expect((project!.element as HTMLInputElement).value).toBe('Portal')
    expect(step.text()).toContain('Personal access token')

    await step.get('input[value="AzCli"]').setValue(true)
    expect(step.text()).not.toContain('Personal access token')
    await step.findAll('button').find((b) => b.text() === 'Test')!.trigger('click')
    await flushPromises()
    expect(calls.find((c) => c.path === '/api/setup/azure-devops/test')?.body).toEqual({ organization: 'myorg', project: 'Portal', auth: 'AzCli', pat: null, tenantId: null, clientId: null, clientSecret: null })
    expect(step.text()).toContain('Signed in to myorg/Portal.')
  })

  it('azure devops: a service principal sends its ids and a write-only secret', async () => {
    const step = mount(AzureDevOpsStep, { global: { plugins: [router()] } })
    await flushPromises()

    await step.get('input[value="ServicePrincipal"]').setValue(true)
    expect(step.text()).not.toContain('Personal access token')
    const [, , tenant, client] = step.findAll('input:not([type="radio"])')
    await tenant!.setValue(' 11111111-1111-1111-1111-111111111111 ')
    await client!.setValue('22222222-2222-2222-2222-222222222222')
    await step.get('input[type="password"]').setValue('app-SECRET')
    routes['GET /api/setup/azure-devops'] = json({ organization: 'myorg', project: 'Portal', auth: 'ServicePrincipal', pat: set,
      tenantId: '11111111-1111-1111-1111-111111111111', clientId: '22222222-2222-2222-2222-222222222222', clientSecret: set, organizations: [] })
    await step.findAll('button').find((b) => b.text() === 'Save')!.trigger('click')
    await flushPromises()

    expect(calls.find((c) => c.method === 'PUT' && c.path === '/api/setup/azure-devops')?.body).toEqual({
      organization: 'myorg', project: 'Portal', auth: 'ServicePrincipal', pat: null,
      tenantId: '11111111-1111-1111-1111-111111111111', clientId: '22222222-2222-2222-2222-222222222222', clientSecret: 'app-SECRET',
    })
    expect(step.find('input[type="password"]').exists()).toBe(false)   // saved: only its status shows
    expect(step.text()).toContain('Client secret')
    expect(JSON.stringify(useSetupStore().$state)).not.toContain('SECRET')
  })

  it('azure devops: the machine\'s Entra sign-in sends an optional tenant and needs no secret', async () => {
    const step = mount(AzureDevOpsStep, { global: { plugins: [router()] } })
    await flushPromises()

    await step.get('input[value="Entra"]').setValue(true)
    expect(step.text()).not.toContain('Personal access token')
    expect(step.text()).toContain('no SSH key is needed')
    await step.findAll('button').find((b) => b.text() === 'Test')!.trigger('click')
    await flushPromises()
    await step.get('input[placeholder^="only when"]').setValue(' contoso.onmicrosoft.com ')
    await step.findAll('button').find((b) => b.text() === 'Test')!.trigger('click')
    await flushPromises()

    const tests = calls.filter((c) => c.path === '/api/setup/azure-devops/test').map((c) => c.body)
    expect(tests).toEqual([
      { organization: 'myorg', project: 'Portal', auth: 'Entra', pat: null, tenantId: null, clientId: null, clientSecret: null },
      { organization: 'myorg', project: 'Portal', auth: 'Entra', pat: null, tenantId: 'contoso.onmicrosoft.com', clientId: null, clientSecret: null },
    ])
  })

  it('azure devops: another organization gets its own service principal, tested, saved write-only, then removed', async () => {
    routes['PUT /api/setup/azure-devops/organizations'] = json({ restartRequired: true })
    routes['POST /api/setup/azure-devops/organizations/test'] = json({ ok: true, message: 'Signed in to contoso as agentd-contoso.', fix: null })
    routes['DELETE /api/setup/azure-devops/organizations/contoso'] = json({ restartRequired: true })
    const step = mount(AzureDevOpsStep, { global: { plugins: [router()] } })
    await flushPromises()

    await step.findAll('button').find((b) => b.text() === 'Add an organization')!.trigger('click')
    const form = step.get('form')
    await form.get('input[placeholder^="contoso"]').setValue(' contoso ')
    const [, tenant, client] = form.findAll('input:not([type="password"])')
    await tenant!.setValue('33333333-3333-3333-3333-333333333333')
    await client!.setValue('44444444-4444-4444-4444-444444444444')
    await form.get('input[type="password"]').setValue('contoso-SECRET')
    await form.get('input[placeholder="Shop, Ops"]').setValue(' Shop, , Ops ')
    await form.findAll('button').find((b) => b.text() === 'Test')!.trigger('click')
    await flushPromises()
    expect(step.text()).toContain('Signed in to contoso as agentd-contoso.')
    routes['GET /api/setup/azure-devops'] = json({ organization: 'myorg', project: 'Portal', auth: 'Pat', pat: set, tenantId: null, clientId: null, clientSecret: unset,
      organizations: [{ name: 'contoso', auth: 'ServicePrincipal', tenantId: '33333333-3333-3333-3333-333333333333', clientId: '44444444-4444-4444-4444-444444444444', pat: unset, clientSecret: set, projects: ['Shop', 'Ops'] }] })
    await form.trigger('submit')
    await flushPromises()

    const sent = { name: 'contoso', auth: 'ServicePrincipal', pat: null, clientSecret: 'contoso-SECRET', tenantId: '33333333-3333-3333-3333-333333333333', clientId: '44444444-4444-4444-4444-444444444444', projects: ['Shop', 'Ops'], reviewer: null }
    expect(calls.find((c) => c.method === 'POST' && c.path === '/api/setup/azure-devops/organizations/test')?.body).toEqual(sent)
    expect(calls.find((c) => c.method === 'PUT' && c.path === '/api/setup/azure-devops/organizations')?.body).toEqual(sent)
    expect(step.find('form').exists()).toBe(false)
    expect(step.text()).toContain('contoso')
    expect(step.text()).toContain('ready')
    expect(step.text()).toContain('polls Shop, Ops')
    expect(JSON.stringify(useSetupStore().$state)).not.toContain('SECRET')

    await step.findAll('button').find((b) => b.text() === 'Remove')!.trigger('click')
    await flushPromises()
    expect(calls.some((c) => c.method === 'DELETE' && c.path === '/api/setup/azure-devops/organizations/contoso')).toBe(true)
  })

  it('azure devops: the default organization gets a reviewer account, tested and saved with a write-only secret', async () => {
    routes['PUT /api/setup/azure-devops/organizations'] = json({ restartRequired: true })
    routes['POST /api/setup/azure-devops/organizations/reviewer/test'] = json({ ok: true, message: 'Signed in to myorg as agentd-reviewer.', fix: null })
    const step = mount(AzureDevOpsStep, { global: { plugins: [router()] } })
    await flushPromises()

    await step.findAll('button').find((b) => b.text() === 'Add an organization')!.trigger('click')
    const form = step.get('form')
    await form.get('input[placeholder^="contoso"]').setValue('myorg')
    await form.get('select').setValue('Default')
    await form.get('input[type="checkbox"]').setValue(true)
    const field = (label: string) => form.findAll('label').find((l) => l.text().startsWith(label))!.get('input')
    await field("Reviewer's directory").setValue('33333333-3333-3333-3333-333333333333')
    await field("Reviewer's application").setValue('55555555-5555-5555-5555-555555555555')
    await form.get('input[type="password"]').setValue('reviewer-SECRET')
    await form.findAll('button').find((b) => b.text() === 'Test the reviewer account')!.trigger('click')
    await flushPromises()
    expect(step.text()).toContain('Signed in to myorg as agentd-reviewer.')
    await form.trigger('submit')
    await flushPromises()

    const reviewer = { tenantId: '33333333-3333-3333-3333-333333333333', clientId: '55555555-5555-5555-5555-555555555555', clientSecret: 'reviewer-SECRET' }
    expect(calls.find((c) => c.path === '/api/setup/azure-devops/organizations/reviewer/test')?.body).toMatchObject({ name: 'myorg', auth: 'Default', reviewer })
    expect(calls.find((c) => c.method === 'PUT' && c.path === '/api/setup/azure-devops/organizations')?.body).toMatchObject({ name: 'myorg', auth: 'Default', projects: [], reviewer })
    expect(JSON.stringify(useSetupStore().$state)).not.toContain('SECRET')
  })

  it('git: over HTTPS it says no SSH key is needed', async () => {
    routes['GET /api/setup/git-key'] = json({ exists: false, publicKey: null, fingerprint: null, path: null, overHttps: true })
    const step = mount(GitKeyStep, { global: { plugins: [router()] } })
    await flushPromises()

    expect(step.get('[data-testid=git-over-https]').text()).toContain('no SSH key')
  })

  it('git: generates the key, shows the public half with a link to add it, and tests a clone URL', async () => {
    const step = mount(GitKeyStep, { global: { plugins: [router()] } })
    await flushPromises()

    await step.findAll('button').find((b) => b.text().includes('Generate'))!.trigger('click')
    await flushPromises()
    expect((step.get('textarea').element as HTMLTextAreaElement).value).toBe('ssh-ed25519 AAAAC3 agentd@vps')
    expect(step.text()).toContain('SHA256:abc')
    expect(step.find('a[href="https://dev.azure.com/myorg/_usersSettings/keys"]').exists()).toBe(true)

    await step.get('input').setValue('git@ssh.dev.azure.com:v3/myorg/Portal/sysmin')
    await step.findAll('button').find((b) => b.text() === 'Test')!.trigger('click')
    await flushPromises()
    expect(calls.find((c) => c.path === '/api/setup/git-key/test')?.body).toEqual({ url: 'git@ssh.dev.azure.com:v3/myorg/Portal/sysmin' })
    expect(step.text()).toContain('Permission denied (publickey).')
    expect(step.text()).toContain('Fix: add the public key to Azure DevOps')
  })

  it('claude: shows the server, tests and saves a token, then offers to remove it', async () => {
    const step = mount(ClaudeStep, { global: { plugins: [router()] } })
    await flushPromises()
    expect(step.text()).toContain('2.1.300 (Claude Code)')
    expect(step.text()).toContain('not logged in')

    await step.get('input').setValue('sk-ant-oat01-SECRET-0123456789')
    await step.findAll('button').find((b) => b.text() === 'Test')!.trigger('click')
    await flushPromises()
    expect(calls.find((c) => c.path === '/api/setup/claude/test')?.body).toEqual({ token: 'sk-ant-oat01-SECRET-0123456789' })
    expect(step.text()).toContain('Claude answered a test prompt')

    routes['GET /api/setup/claude'] = json({ token: set, server: { installed: true, version: '2.1.300 (Claude Code)', loggedIn: false, method: null, plan: null } })
    await step.findAll('button').find((b) => b.text() === 'Save')!.trigger('click')
    await flushPromises()
    expect(step.text()).toContain('Token saved.')
    expect(step.find('input').exists()).toBe(false)
    expect(step.findAll('button').some((b) => b.text() === 'Remove the token')).toBe(true)
    expect(JSON.stringify(useSetupStore().$state)).not.toContain('SECRET')
  })

  it('chat: opens as saved (off), sends a test message and saves you as a user; off hides the Discord fields', async () => {
    const step = mount(ChatStep, { global: { plugins: [router()] } })
    await flushPromises()
    expect((step.get('input[type="checkbox"]').element as HTMLInputElement).checked, 'chat is off as saved').toBe(false)
    expect(step.text()).not.toContain('Bot token')
    await step.get('input[type="checkbox"]').setValue(true)
    const inputs = step.findAll('input:not([type="checkbox"])')
    await inputs[0]!.setValue('bot-SECRET')
    await inputs[1]!.setValue('770517485715193877')
    await inputs[2]!.setValue('1555955347544608809')
    await inputs[3]!.setValue('tngo')
    await inputs[4]!.setValue('710392908099878953')

    await step.findAll('button').find((b) => b.text() === 'Send a test message')!.trigger('click')
    await flushPromises()
    expect(step.text()).toContain('agentd posted a test message in #agentd.')
    await step.findAll('button').find((b) => b.text() === 'Save')!.trigger('click')
    await flushPromises()
    expect(calls.find((c) => c.method === 'PUT' && c.path === '/api/setup/chat')?.body).toEqual({
      enabled: true, guildId: '770517485715193877', channelId: '1555955347544608809', botToken: 'bot-SECRET', userName: 'tngo', userDiscordId: '710392908099878953',
    })
    expect(JSON.stringify(useSetupStore().$state)).not.toContain('SECRET')

    await step.get('input[type="checkbox"]').setValue(false)
    expect(step.text()).not.toContain('Bot token')
    expect(step.findAll('button').some((b) => b.text() === 'Send a test message')).toBe(false)
  })

  it('models: the DeepSeek preset fills in the provider, the key is sent once, and a step picks it', async () => {
    const step = mount(ModelsStep, { global: { plugins: [router()] } })
    await flushPromises()
    expect(step.text()).toContain('None yet.')

    await step.findAll('button').find((b) => b.text() === 'Add DeepSeek')!.trigger('click')
    const inputs = step.findAll('form input')
    expect(inputs.slice(0, 4).map((i) => (i.element as HTMLInputElement).value)).toEqual(['deepseek', 'https://api.deepseek.com/anthropic', 'deepseek-flash', 'deepseek-flash'])
    await step.get('form input[type="password"]').setValue('sk-SECRET')
    await step.findAll('button').find((b) => b.text() === 'Send a test prompt')!.trigger('click')
    await flushPromises()
    expect(step.text()).toContain('deepseek-flash answered')

    const deepseek = { name: 'deepseek', baseUrl: 'https://api.deepseek.com/anthropic', model: 'deepseek-flash', smallModel: 'deepseek-flash' }
    routes['GET /api/setup/models'] = json({ profiles: [{ ...deepseek, apiKey: set }], steps: ['plan', 'implement', 'fix', 'handoff', 'review', 'chat'].map((step) => ({ step, model: null, effort: null, profile: null })) })
    await step.get('form').trigger('submit')
    await flushPromises()
    expect(calls.find((c) => c.method === 'PUT' && c.path === '/api/setup/models/profiles')?.body).toEqual({ ...deepseek, apiKey: 'sk-SECRET' })
    expect(step.find('form').exists()).toBe(false)
    expect(step.text()).toContain('key set')
    expect(JSON.stringify(useSetupStore().$state)).not.toContain('SECRET')

    expect((step.get('select[aria-label="chat provider"]').element as HTMLSelectElement).disabled).toBe(true)
    await step.get('select[aria-label="implement provider"]').setValue('deepseek')
    await step.get('input[aria-label="review model"]').setValue('claude-opus-5-5')
    await step.get('select[aria-label="review effort"]').setValue('high')
    await step.findAll('button').find((b) => b.text() === 'Save models per step')!.trigger('click')
    await flushPromises()
    const saved = calls.find((c) => c.method === 'PUT' && c.path === '/api/setup/models/steps')?.body as { step: string }[]
    expect(saved.find((s) => s.step === 'implement')).toEqual({ step: 'implement', model: null, effort: null, profile: 'deepseek' })
    expect(saved.find((s) => s.step === 'review')).toEqual({ step: 'review', model: 'claude-opus-5-5', effort: 'high', profile: null })
    expect(step.text()).toContain('Models per step saved.')
  })

  it('repositories: tests and adds a repository, then lists it and asks for a restart', async () => {
    const step = mount(RepositoriesStep, { global: { plugins: [router()] } })
    await flushPromises()
    expect(step.text()).toContain('No repositories yet.')

    await step.get('input').setValue('git@ssh.dev.azure.com:v3/myorg/Portal/sysmin')
    await step.findAll('button').find((b) => b.text() === 'Test')!.trigger('click')
    await flushPromises()
    expect(step.text()).toContain('its default branch is develop')

    routes['GET /api/setup/repositories'] = json([{ url: 'git@ssh.dev.azure.com:v3/myorg/Portal/sysmin', name: 'sysmin', baseBranch: 'develop', matchTag: 'repo:sysmin', matchAreaPaths: [] }])
    await step.findAll('button').find((b) => b.text() === 'Add')!.trigger('click')
    await flushPromises()
    expect(calls.find((c) => c.method === 'POST' && c.path === '/api/setup/repositories')?.body).toEqual({
      url: 'git@ssh.dev.azure.com:v3/myorg/Portal/sysmin', name: null, baseBranch: null, matchTag: null, matchAreaPaths: [],
    })
    expect(step.text()).toContain('Added sysmin (base branch develop)')
    expect(step.get('ul').text()).toContain('repo:sysmin')
    expect(useSetupStore().restartRequired).toBe(true)
  })

  it('repositories: removes one after confirming, by its name or its URL\'s last part', async () => {
    routes['GET /api/setup/repositories'] = json([{ url: 'git@ssh.dev.azure.com:v3/myorg/Portal/beta', name: null, baseBranch: 'develop', matchTag: null, matchAreaPaths: [] }])
    routes['DELETE /api/setup/repositories/beta'] = () => new Response(null, { status: 204 })
    const confirm = vi.fn(() => true)
    vi.stubGlobal('confirm', confirm)
    const step = mount(RepositoriesStep, { global: { plugins: [router()] } })
    await flushPromises()

    routes['GET /api/setup/repositories'] = json([])
    await step.get('button[aria-label="Remove beta"]').trigger('click')
    await flushPromises()

    expect(confirm).toHaveBeenCalledOnce()
    expect(calls.some((c) => c.method === 'DELETE' && c.path === '/api/setup/repositories/beta')).toBe(true)
    expect(step.text()).toContain('No repositories yet.')
  })

  it('review: a failing required check blocks Finish; once it passes, Finish says to restart', async () => {
    const step = mount(ReviewStep, { global: { plugins: [router()] } })
    await flushPromises()
    expect(step.findAll('li')).toHaveLength(3)
    expect(step.text()).toContain('Fix: log in on the server')
    expect(step.find('[aria-label="failed, required"]').exists()).toBe(true)
    expect(step.find('[aria-label="warning"]').exists()).toBe(true)
    const finish = () => step.findAll('button').find((b) => b.text() === 'Finish setup')!
    expect(finish().attributes('disabled')).toBeDefined()

    routes['GET /api/setup/review'] = json([{ step: 'database', title: 'Database', required: true, check: { ok: true, message: 'Connected.', fix: null } }])
    await step.findAll('button').find((b) => b.text() === 'Check again')!.trigger('click')
    await flushPromises()
    expect(finish().attributes('disabled')).toBeUndefined()
    await finish().trigger('click')
    await flushPromises()
    expect(step.text()).toContain('agentd is set up.')
    expect(step.text()).toContain('agentd daemon restart')
  })

  it('without a session the wizard explains how to get the link', async () => {
    routes['GET /api/setup/session'] = json({ title: 'Unauthorized' }, 401)
    const app = mount(App, { global: { plugins: [router()] } })
    await flushPromises()

    expect(app.text()).toContain('agentd setup-link')
    expect(app.find('nav').exists()).toBe(false)
  })
})
