# agentd — Web UI

The Web UI shows every agent session in real time: what each agent is doing, which work item it
is on, and where it needs a human. You can also cancel, retry, or message an agent from it.
Chat (Discord, Telegram, … through messaging providers) remains the main conversation channel, and
messages sent from the UI are mirrored into all of the job's chat conversations.

- **Stack:** Vue 3 (`<script setup>`, TypeScript) · Vite · Vue Router · **Pinia (plain reactive
  stores)** · daisyUI 5 / Tailwind CSS 4 · base-ui-vue primitives · `@microsoft/signalr` · **Nuxt UI (pilot)**
- **Look and feel:** [Design System](../design-system/README.md)
- **Backend contract:** the **BFF** (`Agentd.Bff`); see [Clean Architecture + BFF §5.1](../architect/clean-architecture-bff.md#51-agentdbff-backend-for-frontend-browser) and [Architecture §3.9](../architect/README.md). The SPA calls only `/bff/*`, `/api/*` and `/hubs/*` on its own origin.
- **Browser security:** [Security](../security/README.md): HttpOnly cookies, antiforgery, strict CSP

---

## 1. Dependency policy

There is no data-fetching, caching, virtualization or component-kit library beyond what is
listed here. State and server data live in **Pinia setup stores** that call `fetch` directly.

| Runtime dependency | Why |
|---|---|
| `vue`, `vue-router`, `pinia` | framework, routing, state |
| `@microsoft/signalr` | live event stream (the backend protocol) |
| `base-ui-vue` | accessible headless primitives for the `Ag*` components |
| `@nuxt/ui` | **pilot (decided 2026-10-12):** Nuxt UI 4's `U*` components (Reka UI, Tailwind Variants) on the Reviews page (`ReviewsView`), to judge moving every screen to it. Imported explicitly (`@nuxt/ui/components/Button.vue`), set up by `@nuxt/ui/vite` (it brings `@tailwindcss/vite`) and `@nuxt/ui/vue-plugin`, under `<UApp>` in the dashboard. Primary color `agentd` (#42b883 as a palette in `app.css`), neutral `slate`; dark mode follows agentd's theme switch (the `dark` class, set by `theme-init.js` and `stores/ui.ts`). Needs `'unsafe-inline'` for styles (docs/security §3). Until the decision, the other screens keep daisyUI and `Ag*` |

| Dev dependency | Why |
|---|---|
| `vite`, `@vitejs/plugin-vue`, `typescript`, `vue-tsc` | build and type-check |
| `tailwindcss`, `@tailwindcss/vite`, `daisyui` | styling (compiled away; no runtime) |
| `@iconify-json/lucide` | Nuxt UI's icons, bundled at build time (no Iconify API calls) |
| `openapi-typescript` | generate `api/schema.d.ts` from the daemon's OpenAPI document (types only) |
| `vitest`, `@vue/test-utils` | unit tests for stores and components |

Adding anything else needs a note in this section explaining why.

---

## 2. Routes

| Path | View | Purpose |
|---|---|---|
| `/` | `DashboardView` | all active jobs, live |
| `/jobs/:id` | `JobView` | opens the job's work item with that run picked (`/workitems/:wi?run=:id`); kept for old and chat links |
| `/inbox`, `/inbox/:source/:id` | `InboxView` | **everything agentd sends you** ([inbox.md](../architect/inbox.md)): threads grouped Waiting on you / New / Earlier, the open thread with its question's buttons and a reply box, **Everyone** / **Mine**; `j`/`k` move, `e` marks read; the nav's **Inbox** shows how many threads wait on you |
| `/history` | `HistoryView` | finished, failed and cancelled jobs, with search and filters |
| `/workitems/:id` | `WorkItemView` | **everything about one work item on one page**: the picked run's live transcript (tool calls), diff and actions, plus the timeline across runs, conversation, PRs, plan vs actual and usage |
| `/ideas` | `IdeasView` | brainstormed ideas (`!idea`), newest first: status, repo, author, the work items they created |
| `/ideas/:id` | `IdeaView` | one idea: drafts as stories with their tasks and the choices, created work items, the whole conversation, and a box to talk to the agent |
| `/chats` | `ChatsView` | code questions (like `!chat`): ask one (every repository or one, model, effort), and every chat, newest first |
| `/chats/:id` | `ChatView` | one chat: the conversation (the agent's answers as Markdown, "thinking…" while it writes), follow-ups, **Close chat**; a chat asked here has no chat thread |
| `/prs` | `PullRequestsView` | **PR dashboard**: all open PRs across repos, with run review / fix now / monitor / hotfix |
| `/prs/:repo/:id` | `PullRequestView` | review runs & findings per reviewer, fix rounds, live trace |
| `/learnings` | `LearningsView` | approved learnings per repo, pending candidates, distill runs and Learnings PRs, and global-learning approval cards |
| `/repos` | `ReposView` | registered repositories: **kit status** (version, valid or invalid with errors, customized files, upgrade available), with **Initialize kit** / **Upgrade kit** buttons that open kit PRs |
| `/models` | `ModelsView` | model profiles: health (circuit breaker), concurrency in use, today's cost vs budget, outcomes per phase |
| `/setup` | *separate SPA* `ClientApps/setup` | first-run setup wizard (one-time setup link), [deployment.md §5a](../architect/deployment.md#5a-setup-ui-first-run-wizard-and-settings) |
| `/settings/*` | `SettingsAreaView` (Admin) | Access, Azure DevOps, Git, Models, Chat, Repositories, Artifacts; write-only secret fields (or where they come from: Key Vault, an environment variable); **Health** (doctor report); a vertical menu beside every Settings page (`SettingsLayout`); **Restart now** after saving and on General (`RestartButton`, when a supervisor restarts agentd; it lists running jobs and agent turns and asks to restart anyway) |
| `/login` | `LoginView` | SSO buttons (Microsoft, Google) from `/bff/providers`; shows `access_denied` errors |
| `/settings` | `SettingsView` | read-only config summary, theme, connection info |
| `/settings/prompts`, `/settings/prompts/:source/:sourceId` | `PromptConversationsView`, `PromptConversationView` (Admin) | the prompt log **by conversation**, grouped by kind; one conversation shows every turn like the work item Transcript (prompt and rules, `EventRow`s from `/api/prompts/{id}/transcript`, reply); **All prompts** (`/settings/prompts/all`, `PromptsView`) is the flat list ([prompt-log.md](../architect/prompt-log.md)) |

---

## 3. App shell

```
┌────────────────┬─────────────────────────────────────────────────────────────┐
│ ● agentd       │                                                             │
│                │  <router-view />                                            │
│ ▦ Dashboard    │                                                             │
│ ↺ History      │                                                             │
│ 💡 Ideas        │                                                             │
│ 💬 Chat         │                                                             │
│▐ Reviews      │                                                             │
│ 📄 Artifacts    │                                                             │
│ ⚙ Settings     │                                                             │
│                │                                                             │
│ ⚠ 2 waiting    │                                                             │
│ CPU 3% · RAM … │                                                             │
│ ● Live         │                                                ┌──────────┐ │
│ System Light Dark│                                              │ ✓ Retry … │ │  toast (ui store)
└────────────────┴────────────────────────────────────────────────└──────────┘─┘
```

- **Vertical menu** (decided 2026-10-12; replaced the top navbar), from `md` up: a sticky column on the left
  (`AppShell`):
  - a green logo dot;
  - Nuxt UI's `UNavigationMenu` (`orientation="vertical"`, `color="neutral"`) with Lucide icons. The active section is
    bold on a `base-300` background, and stays active on its own pages (`/reviews/7` → Reviews; the dashboard only on
    `/`), with `aria-current="page"`;
  - at the bottom: a **waiting counter** (a `badge-warning` that links to the dashboard filtered to
    `WaitingForHuman`), the machine's CPU/RAM/disk (links to the Host panel), a **connection indicator** (green "Live",
    amber "Reconnecting…", red "Offline") and the theme toggle (System / Light / Dark).
- **Phones:** a top bar instead: ☰ (the links in a dropdown), the logo, the short machine line and the connection
  indicator.
- Settings keeps its own vertical menu beside its pages (`SettingsLayout`).

---

## 4. Screens

### 4.1 Dashboard

```
┌ Running 3/3 ─┐ ┌ Waiting 2 ──┐ ┌ Queued 4 ──┐ ┌ Done today 7 ┐ ┌ Cost today $4.12 ┐   stats
└──────────────┘ └─────────────┘ └────────────┘ └──────────────┘ └──────────────────┘
Concurrency  ███████████░░░  3 / 3 slots                                    AgMeter

[ All | Running | Waiting | Queued | Failed ]            🔍 filter by title / WI id   AgToggleGroup

 State        Work item                       Repo     Branch                 Elapsed  Turns  Cost
 ─────────────────────────────────────────────────────────────────────────────────────────────────
 ● Running    WI-1234  Fix login redirect     agentd   ai/1234-fix-login        12m     34   $0.81
 ⚠ Waiting    WI-1240  Add audit log          api      ai/1240-audit-log        1h 3m   22   $0.55   ← row tinted warning
 ◷ Queued     WI-1251  Bump deps              web      —                        —        —    —
```

- Rows update live from the `jobs` store (state, elapsed, turns, cost). A changed cell flashes
  briefly with `bg-primary/10`.
- Clicking a row opens its work item with that run picked (`/workitems/:wi?run=:id`). A row action menu offers Open chat (one entry per provider), Open work item,
  Open PR, Cancel and Retry.
- Waiting rows sort first and are tinted `bg-warning/10`.
- **Empty state:** "No active jobs. Tag a work item with `ai-workflow` to start one." plus a
  **Run work item…** button, which opens a modal with a WI id input and calls `POST /api/workitems/{id}/run`.

### 4.2 Session (the run inside the work item page)

> Since 2026-10-10 there's no separate session page: the run's transcript, diff and actions are tabs of the work item
> page (§4.3a), and `/jobs/:id` redirects there. The layout below is the Transcript tab.

Below the header, a **phase stepper** (Design → Plan → Implement → Test → Review) shows the current
phase, loop counts (e.g. `Test ↺2`) and each phase's model profile and cost. An open gate shows
**Approve / Reject** buttons. A fourth tab, **Artifacts**, shows `design.md`, `plan.md`, the test
report, `review.md` and the retrospective. See
[workflow-and-learning.md](../architect/workflow-and-learning.md).

```
← Dashboard
WI-1234 · Fix login redirect                      ● Running   ⏱ 12m   34 turns   $0.81
agentd · ai/1234-fix-login · session 8f3c…      [Discord ↗][Telegram ↗] [Work item ↗] [PR ↗]   [Cancel] [Retry]

[ Transcript | Diff | Details ]                                                     AgTabs
┌──────────────────────────────────────────────────────────────┬───────────────────────────┐
│ Filters: [Text][Tools][Questions][State][Errors]  ⤓ Follow   │ Timeline                  │
│ ───────────────── ◷ Queued → ● Running 10:02 ─────────────── │ 10:01 Queued              │
│ Claude  I'll start by reproducing the redirect bug…          │ 10:02 Running             │
│ ▸ Bash  npm test -- login.spec.ts          ✗ exit 1   1.2s   │ 10:09 Waiting ⚠           │
│ ▸ Read  src/auth/redirect.ts                        0.1s     │ 10:14 Running             │
│ ▾ Edit  src/auth/redirect.ts                        0.2s     │                           │
│   │ - return res.redirect(req.query.next)                    │ Turns   34 / 200          │
│   │ + return res.redirect(safeNext(req.query.next))          │ ██████░░░░░░░░░░          │
│ ⚠ Question  Keep the legacy /login endpoint?                 │ Tokens  412k              │
│                            No, remove it. — tngo (Telegram) ▸│ Cost    $0.81             │
│ ─ 34 turns · 412k tokens · $0.81 ─                           │                           │
│                              [ Load earlier ]  (top)         │                           │
├──────────────────────────────────────────────────────────────┴───────────────────────────┤
│ 💬 Message the agent… (mirrored to Discord + Telegram)                            [Send] │
└──────────────────────────────────────────────────────────────────────────────────────────┘
```

**Transcript tab**

- **Event rendering** follows the design-system map (§2.4). Tool calls use `AgCollapsible`
  (collapsed by default, except failed tool results and Edit/Write, which show an inline diff).
- **Filters:** an `AgToggleGroup` of event categories. The selection is stored in the `ui` store,
  per job.
- **Follow mode:**
  - it is on by default, and the pane jumps to new events (no smooth scrolling, which can't keep up);
  - scrolling up turns it off and shows a floating **"N new events ↓"** button;
  - clicking that button or pressing `End` turns it back on.
- **Two modes**, picked by the run's state:
  - **an active run** opens on its newest **100** events (`?before=<max>&limit=100`) and streams what comes next
    via the hub. Live events are queued and applied **once per frame**, as a new array, so a busy agent renders once
    per frame and not once per event;
  - **a finished run** opens on the same newest page and doesn't stream at all;
  - when an active run finishes, the stream stops and what's shown stays.
- **Scrolling up** (both modes) loads the page before (`?before=<oldestSeq>&limit=100`) when the top comes within
  300 px (an `IntersectionObserver`), keeping the reader's place; **Load earlier** at the top does the same.
- **Every page is readable:** a job's event pages skip `agent.other` (CLI lines agentd doesn't interpret, which the
  transcript hides), and Claude Code's `system/thinking_tokens` progress ticks (many a second while it thinks) are
  never stored at all (the raw transcript file keeps them). Otherwise a page of 100 could hold nothing to show.
- **Windowing** (no virtual-list library):
  - events aren't deeply reactive (`markRaw`);
  - rows are rebuilt per change, but unchanged rows are reused as they were, so only new rows (and a tool call whose
    result just came) render again;
  - past **1000** events, the oldest are dropped from the rendered set and scrolling up brings them back;
  - large tool outputs are truncated to 200 lines, with a **Show all** link.
- **Composer:** routed like a reply in the job's chat thread (`JobMessages`, shared with chat): enabled in
  `WaitingForHuman` (an answer), `Running` (queued as the next turn), `InReview` (a fix round, like a review comment)
  and `Done` (a talk-only follow-up the job's session answers under Conversation; refused when the job has no PR or
  session). The hint says which. The text also answers an open permission request or the close-out question, as in
  chat.
- **Answer buttons:** while the job is `WaitingForHuman`, the newest question's options are buttons that send the
  option like typing it (plan approval, hand-off proposal, close-out, the agent's own choices). Older questions show
  their options as a list.

**Diff tab**

- Loads `GET /api/jobs/{id}/diff` when the tab opens. It reloads (debounced to 2s) whenever an
  `Edit`/`Write` `tool.result` arrives while the tab is visible.
- A file list on the left and a unified diff on the right. Diffs are parsed by `utils/diff.ts`
  (a small in-house unified-diff parser) and rendered by `DiffView`.

**Details tab**

- Work item fields (the description is rendered as sanitized HTML), repo, worktree path, branch,
  session ID, attempts, last error, and links.

### 4.3 History

- A table like the dashboard's, loaded with **server-side paging** (`GET /api/history?page=`).
  Filters: state, repo, date range, and a free-text search.
- A row opens the same `SessionView`. With no live events, it runs as a replay using the same
  components.

- Rows can be **grouped by work item**; the work item cell links to `WorkItemView`.

### 4.3a Work item (`/workitems/:id`)

A work item number is unique only within its Azure DevOps organization: links carry it as `?org=contoso` (every link from a job
does), and the header shows it. Without it the page shows the latest job's work item with that number. **Run work item**
takes `5613`, `contoso#5613` or the work item's link.

A work item often spans several jobs: a first run, a rework, review fix rounds, the knowledge hand-off
and the close-out (Phase 2b). This view tells its **whole story on one page**, and it keeps working
after the chat thread is deleted, because the history lives in agentd's database.

- **Header:** the work item (link to Azure DevOps), repository, the picked run's state and phase, the PRs, chat
  threads, total elapsed time, and the run's **Retry / Resume / Pause / Cancel**.
- **Run bar:** with several runs, a selector ("Run 1", "Run 2 (rework)", "… · hand-off") picks the run the
  run tabs show (`?run=<job id>`; default: the active run, else the latest), then the run's elapsed time, its current
  step (provider, model, effort), branch, session id, usage and CPU / RAM / disk. A pending **permission request**
  banner sits under it.
- **Tabs** (keys 1–6):
  - **Transcript** (the picked run): everything live, the agent's text with collapsible tool calls
    (`ToolCallCard`), steps, questions and answers, and the composer to message the agent.
  - **Diff** (the picked run): the branch against its base, refreshed after the agent edits files.
  - **Timeline:** every lifecycle step and message in order, with each **job as a section**
    ("Run 1", "Rework", "Hand-off"); a section's job link picks that run. Steps include claimed, worktree ready,
    each `set_phase` summary, plan and approval, questions and answers, pushes, PR opened, review comments and fix
    rounds, ready to complete, merged, hand-off proposal and agreement, close-out. Its pages
    (`/api/workitems/{id}/timeline`) carry only that story: everything but `agent.*`, plus each turn's
    `agent.result` and the `agent.rate_limit` usage samples (the Plan tab's usage). Live events are filtered the
    same way; the agent's output is each run's Transcript.
  - **Conversation:** the chat exactly as it happened, **both directions**: what agentd and the agent
    posted (from the outbox, with delivery status), your replies and commands, and mirrored messages.
    A composer sends a message to the active job (`SubmitDeveloperMessage`).
  - **Pull requests:** each PR with the run that opened it and its fix rounds.
  - **Details:** the picked run's attempts, plan, fix rounds, hand-off and last error, then **plan & usage**: the
    estimate against actual (time, share of the 5-hour window), and 5-hour and weekly usage over each run.
- **Live:** while a job of the work item is active, new entries stream in via the hub (subscribing to
  each of its jobs once the timeline has been read to its end; subscribing from a page in the middle would replay
  the rest of the run event by event). The timeline and the run's transcript share a job's stream: the connection store counts its
  holders, replays from the earliest seq either needs, and unsubscribes when the last one leaves.

### 4.4 Pull requests

**Dashboard (`/prs`)**

```
┌ Open PRs 14 ┐ ┌ Needs attention 4 ┐ ┌ CI failing 2 ┐ ┌ Conflicts 1 ┐ ┌ Fixing now 1 ┐
[ All | agentd | Mine | Needs attention | CI failing | Conflicts ]     Repo: [all ▾]   🔍

 Repo    PR     Title                       Author   Target   CI   Votes     Threads  Merge   agentd
 ───────────────────────────────────────────────────────────────────────────────────────────────────────
 agentd  #123   Fix login redirect (WI-1234) agentd  main     ✗    ⏳ 1/2    3 active  ✓      ● Fixing r2   [⋯]
 api     #88    Add audit log                tngo    main     ✓    ✓ 2/2    0         ⚠      👁 Monitored   [⋯]
 web     #41    Bump vite                    agentd  main     ✓    ⏳ 0/1    1 active  ✓      ✓ Reviewed    [⋯]
```

- The data comes from the `pullRequests` store (`GET /api/prs`), with live updates from `pr.*` events.
- **Needs attention** = CI failing, conflicts, "waiting for author" votes, or active threads older
  than a day.
- The row menu (`[⋯]`), for Operators: **Run review…**, **Fix now…**, **Monitor on/off**,
  **Create hotfix…**, **Open in Azure DevOps ↗**.
- **Run review** dialog (`AgModal`):
  - a checkbox list of the repo's **predefined reviewers**, from `GET /api/repos/{repo}/reviewers`
    (the kit's `.agentd/reviewers/*.md`), each showing its title, description and `appliesTo`;
  - `defaultReviewers` are preselected, and reviewers whose paths don't match the PR are greyed
    out, with the reason;
  - a toggle to **Post to PR** or **Dry run (UI only)**;
  - an optional model override, limited to the allowed profiles.
- **Fix now** dialog: an optional instruction ("make the build green; don't touch the API"), then
  `POST …/fix`.

**PR detail (`/prs/:repo/:id`)**

- **Header:** title, branches, CI, votes, merge status, monitoring toggle, and links.
- **Tabs:**
  - **Reviews:** runs by head commit, with findings grouped by reviewer and severity, each linked
    to its ADO thread and status;
  - **Fix rounds:** a timeline of triage → commits → replies, per round;
  - **Trace:** the same `EventList` as the session view, for the active review or fix job;
  - **Threads:** active and resolved, with who triggered what.

### 4.5 Settings

- Theme: System / Light / Dark (`AgToggleGroup`).
- Connection: hub URL, state, last event `seq`, and a reconnect button.
- Read-only daemon config summary (`GET /api/config`, with secrets redacted): the tag, poll
  interval, max concurrency and repositories.
- **Remembered permissions** (`GET /api/permissions/rules`): "for this job" and "always in this repo"
  approvals. Admins revoke them.

### 4.5a Resource use (2026-10-06)

- **Header:** "CPU 35% · RAM 6 GB free · disk 120 GB free" (lg+), "CPU 35% · 6 GB" below. When disk or memory is low
  it gets ⚠️ and bold text, not just colour. It links to the Host panel.
- **Host panel (Settings, everyone):** meters for CPU (cores, 1/5/15-minute load), RAM, swap and each real disk
  (ext4/xfs/btrfs/zfs/…, one per device; tmpfs, overlay and snaps left out; agentd's home marked), plus uptime. From
  `machine.details`; off Linux it's null and the panel falls back to agentd's home disk.
- **Session header:** "CPU 180% · RAM 2.1 GB · disk 450 MB" for the job's agent process tree and worktree.
- **Dashboard table:** a CPU / RAM column (xl+).
- **Data:** `GET /api/resources`, polled every 10 s by the `resources` store while a component `watch()`es it. Samples come
  from the daemon's `/proc` sampler (Linux), and stale ones (over a minute old) aren't returned.

### 4.6 Ideas (`/ideas`, `/ideas/:id`)

- **Start and talk here or in chat** (decided 2026-10-10, chat/UI parity). **New idea** on the list (text, repository
  when there are several, model, effort) calls `POST /api/ideas`: an idea started here has no chat thread (provider
  `web`) and lives only on its page. On the idea, a message box (`POST /api/ideas/{id}/messages`) is handled exactly
  like a message in its thread; for an idea that has a thread, it's also posted there ("💬 name (web): …"). Once work
  items are proposed, **✅ Create / 🚀 Create and start / ✏️ Change / 🗑 Discard** are sent as messages, like chat's
  buttons; the two that create work items are confirmed first. Model and effort apply from the next reply
  (`PUT /api/ideas/{id}/settings`). An idea without a thread has no close-out question: it gives back its checkout.
- **List:** one card per idea, newest first (no table, so it works on a phone): `#id` and title (the link), the status
  badge (Brainstorming, Proposed, Created, Discarded, Closed), then repo · author · drafts · messages · how long ago
  (the exact time on hover), and the created work items as chips linking to them.
- **Idea:** model and effort, the latest drafts (stories with their tasks and estimates), the created
  work items, and the conversation, including agentd's own notices (discarded, created, …). The agent's
  replies are Markdown (`MarkdownText`); people's messages are plain text. "thinking…" shows while the agent
  writes (`thinking` in the detail; the page re-reads every 3 s until it's done).
- **Live:** the idea routines write `idea.message` / `idea.updated` events (ids and status only,
  never the text) with no job. The `ideas` store reads them from the "all" stream and re-reads the
  list and the open idea (debounced).
- **Work item page:** "💡 born from idea #N" (`GET /api/ideas?workItem=<id>`).

---

## 5. State: Pinia stores

All stores are **setup stores** (`defineStore('x', () => { ... })`) built from `ref`, `computed`
and plain async functions. There is no caching layer. A store *is* the cache, and it is kept fresh
by SignalR.

```
          REST (fetch)                         SignalR hub
              │                                    │
              ▼                                    ▼
   ┌──────────────────┐   events   ┌───────────────────────┐
   │ jobs store       │◀──────────▶│ connection store      │
   │ jobs by id       │            │ HubConnection, status │
   └──────────────────┘            │ routes events by type │
   ┌──────────────────┐   events   │                       │
   │ events store     │◀──────────▶│                       │
   │ per-job windows  │            └───────────────────────┘
   └──────────────────┘
   ┌──────────────────┐
   │ ui store         │ theme, toasts, filters, follow mode
   └──────────────────┘
```

### 5.1 `connection`

```ts
export const useConnectionStore = defineStore('connection', () => {
  const status = ref<'connecting' | 'live' | 'reconnecting' | 'offline'>('connecting')
  const lastSeq = ref(0)
  let hub: HubConnection | null = null
  const subscriptions = new Set<string>()                 // 'all' or job ids

  async function start() {
    hub = new HubConnectionBuilder().withUrl('/hubs/events').withAutomaticReconnect().build()
    hub.on('event', (e: AgentEvent) => route(e))
    hub.onreconnecting(() => (status.value = 'reconnecting'))
    hub.onreconnected(async () => { status.value = 'live'; await resubscribeAll() })
    hub.onclose(() => (status.value = 'offline'))
    await hub.start(); status.value = 'live'
    await subscribe('all', lastSeq.value)
  }

  function route(e: AgentEvent) {
    // No global dedupe here: a per-job subscription replays events older than what the 'all'
    // stream has already delivered. Each consumer dedupes by seq against its own high-water mark.
    lastSeq.value = Math.max(lastSeq.value, e.seq)          // resume point for the 'all' stream
    useJobsStore().apply(e)                                 // skips e.seq <= job.lastSeq
    useEventsStore().append(e)                              // skips unless window loaded and e.seq > newestSeq
  }
  // subscribe(jobId, afterSeq) / unsubscribe / resubscribeAll ...
  return { status, lastSeq, start, subscribe, unsubscribe }
})
```

- The dashboard subscribes to `all`, which receives only summary events: `job.*` and `turn.result`.
  A session view additionally subscribes to its job, which receives the full event stream.
- After a reconnect, every subscription is re-sent with the latest `seq` the store has for it, and
  the hub replays anything missed.

### 5.2 `jobs`

```ts
export const useJobsStore = defineStore('jobs', () => {
  const byId = reactive(new Map<number, JobSummary>())
  const loading = ref(false)
  const error = ref<string | null>(null)

  const active = computed(() => [...byId.values()].filter(j => !isFinal(j.state)).sort(byWaitingFirst))
  const waitingCount = computed(() => active.value.filter(j => j.state === 'WaitingForHuman').length)

  async function load() { /* GET /api/dashboard → fill byId + stats (one screen-shaped BFF call) */ }
  function apply(e: AgentEvent) { /* job.state_changed / turn.result → patch byId.get(e.jobId) */ }
  async function cancel(id: number) { /* POST, optimistic state, rollback + toast on error */ }
  async function retry(id: number) { /* ... */ }
  return { byId, loading, error, active, waitingCount, load, apply, cancel, retry }
})
```

### 5.3 `events`

```ts
interface JobWindow { events: AgentEvent[]; oldestSeq: number; newestSeq: number; hasMore: boolean }

export const useEventsStore = defineStore('events', () => {
  const windows = reactive(new Map<number, JobWindow>())

  async function open(jobId: number) { /* GET /api/jobs/{id}/events?before=<max>&limit=100 → window; active: connection.subscribe(jobId, newestSeq) */ }
  function close(jobId: number) { /* unsubscribe; drop window after 5 min of not being viewed */ }
  function append(e: AgentEvent) { /* ignore if no window or e.seq <= newestSeq (dedupe); push; trim to 2000 */ }
  async function loadEarlier(jobId: number) { /* GET ?before=oldestSeq&limit=200 → unshift */ }
  return { windows, open, close, append, loadEarlier }
})
```

### 5.4 `session`

This store holds the current user from `GET /bff/user` (`name`, `roles`, `provider`), or `null` on 401. It exposes
`login(provider)`, which navigates to `/bff/login?provider=microsoft|google&returnUrl=…`, a `hasRole()` helper for showing or hiding
Operator and Admin actions (the server enforces them regardless), and `logout()`, which sends `POST /bff/logout` and then
calls `resetXsrf()`. In `Auth: None` mode, `/bff/user` returns a local pseudo-user.

### 5.5 `ui`

This store holds the theme (persisted in `localStorage` and applied to `<html data-theme>`), the
toast queue, per-job event filters, and the follow mode flag per job.

---

## 6. API layer (`src/Agentd.Web/ClientApps/shared/api/`)

| File | Content |
|---|---|
| `schema.d.ts` | generated by `openapi-typescript` from `/openapi/v1.json` (`npm run gen:api`) |
| `types.ts` | friendly aliases: `JobSummary`, `JobDetail`, `AgentEvent`, `JobState` |
| `http.ts` | `get<T>()` and `send<T>()` over `fetch`. Sends `credentials: 'same-origin'` (HttpOnly cookie auth) and adds the in-memory **antiforgery token** as `X-XSRF-TOKEN` on unsafe methods, refetching it once if it is stale. Parses JSON and throws an `ApiError { status, message }`. See [Security §2.4](../security/README.md#24-client-webhttpts). |
| `hub.ts` | the SignalR connection factory and event names |

Errors surface as a daisyUI `alert` in the affected view, plus a toast for failed actions. A `401`
sends the browser to the `/login` page with `returnUrl=<current path>`, which offers **Sign in with Microsoft / Google** (links to `/bff/login?provider=…`; see [authentication.md §7](../security/authentication.md#7-web-ui)).

---

## 7. Components

**Reusable (`components/ui/`, `Ag*`)**: see the [Design System §6](../design-system/README.md#6-component-layer).

**Component classes (`shared/styles/components.css`, decided 2026-10-14):** a run of utilities a screen repeats gets a
name, built with `@apply` in `@layer components` (`ag-pane`, `ag-list-row` + `is-active`, `ag-section-title`,
`ag-count` + `is-urgent`, `ag-meta`, `ag-message` + `is-question`), so templates say what an element is rather than
how it looks. One-off layout stays as utilities. A value that changes at run time (a dragged pane width) comes in as a
CSS variable (`:style="{ '--inbox-list': … }"`) read by a class, never as a hand-written inline style. New screens use
these classes; older screens move over as they're touched.

**Feature (`components/`)**

| Component | Purpose |
|---|---|
| `JobTable` | the dashboard and history table; columns configurable |
| `StateBadge` | job state → the badge, icon and label from the design system |
| `StatsBar` | the dashboard `stat` tiles + concurrency `AgMeter` |
| `EventList` | windowed transcript: follow mode, "N new", load earlier |
| `EventItem` | a switch on `event.type` → the specific renderer below |
| `AssistantText` | markdown-lite rendering (paragraphs, code spans and blocks); no raw HTML |
| `ToolCallCard` | `AgCollapsible` holding the tool name, args summary, status, duration and output |
| `QuestionBubble` / `ReplyBubble` | ask_developer and developer replies (daisyUI `chat`) |
| `StateDivider` | state change line |
| `TurnSummary` | turns · tokens · cost line |
| `DiffView` | a file list plus a unified diff with line numbers |
| `MessageComposer` | textarea + Send (`Ctrl+Enter`) |
| `ConnectionIndicator` | reflects the `connection.status` |

---

## 8. Keyboard shortcuts

| Key | Action |
|---|---|
| `g d` / `g h` | go to Dashboard / History |
| `j` / `k` | next / previous job row (Dashboard) |
| `Enter` | open the selected job |
| `1` `2` `3` | Transcript / Diff / Details tab |
| `End` | resume follow mode |
| `Ctrl+Enter` | send message |
| `?` | show shortcuts (modal) |

---

## 9. Security in the UI

The full policy is in **[docs/security](../security/README.md)**. The UI-facing rules:

- **Strict CSP** (`script-src 'self'`, `style-src 'self'`, no inline, no eval). The HTML shell is the
  Razor layout in `Agentd.Web` (`Views/Shared/_Layout.cshtml`). It contains no inline script or style, and
  the pre-paint theme loader is `public/theme-init.js`.
  Use the runtime-only Vue build only.
- **HttpOnly cookies only.** The antiforgery request token lives in memory (`http.ts`), and
  `resetXsrf()` is called after login and logout.
- **Login** is SSO (Microsoft or Google) through links to `/bff/login?provider=…` (GET), not a form POST, because of `form-action 'self'`. No IdP JavaScript is loaded.
- Agent output is **untrusted**. Render it as text or through the markdown-lite renderer, never
  with `v-html`. The work item description is the one exception: it is sanitized server-side
  before it is sent.
- External links (work item, PR, chat conversations) use `rel="noopener noreferrer"` and open in a new tab.
- The UI never stores tokens. Auth is a same-origin HTTP-only cookie.

---

## 10. Folder structure

```
src/Agentd.Web/                     # Razor class library + all Vue apps (one package.json)
├── Agentd.Web.csproj               # Razor SDK; -p:BuildWeb=true runs npm ci + build before dotnet build
├── Views/
│   ├── Shared/_Layout.cshtml       # <head>: theme-init + @Vite.Tags(app); no inline code (CSP)
│   └── Spa/dashboard.cshtml        # one view per app: sets ViewData["App"], renders <div id="app">
├── Controllers/SpaController.cs    # one action per app; the dashboard is "/" + client-route fallback
├── Vite/ViteHelper.cs              # reads/caches manifest.json, renders tags; dev-server mode in Development
├── WebHosting.cs                   # AddWebHosting / UseWebHosting (dev proxy of /_content/Agentd.Web → Vite)
├── package.json, vite.config.ts    # Vite backend integration; every ClientApps/<app>/main.ts is an entry
├── public/theme-init.js            # sets data-theme before first paint (external file, CSP-safe)
├── ClientApps/
│   ├── shared/                     # used by several apps
│   │   ├── styles/app.css          # Tailwind + daisyUI + agentd themes
│   │   ├── api/                    # http.ts, hub.ts, types.ts, schema.d.ts (generated)
│   │   ├── components/ui/          # Ag* reusable components (base-ui-vue + daisyUI)
│   │   ├── components/icons/       # inline SVG SFCs
│   │   └── utils/                  # diff.ts, format.ts (durations, cost), markdown-lite.ts
│   └── dashboard/                  # the agentd UI
│       ├── main.ts                 # createApp, pinia, router, connection.start()
│       ├── App.vue, router.ts
│       ├── stores/                 # session.ts, connection.ts, jobs.ts, events.ts, pullRequests.ts, ui.ts
│       ├── components/             # feature components (§7)
│       └── views/                  # DashboardView, SessionView, HistoryView, PullRequestsView, …, SettingsView
├── tests/                          # vitest: stores (event dedupe, windowing, reconnect), components
└── wwwroot/                        # Vite build output, served under /_content/Agentd.Web/ (git-ignored)
```

**Adding another SPA:** create `ClientApps/<app>/main.ts`, add `Views/Spa/<app>.cshtml` (setting
`ViewData["App"] = "<app>"`) and an action on `SpaController` with its route. Vite picks the new entry
up automatically, and `ViteHelper.Tags("<app>")` renders it.

## 11. Testing focus

- `events` store: dedupe by `seq`, the trimming window, and load-earlier merging.
- `connection` store: resubscribe with the correct `afterSeq` after a reconnect (hub mocked).
- `jobs` store: optimistic cancel and rollback.
- `diff.ts` parser: additions, deletions, renames, binary files.
