<script setup lang="ts">
import { reactive, ref } from 'vue'
import { ApiError } from '../../api/http'
import type { AdoOrganization, StepCheck } from '../../api/types'
import { AgButton } from '../../components/ui'
import CheckResult from './CheckResult.vue'
import SecretField from './SecretField.vue'
import { useSetupStore } from '../stores/setup'

/**
 * Organizations with their own settings: a sign-in of their own (another tenant's service principal, their own PAT) and/or
 * projects whose tagged work items agentd picks up. The others, and "Default", use the sign-in above.
 */
const setup = useSetupStore()
const auths: Record<string, string> = { ServicePrincipal: 'Service principal', Pat: 'Personal access token', Entra: 'Entra sign-in', AzCli: 'az login', Default: 'The sign-in above' }
const editing = ref<'new' | string | null>(null)
const form = reactive({
  name: '', auth: 'ServicePrincipal', tenantId: '', clientId: '', pat: '', clientSecret: '', projects: '',
  reviewer: false, reviewerTenantId: '', reviewerClientId: '', reviewerSecret: '',
})
const busy = ref<string | null>(null)
const check = ref<StepCheck | null>(null)
const error = ref<string | null>(null)

function edit(org: AdoOrganization | null): void {
  Object.assign(form, {
    name: org?.name ?? '', auth: org?.auth ?? 'ServicePrincipal', tenantId: org?.tenantId ?? '', clientId: org?.clientId ?? '', pat: '', clientSecret: '',
    projects: (org?.projects ?? []).join(', '),
    reviewer: org?.reviewer != null, reviewerTenantId: org?.reviewer?.tenantId ?? '', reviewerClientId: org?.reviewer?.clientId ?? '', reviewerSecret: '',
  })
  editing.value = org?.name ?? 'new'
  check.value = null
  error.value = null
}

const saved = (name: string) => setup.azureDevOps?.organizations.find((o) => o.name === name) ?? null
const input = () => {
  const principal = form.auth === 'ServicePrincipal'
  return {
    name: form.name.trim(), auth: form.auth, pat: form.auth === 'Pat' ? form.pat : null, clientSecret: principal ? form.clientSecret : null,
    tenantId: principal || form.auth === 'Entra' ? form.tenantId.trim() || null : null, clientId: principal ? form.clientId.trim() : null,
    projects: form.projects.split(',').map((p) => p.trim()).filter((p) => p.length > 0),
    reviewer: form.reviewer ? { tenantId: form.reviewerTenantId.trim(), clientId: form.reviewerClientId.trim(), clientSecret: form.reviewerSecret } : null,
  }
}

async function run(action: string, work: () => Promise<StepCheck | string>): Promise<void> {
  busy.value = action
  check.value = null
  error.value = null
  try {
    const result = await work()
    check.value = typeof result === 'string' ? { ok: true, message: result, fix: null } : result
  } catch (err) {
    error.value = err instanceof ApiError ? err.message : 'Something went wrong.'
  } finally {
    busy.value = null
  }
}

const test = () => run('test', () => setup.testOrganization(input()))
const testReviewer = () => run('reviewer', () => setup.testReviewer(input()))
const save = () => run('save', async () => {
  await setup.saveOrganization(input())
  Object.assign(form, { pat: '', clientSecret: '', reviewerSecret: '' })   // write-only: secrets aren't kept in the page
  editing.value = null
  return `${form.name.trim()} saved: it applies from the next restart.`
})
const remove = (name: string) => run(`remove:${name}`, async () => {
  await setup.removeOrganization(name)
  return `${name} is back to the default settings (and no projects of its own).`
})
const secretSet = (o: AdoOrganization) => (o.auth === 'Pat' ? o.pat.set : o.auth === 'ServicePrincipal' ? o.clientSecret.set : true)
</script>

