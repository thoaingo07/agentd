<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { ApiError, get, send } from '../../shared/api/http'
import type { ServiceHookProject, ServiceHookStep } from '../../shared/api/types'
import { AgButton } from '../../shared/components/ui'

// Settings → Service hooks (pr-reviewer-and-monitor.md §2.1): Azure DevOps posts PR and work item changes to agentd, so it
// checks right away instead of on its next poll. Connect makes the subscriptions in each of agentd's projects (again: repairs them).
const step = ref<ServiceHookStep | null>(null)
const url = ref('')
const busy = ref(false)
const projects = ref<ServiceHookProject[] | null>(null)
const error = ref<string | null>(null)
const lastHook = computed(() => step.value?.lastHookAt ? new Date(step.value.lastHookAt).toLocaleString() : 'none since agentd started')

async function load(): Promise<void> {
  step.value = await get<ServiceHookStep>('/api/settings/service-hooks')
  url.value ||= step.value.url ?? step.value.suggestedUrl ?? ''
}
onMounted(() => void load().catch((err) => (error.value = err instanceof ApiError ? err.message : 'The settings weren’t read.')))

async function connect(): Promise<void> {
  busy.value = true
  error.value = null
  projects.value = null
  try {
    projects.value = await send<ServiceHookProject[]>('POST', '/api/settings/service-hooks/connect', { url: url.value.trim() })
    await load()
  } catch (err) {
    error.value = err instanceof ApiError ? err.message : 'Something went wrong.'
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <section class="grid gap-4">
    <h2 class="text-lg font-semibold">
      Service hooks
    </h2>
    <p class="text-sm text-muted">
      Azure DevOps tells agentd when a pull request or work item changes, so it reacts right away instead of on its next poll
      (polling keeps running). Azure DevOps must reach agentd's public https address: behind Cloudflare Access, bypass
      <code>/hooks/azure-devops</code> only. Connect needs “Edit subscriptions” in each project (Project Administrators have it).
    </p>
    <p
      v-if="step"
      class="text-sm"
      data-testid="hooks-status"
    >
      Secret: <strong>{{ step.secret.set ? 'set' : 'made on Connect' }}</strong> · Last hook: <strong>{{ lastHook }}</strong>
    </p>
    <label class="grid gap-1">
      <span class="text-sm font-medium">agentd's public address</span>
      <input
        v-model="url"
        class="input w-full font-mono"
        placeholder="https://agentd.example.com"
        spellcheck="false"
        aria-label="Public address"
      >
    </label>
    <div>
      <AgButton
        :loading="busy"
        @click="connect"
      >
        Connect service hooks
      </AgButton>
    </div>
    <ul
      v-if="projects"
      class="grid gap-1 text-sm"
      role="status"
    >
      <li v-if="projects.length === 0">
        agentd has no projects yet: register a repository first.
      </li>
      <li
        v-for="p in projects"
        :key="`${p.organization}/${p.project}`"
        :class="p.error ? 'text-error' : ''"
      >
        {{ p.organization }}/{{ p.project }}: {{ p.error ?? `${p.subscriptions} subscriptions` }}
      </li>
    </ul>
    <p
      v-if="error"
      class="text-sm text-error"
      role="alert"
    >
      {{ error }}
    </p>
  </section>
</template>
