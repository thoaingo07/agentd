<script setup lang="ts">
import { ref } from 'vue'
import type { ReviewFinding } from '../api/types'
import { AgButton } from '../components/ui'
import { severityIcon, severityLabel } from './severity'

// One finding: 🔴 blocker / 🟠 major / 🟡 minor with its area, why, the fix and the rule it breaks, the person's Keep · Edit · Drop, and Ask "why is this a problem?".
const props = defineProps<{ finding: ReviewFinding; readonly?: boolean }>()
const emit = defineEmits<{ decide: [decision: 'kept' | 'dropped' | 'edited', text?: string]; explain: [] }>()
const editing = ref(false)
const text = ref('')

function edit(): void {
  text.value = props.finding.edited ?? [props.finding.title, props.finding.detail, props.finding.suggestion && `Fix: ${props.finding.suggestion}`].filter(Boolean).join('\n')
  editing.value = true
}

function save(): void {
  if (!text.value.trim()) return
  emit('decide', 'edited', text.value.trim())
  editing.value = false
}
</script>

<template>
  <article
    class="grid scroll-mt-4 gap-1 rounded-box border border-base-300 bg-base-100 p-3 text-sm focus:outline-2 focus:outline-primary"
    :class="finding.decision === 'dropped' ? 'opacity-60' : ''"
    :data-decision="finding.decision"
    data-finding
    tabindex="-1"
  >
    <header class="flex flex-wrap items-baseline gap-2">
      <span :aria-label="severityLabel(finding.severity)">{{ severityIcon(finding.severity) }}</span>
      <strong :class="finding.decision === 'dropped' ? 'line-through' : ''">#{{ finding.number }} {{ finding.title }}</strong>
      <span
        v-if="finding.file"
        class="font-mono text-xs text-muted"
      >{{ finding.file }}{{ finding.line ? `:${finding.line}` : '' }}</span>
      <span
        v-if="finding.area"
        class="badge badge-ghost badge-sm"
        data-testid="finding-area"
      >{{ finding.area }}</span>
      <span
        v-if="finding.confidence && finding.confidence !== 'high'"
        class="ag-meta"
      >{{ finding.confidence }} confidence</span>
      <span
        v-if="finding.decision !== 'kept'"
        class="badge badge-sm"
      >{{ finding.decision }}</span>
    </header>
    <p
      v-if="finding.decision === 'edited' && !editing"
      class="whitespace-pre-wrap"
    >
      {{ finding.edited }}
    </p>
    <template v-else-if="!editing">
      <p
        v-if="finding.detail"
        class="whitespace-pre-wrap"
      >
        {{ finding.detail }}
      </p>
      <p
        v-if="finding.suggestion"
        class="whitespace-pre-wrap"
      >
        <span class="font-medium">Fix:</span> {{ finding.suggestion }}
      </p>
      <p
        v-if="finding.rule"
        class="whitespace-pre-wrap text-muted"
        data-testid="finding-rule"
      >
        <span class="font-medium">Rule:</span> {{ finding.rule }}
      </p>
    </template>
    <div
      v-if="editing"
      class="grid gap-2"
    >
      <textarea
        v-model="text"
        class="textarea w-full font-mono text-xs"
        rows="4"
        aria-label="Your text for this finding"
      />
      <div class="flex gap-2">
        <AgButton
          size="sm"
          @click="save"
        >
          Save
        </AgButton>
        <AgButton
          size="sm"
          variant="ghost"
          @click="editing = false"
        >
          Cancel
        </AgButton>
      </div>
    </div>
    <div
      v-else-if="!readonly"
      class="flex flex-wrap gap-2"
    >
      <AgButton
        size="sm"
        :variant="finding.decision === 'kept' ? 'primary' : 'outline'"
        @click="emit('decide', 'kept')"
      >
        Keep
      </AgButton>
      <AgButton
        size="sm"
        variant="outline"
        @click="edit"
      >
        Edit
      </AgButton>
      <AgButton
        size="sm"
        :variant="finding.decision === 'dropped' ? 'error' : 'outline'"
        @click="emit('decide', 'dropped')"
      >
        Drop
      </AgButton>
      <AgButton
        size="sm"
        variant="ghost"
        data-testid="explain-finding"
        @click="emit('explain')"
      >
        ❓ Why is this a problem?
      </AgButton>
    </div>
  </article>
</template>
