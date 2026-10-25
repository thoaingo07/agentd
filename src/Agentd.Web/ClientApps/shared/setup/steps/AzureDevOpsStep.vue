<script setup lang="ts">
import { onMounted, reactive, ref, watch } from 'vue'
import { ApiError } from '../../api/http'
import type { StepCheck } from '../../api/types'
import { AgButton } from '../../components/ui'
import CheckResult from '../components/CheckResult.vue'
import OrganizationSignIns from '../components/OrganizationSignIns.vue'
import SecretField from '../components/SecretField.vue'
import { useSetupStore } from '../stores/setup'

const setup = useSetupStore()
const form = reactive({ organization: '', project: '', auth: 'Pat', pat: '', tenantId: '', clientId: '', clientSecret: '' })
const busy = ref<'test' | 'save' | null>(null)
const check = ref<StepCheck | null>(null)
const error = ref<string | null>(null)
onMounted(() => void setup.loadAzureDevOps())
watch(() => setup.azureDevOps, (step) => {
  if (!step) return
  form.organization ||= step.organization ?? ''
  form.project ||= step.project ?? ''
  form.auth = step.auth
  form.tenantId ||= step.tenantId ?? ''
  form.clientId ||= step.clientId ?? ''
}, { immediate: true })

async function run(action: 'test' | 'save'): Promise<void> {
  busy.value = action
  check.value = null
  error.value = null
  const principal = form.auth === 'ServicePrincipal'
  const input = {
    organization: form.organization, project: form.project, auth: form.auth, pat: form.auth === 'Pat' ? form.pat : null,
    tenantId: principal || form.auth === 'Entra' ? form.tenantId.trim() || null : null, clientId: principal ? form.clientId.trim() : null,
    clientSecret: principal ? form.clientSecret : null,
  }
  try {
    if (action === 'test') check.value = await setup.testAzureDevOps(input)
    else {
      await setup.saveAzureDevOps(input)
      form.pat = ''   // write-only: the token and the secret aren't kept in the page
      form.clientSecret = ''
      check.value = { ok: true, message: 'Azure DevOps settings saved.', fix: null }
    }
  } catch (err) {
    error.value = err instanceof ApiError ? err.message : 'Something went wrong.'
  } finally {
    busy.value = null
  }
}
</script>

<template>
  <section class="grid gap-4">
    <h2 class="text-lg font-semibold">
      Azure DevOps
    </h2>
    <p class="text-sm text-muted">
      Where agentd finds work items tagged for it and opens pull requests.
    </p>
    <label class="grid gap-1">
      <span class="text-sm font-medium">Organization</span>
      <input
        v-model="form.organization"
        class="input w-full"
        placeholder="myorg or https://dev.azure.com/myorg"
        autocomplete="off"
      >
    </label>
    <label class="grid gap-1">
      <span class="text-sm font-medium">Project</span>
      <input
        v-model="form.project"
        class="input w-full"
        autocomplete="off"
      >
    </label>
    <fieldset class="grid gap-2">
      <legend class="mb-1 text-sm font-medium">
        Sign in with
      </legend>
      <label class="flex items-center gap-2 text-sm">
        <input
          v-model="form.auth"
          type="radio"
          value="Pat"
          class="radio radio-sm"
        >
        A personal access token (recommended on a server)
      </label>
      <label class="flex items-center gap-2 text-sm">
        <input
          v-model="form.auth"
          type="radio"
          value="AzCli"
          class="radio radio-sm"
        >
        <span><code>az login</code> on this server</span>
      </label>
      <label class="flex items-center gap-2 text-sm">
        <input
          v-model="form.auth"
          type="radio"
          value="Entra"
          class="radio radio-sm"
        >
        <span>This machine's Microsoft Entra sign-in: Visual Studio, Azure PowerShell, a managed identity, <code>az</code> or <code>azd</code> (Windows without the az CLI)</span>
      </label>
      <label class="flex items-center gap-2 text-sm">
        <input
          v-model="form.auth"
          type="radio"
          value="ServicePrincipal"
          class="radio radio-sm"
        >
        A service principal (Microsoft Entra app): PRs and comments show the app, not a person
      </label>
    </fieldset>
    <label
      v-if="form.auth === 'Entra'"
      class="grid gap-1"
    >
      <span class="text-sm font-medium">Directory (tenant) ID <span class="text-muted">(optional)</span></span>
      <input
        v-model="form.tenantId"
        class="input w-full font-mono"
        autocomplete="off"
        placeholder="only when the sign-in knows several directories"
      >
      <span class="text-xs text-muted">agentd never opens a browser: sign in as the user agentd runs as, for example
        <code>Connect-AzAccount</code> in Azure PowerShell or Visual Studio's account, and git goes over HTTPS with the same
        sign-in, so no SSH key is needed.</span>
    </label>
    <template v-if="form.auth === 'ServicePrincipal'">
      <p class="text-xs text-muted">
        From the app registration's <strong>Overview</strong>. The organization must be connected to that Entra tenant, and
        the app added to it (Organization settings → Users) with a Basic license and access to the project.
      </p>
      <div class="grid gap-4 sm:grid-cols-2">
        <label class="grid gap-1">
          <span class="text-sm font-medium">Directory (tenant) ID</span>
          <input
            v-model="form.tenantId"
            class="input w-full font-mono"
            autocomplete="off"
          >
        </label>
        <label class="grid gap-1">
          <span class="text-sm font-medium">Application (client) ID</span>
          <input
            v-model="form.clientId"
            class="input w-full font-mono"
            autocomplete="off"
          >
        </label>
      </div>
      <SecretField
        v-model="form.clientSecret"
        label="Client secret"
        :status="setup.azureDevOps?.clientSecret ?? null"
        hint="The secret's Value (not its ID), from Certificates &amp; secrets. Leave it empty to keep the saved one."
      />
    </template>
    <SecretField
      v-if="form.auth === 'Pat'"
      v-model="form.pat"
      label="Personal access token"
      :status="setup.azureDevOps?.pat ?? null"
      hint="Scopes: Work Items (read & write), Code (read & write), Build (read). Leave it empty to keep the saved one."
    />
    <div class="flex flex-wrap gap-2">
      <AgButton
        variant="outline"
        :loading="busy === 'test'"
        @click="run('test')"
      >
        Test
      </AgButton>
      <AgButton
        :disabled="!form.organization.trim() || !form.project.trim()"
        :loading="busy === 'save'"
        @click="run('save')"
      >
        Save
      </AgButton>
    </div>
    <CheckResult
      :check="check"
      :error="error"
    />
    <OrganizationSignIns />
  </section>
</template>
