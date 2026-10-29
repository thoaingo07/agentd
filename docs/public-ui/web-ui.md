# The web dashboard

The dashboard runs inside agentd, at **http://127.0.0.1:7780** on the server. To reach it from your laptop, use
`ssh -L 7780:127.0.0.1:7780 my-server`, or Cloudflare Tunnel + Access (see [Configuration → Web access](configuration.md#web-access)).
It updates live; the dot in the header shows whether it's connected.

**Desktop app** (early): `desktop/` builds a small window for the dashboard on Linux, Windows and macOS. Add your
servers (name and URL) once and it opens the last one at start; **Servers…** in its menu switches. It runs no agentd of
its own. Installers come from the `desktop` workflow's artifacts for now ([desktop.md](../architect/desktop.md)).

## The header

- **The navigation:** Dashboard · History · Ideas · Chat · Reviews · Artifacts · Settings.
- **"N waiting":** jobs waiting for you. Click it to see them.
- **The machine's CPU, free RAM and free disk** (on phones, CPU and free RAM). It's marked ⚠️ when disk or memory
  runs low. Click it for the **Host** panel at the top of Settings: CPU with cores and load, RAM, swap, every disk
  (and which holds agentd's home), and uptime.
- **Live / Reconnecting:** the connection; it catches up by itself after a drop.
- **The theme toggle:** system, light or dark.

## Dashboard

- **Stats:** how many jobs are in each state.
- **Active jobs:** state, work item, repository, branch, phase, CPU/RAM (on wide screens) and elapsed time.
  - Jobs waiting for you are highlighted, and 🔐 *N* marks open permission requests.
  - Each row has buttons for the work item, the PR, Retry and Cancel.
- **Run work item:** start a work item by id, like `!run`.
- **Keyboard:** `j` / `k` move between rows, `Enter` opens one.

## Session (a job's page)

- **The header:**
  - state, **the current step** (e.g. `🔨 Implement · deepseek · deepseek-flash`), phase, branch, Claude session id,
    usage, and the job's CPU / RAM / disk;
  - links to the work item, the chat threads and the PR;
  - **Pause**, **Resume**, **Cancel** and **Retry**.
- **🔐 Permission banner:** when the agent asks for a command, answer with the same four choices as in chat.
- **Tabs** (`1` `2` `3`):
  - **Transcript:** everything the agent said and did, live. Tool calls fold open, and long outputs load on demand.
    Each step's start is a row (under **state**), so you can see which model did what.
  - **Diff:** what the branch changes, refreshed as the agent edits files.
  - **Details:** plan status, estimate, attempts, errors, threads.
- **The message box** sends a message to the agent, like replying in the thread.

## History

All jobs, newest first. Search by title or `WI-1234`, and filter by state, repository and date.

## Work item

Everything about one work item on one page (the dashboard and History open it; an old `/jobs/<id>` link lands here
with that run picked). The header has the run's **Pause / Resume / Cancel / Retry**, and **Hand-off** once its PR is in
review or merged (like `!handoff`); with several runs, pick one
("Run 1", "Run 2 (rework)") and the run tabs follow it. Tabs (keys 1–6):
- **Transcript:** the agent's text and tool calls, steps, questions, and a box to message the agent. It opens on the
  newest part, live while the run is active; scroll up for earlier parts. The box works like the job's chat thread:
  it answers the agent, in review it starts a fix round, and once the job is done it asks the job's agent about the
  work (the answer is under Conversation). When the job waits on a question, its choices are buttons: **✅ Approve
  plan** / **✏️ Request changes**, the hand-off's answer, and the close-out question;
- **Diff:** the run's branch against its base;
- **Timeline:** every step of every run;
- **Conversation:** chat both ways, with the provider;
- **Pull requests**;
- **Details:** the run's attempts, plan, fix rounds and last error, and the estimate vs. the actual with usage.

If the work item came from an idea, the header links to it ("💡 born from idea #N").

## Ideas

Every `!idea`: its status, repository, author, message and draft counts, and the work items it created. An idea's
page shows its model and effort, the latest drafts as stories with their tasks, and the whole conversation.
Brainstorming itself happens in chat.

## Chat

Questions about the code, like `!chat` ([Chat commands](chat.md#asking-questions-chat)): **Ask** one (every
repository or one, model, effort) and its page shows the read-only agent's answers ("thinking…" while it writes),
with a box to follow up and **Close chat**. The list shows every question, newest first, including those asked in
Discord ("in chat").

## Artifacts

Ask any agent (a job, `!chat`, an idea, a review, a review page's question) to "publish an artifact" (a report, a
diagram, an explainer) and it publishes it straight away as a page
at `/artifacts/<name>.html`; the agent replies with the link. **Artifacts** lists every page, newest first, with the
job or chat that made it. Publishing again with the same title updates the page and keeps its link. A page expires
30 days after its last update (`Artifacts:RetentionDays`); its link then says so. Anyone who can
open agentd can read them. Pages run in a sandbox: their scripts work, but can't reach agentd or send data anywhere.

## Reviews

**Reviews → Open pull requests** lists the registered repositories' active PRs, newest first, and refreshes itself
every minute (or **Refresh**). **Review** starts a review of one; when you already reviewed it, **My review** reopens
yours. A repository agentd can't read is named with the reason. (Watching a PR is turned off for now.)

**Reviews → New review**: pick a repository, then a **pull request**, a **pushed branch** (against its base, or
another branch you name) or **two commits**. agentd fetches it with its own access, pins the commits, and its
reviewer (the `review` step's model) looks for what can break the app or slow it down, with a fix for each.
**Options** set the reviewer's model and effort, a **focus** ("security, tests") and **instructions**, like
`!review --model … --effort … --focus …` and its free text.

The review page:
- the **files** on the left, the **diff** in the middle, and each **finding at its line** (🔴 can break the app,
  🟠 performance) with **Keep**, **Edit** (your wording) or **Drop**;
- **click a line number** to comment there, or **Ask** about that code ("why is this here?"); the whole change has
  its own comment and Ask box at the side. Answers come from the code at the review's head, naming files and lines,
  and show under **Questions** ("thinking…" until then). Each question is a conversation: **Ask a follow-up** under
  its answer, and the agent remembers what you discussed. **Draft a comment** asks it to write the comment for you;
  **Use as comment** on any answer lets you edit it and add it at that place;
- **To post** at the side lists exactly what Send sends: the findings you kept and your comments, which you can
  still edit or remove;
- "Reviewing…" while the reviewer works: the findings appear when it's done, and you can read and comment meanwhile.

**Send** (when it's Ready): only the findings you kept (edited ones in your words) and your comments go.
- **Post to the PR** (a PR's review): one thread per finding at its line, one per comment, and a main message with
  the list. It's under **your name** when you've connected your Azure DevOps (Settings → Your Azure DevOps),
  otherwise agentd's.
- **Fix it (push to `<branch>`)** (a PR's or a branch's review): after you confirm, an agent fixes what you kept on
  the reviewed commit, and agentd commits (as agentd) and **pushes to that same branch**: the PR picks it up. Then it
  reviews the new head, and the page links **round 2**, where you can keep fixing. The push is never forced: if
  someone pushed to the branch meanwhile, it's refused and the page says to review again. On a PR, a short note says
  what was fixed (under your name when you've connected your Azure DevOps).
- **Copy as text**: the same list as text, e.g. for an agent or a message.

**My reviews** lists the ones you started.

## Settings

- **Configuration** (Admins): the same pages as the setup wizard, to change settings after setup. Each has a
  **Test** button, and secrets show only "set · updated … by …". Saved changes apply after `agentd daemon restart`.
  - **Health**: every area checked with its saved settings (including a tiny Claude test prompt).
  - **Database**, **Azure DevOps**, **Git access** (agentd's SSH key), **Claude**, **Chat**, **Repositories** (add, test,
    or **Remove**: agentd stops picking up its work items, it isn't registered again at the next start, and job
    history is kept; like `agentd repo remove`).
  - **Service hooks**: agentd's public https address and **Connect service hooks**, which makes Azure DevOps tell agentd
    about PR and work item changes, so it reacts right away instead of on its next poll. Each project with a registered
    repository gets the PR events, each project agentd picks up work items in gets the work item events; the list shows
    how many subscriptions each project got, or why it got none (agentd's sign-in needs **Edit subscriptions** there).
    Press it again to repair them, or to move them to a new address. It applies at once, without a restart, and shows when
    the last hook came. The address must be one Azure DevOps reaches from the internet (e.g. a Cloudflare Tunnel hostname),
    not a Tailscale one.
- **System log** (Admins): agentd's own log, newest first: what it did (jobs claimed, PRs opened, …) and what went
  wrong, with filters for level, source and text, and links to the job an entry is about. Kept 14 days
  (`SystemLog:RetentionDays`).
- **Prompts** (Admins): every prompt agentd sent an agent, newest first: where it came from (with a link to the job,
  idea, chat or review), the step, model and effort, how it ended, and its first lines. Filter by source and its id,
  step, model or outcome (**running** = not finished). Open one for the whole prompt, the system rules sent with it,
  and the reply, each with **Copy**. Job, idea and review pages link to their own prompts (**Prompts**, Admins only).
- **Your Azure DevOps** (everyone): **Connect with Microsoft** once, or paste a **personal access token** (Code and
  Work Items, read & write), and agentd acts as you in Azure DevOps: commits, PRs, comments and updates for work items
  assigned to you, and the `!review` findings you post, show your name instead of agentd's. The token is stored
  encrypted and never shown again. It shows who you're connected as and the name and email your commits get
  (**Change** to set your own), flags a sign-in that needs reconnecting, and **Disconnect** removes it. Connect with
  Microsoft needs the Entra app an Admin sets up (see [Getting started](getting-started.md#3-azure-devops)); a token
  doesn't. When a job starts for a work item assigned to someone who hasn't done this, the job's thread asks them to.
- the theme;
- your session and the live connection;
- the daemon's configuration (read-only: tag, poll interval, concurrency, plan approval, review loop, chat,
  repositories);
- **Remembered permissions**: "for this job" and "always in this repo" approvals. Admins can **Revoke** them.
