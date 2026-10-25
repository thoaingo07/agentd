<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { useRouter } from 'vue-router'
import { useJobsStore } from '../stores/jobs'
import { workItemRoute } from '../workItemRoute'

// /jobs/:id (old links, chat links, Run work item) opens the job's work item with that run picked.
const props = defineProps<{ id: number }>()
const jobs = useJobsStore()
const router = useRouter()
const missing = ref(false)

onMounted(async () => {
  const known = jobs.byId.get(props.id) ?? jobs.details.get(props.id)?.job
  const job = known ?? (await jobs.refresh(props.id).then(() => jobs.details.get(props.id)?.job, () => undefined))
  if (job === undefined) {
    missing.value = true
    return
  }

  await router.replace(workItemRoute(job.workItemId, job.workItemOrganization, props.id))
})
</script>

<template>
  <p class="text-sm text-muted">
    {{ missing ? `agentd has no job #${id}.` : `Opening job #${id}…` }}
  </p>
</template>