<template>
  <div class="grid gap-3">
    <h3 class="font-medium">
      Other organizations
    </h3>
    <p class="text-sm text-muted">
      Repositories in another organization sign in with the settings above, unless that organization has its own here,
      for example a service principal in another Entra tenant. Its work, pull requests, builds and git then use it. Its
      projects are where agentd also picks up tagged work items; the default organization can add projects here too.
    </p>
    <ul
      v-if="setup.azureDevOps?.organizations.length"
      class="grid gap-2"
    >
      <li
        v-for="o in setup.azureDevOps.organizations"
        :key="o.name"
        class="flex flex-wrap items-center gap-3 rounded-box border border-base-300 p-3 text-sm"
      >
        <span class="font-mono font-semibold">{{ o.name }}</span>
        <span class="text-muted">{{ auths[o.auth] ?? o.auth }}<template v-if="o.clientId"> · {{ o.clientId }}</template><template v-if="o.projects.length"> · polls {{ o.projects.join(', ') }}</template><template v-if="o.reviewer"> · reviewer account</template></span>
        <span :class="secretSet(o) ? 'badge badge-success badge-sm' : 'badge badge-warning badge-sm'">
          {{ secretSet(o) ? 'ready' : 'no secret' }}
        </span>
        <span class="ml-auto flex gap-2">
          <AgButton
            size="sm"
            variant="outline"
            @click="edit(o)"
          >Edit</AgButton>
          <AgButton
            size="sm"
            variant="outline"
            :loading="busy === `remove:${o.name}`"
            @click="remove(o.name)"
          >Remove</AgButton>
        </span>
      </li>
    </ul>
    <div v-if="!editing">
      <AgButton
        variant="outline"
        @click="edit(null)"
      >
        Add an organization
      </AgButton>
    </div>

    <form
      v-else
      class="grid gap-4 rounded-box border border-base-300 p-4"
      @submit.prevent="save"
    >
      <label class="grid gap-1">
        <span class="text-sm font-medium">Organization</span>
        <input
          v-model="form.name"
          class="input w-full font-mono"
          autocomplete="off"
          :readonly="editing !== 'new'"
          placeholder="contoso or https://dev.azure.com/contoso"
        >
      </label>
      <label class="grid gap-1">
        <span class="text-sm font-medium">Sign in with</span>
        <select
          v-model="form.auth"
          class="select w-full"
        >
          <option
            v-for="(label, value) in auths"
            :key="value"
            :value="value"
          >{{ label }}</option>
        </select>
      </label>
      <div
        v-if="form.auth === 'ServicePrincipal' || form.auth === 'Entra'"
        class="grid gap-4 sm:grid-cols-2"
      >
        <label class="grid gap-1">
          <span class="text-sm font-medium">Directory (tenant) ID<span
            v-if="form.auth === 'Entra'"
            class="text-muted"
          > (optional)</span></span>
          <input
            v-model="form.tenantId"
            class="input w-full font-mono"
            autocomplete="off"
          >
        </label>
        <label
          v-if="form.auth === 'ServicePrincipal'"
          class="grid gap-1"
        >
          <span class="text-sm font-medium">Application (client) ID</span>
          <input
            v-model="form.clientId"
            class="input w-full font-mono"
            autocomplete="off"
          >
        </label>
      </div>
      <label class="grid gap-1">
        <span class="text-sm font-medium">Projects to poll <span class="text-muted">(comma-separated, optional)</span></span>
        <input
          v-model="form.projects"
          class="input w-full"
          autocomplete="off"
          placeholder="Shop, Ops"
        >
        <span class="text-xs text-muted">Tagged work items there go to this organization's repositories. With the sign-in above, at least one.</span>
      </label>
      <SecretField
        v-if="form.auth === 'ServicePrincipal'"
        v-model="form.clientSecret"
        label="Client secret"
        :status="editing === 'new' ? null : (saved(editing)?.clientSecret ?? null)"
        hint="The secret's Value (not its ID). Leave it empty to keep the saved one."
      />
      <SecretField
        v-if="form.auth === 'Pat'"
        v-model="form.pat"
        label="Personal access token"
        :status="editing === 'new' ? null : (saved(editing)?.pat ?? null)"
        hint="Made in that organization. Leave it empty to keep the saved one."
      />
      <fieldset class="grid gap-3 rounded-box border border-base-300 p-3">
        <label class="flex items-center gap-2 text-sm font-medium">
          <input
            v-model="form.reviewer"
            type="checkbox"
            class="checkbox checkbox-sm"
          >
          A reviewer account
        </label>
        <p class="text-xs text-muted">
          A service principal people add to a pull request as a reviewer: agentd then reviews it as that account and keeps
          reviewing new pushes. Add the app to the organization with a Basic license; it only needs to read code and
          comment on pull requests, and agentd never approves.
        </p>
        <template v-if="form.reviewer">
          <div class="grid gap-4 sm:grid-cols-2">
            <label class="grid gap-1">
              <span class="text-sm font-medium">Reviewer's directory (tenant) ID</span>
              <input
                v-model="form.reviewerTenantId"
                class="input w-full font-mono"
                autocomplete="off"
              >
            </label>
            <label class="grid gap-1">
              <span class="text-sm font-medium">Reviewer's application (client) ID</span>
              <input
                v-model="form.reviewerClientId"
                class="input w-full font-mono"
                autocomplete="off"
              >
            </label>
          </div>
          <SecretField
            v-model="form.reviewerSecret"
            label="Reviewer's client secret"
            :status="editing === 'new' ? null : (saved(editing)?.reviewer?.clientSecret ?? null)"
            hint="The secret's Value (not its ID). Leave it empty to keep the saved one."
          />
          <div>
            <AgButton
              variant="outline"
              size="sm"
              :loading="busy === 'reviewer'"
              :disabled="!form.name.trim()"
              @click="testReviewer"
            >
              Test the reviewer account
            </AgButton>
          </div>
        </template>
      </fieldset>
      <div class="flex flex-wrap gap-2">
        <AgButton
          variant="outline"
          :loading="busy === 'test'"
          :disabled="!form.name.trim()"
          @click="test"
        >
          Test
        </AgButton>
        <AgButton
          type="submit"
          :loading="busy === 'save'"
          :disabled="!form.name.trim()"
        >
          Save organization
        </AgButton>
        <AgButton
          variant="ghost"
          @click="editing = null"
        >
          Cancel
        </AgButton>
      </div>
    </form>
    <CheckResult
      :check="check"
      :error="error"
    />
  </div>
</template>
