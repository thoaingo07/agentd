# agentd: review sessions (web UI and `agentd review`)

> Decided 2026-10-09. One review experience, two places it runs:
> - **on the agentd server**, in the web UI (and chat): any branch, PR or commit range of a registered repository,
>   pulled with agentd's credentials and reviewed by the server's Claude;
> - **on a developer's laptop**, with `agentd review`: their uncommitted (or unpushed) changes, reviewed by **their
>   own `claude`**, on a page the CLI serves on localhost. The server isn't involved unless they `--share`.
>
> Both show the same page: the diff, agentd's findings inline (keep, edit or drop), your comments, Ask (explain this),
> and **Send**. Monitors (the PR Monitor, the system monitor) later open review sessions for the fixes they propose.

---

## 1. What a review session is

| Field | |
|---|---|
| `id` | |
| `target` | `pr` (repo + PR id), `branch` (repo + branch, against its base), `range` (repo + `base..head` commits), or `upload` (a diff sent by `agentd review --share`) |
| `base_commit`, `head_commit` | pinned when it starts, so the diff, the findings and the comments agree even if the branch moves |
| `status` | `Reviewing` → `Ready` → `Sent` (or `Closed`); `Failed` with a reason |
| `model`, `effort`, `profile` | the reviewer's (`Jobs:Steps:review`, or the request's model and effort); `profile` is the provider every turn runs on, kept from the start ([model-profiles.md §3](model-profiles.md)) |
| `summary`, `findings` | the reviewer's result: today's `ReviewFinding` (severity, file, line, title, detail, suggestion) plus the person's **decision**: `kept` (default), `dropped`, or `edited` with their text |
| `comments` | the person's own notes on a file and line (or the whole change) |
| `asks` | questions on a selection and their answers |
| `created_by`, `sent_to` | who started it; where Send delivered it (see §4) |

The diff itself isn't stored for server targets: it's recomputed from the pinned commits in the server's bare clone
(`git diff base...head`, capped at the same size as the job Diff tab). An **upload** stores its diff (and the changed
files' contents, for context), and is kept for 30 days.

`!review` on a PR keeps its chat flow (`pr_reviews`) and gets a review session alongside it, so the same review can be
worked in chat or on the page (built 2026-10-12):
- The session is pinned like a page review and linked (`pr_review_id`, one session per chat review; `chat_link`, the
  thread). It has **no reviewer of its own**: whenever the chat review is saved, `ReviewSessionService.MirrorAsync` copies
  its head (re-pinned from where it leaves its base), its latest findings (`review_session_set_findings`: they replace the
  old ones, and a finding with the same file and title keeps the decision made on the page) and its status (Reviewing →
  Reviewing, Reviewed/Kept → Ready, Posted → Sent `pr:<id>`, Discarded/Closed → Closed; a session sent from the page isn't
  moved back to Ready). The restart pickup (`ReviewSessionReviewer.ResumeAsync`) skips it: the chat review resumes
  itself (`ReviewService.ResumeAsync`, added 2026-10-14). A chat review still Reviewing with no findings and no turn
  running (a restart cut its first turn) is started again on the monitor's next pass, once per process: a fresh session
  from its saved `!review` request (instructions and focus), with a note in the thread that questions asked meanwhile
  were answered without the review.
- The chat's reply links the page; the page links the thread (**💬 From chat**).
- **Post to the PR** stays in the thread, so the PR gets the review once and the re-checks of posted findings keep running (`ReviewService.MonitorAsync`);
  the page can still Copy as text or Fix it.
- The Reviews list shows your sessions **and every review started from chat** (`!review !<pr>` and `!review branch:…`):
  the team sees those in its channel anyway. `review_session_list` returns `created_by = you OR chat_link IS NOT NULL`.

## 2. The page

Desktop: files on the left, the diff in the middle, findings and comments on the right. Phones: three tabs (Files ·
Diff · Findings), and the inline cards in the diff.

```text
┌ Reviews › sysmin · feature/keyset-chunks → develop ──────────────────────────── [ Send ▾ ] ┐
│ 12 files · +340 −120 · 🔴 2  🟠 1 · claude-opus-5-5 · high · a1b2c3d…f9e8d7c · Ready        │
├───────────────┬────────────────────────────────────────────────────┬──────────────────────┤
│ Files         │ src/Sync/BaseSyncHandler.cs                         │ Findings · 3         │
│ 🔴 BaseSync…  │   40    var page = 0;                               │ 🔴 1 Unbounded read  │
│ 🟠 Options.cs │   41  - var rows = await ReadAllAsync(table);       │    BaseSync…cs:41    │
│    Tests/…    │   41  + await foreach (var chunk in KeysetAsync(    │    Keep · Edit · Drop│
│    docs/…     │       ┌ 🔴 #1 Unbounded read of the whole table ───┐│ 🔴 2 Missing cancel… │
│               │       │ Large tables load into memory at once.     ││ 🟠 3 N+1 lookups     │
│               │       │ Fix: page by the primary key (keyset).     ││──────────────────────│
│               │       │                    [Keep] [Edit] [Drop] ✓  ││ Your comments · 1    │
│               │       └────────────────────────────────────────────┘│ 💬 Options.cs:12     │
│               │   58  + private const int ChunkSize = 5000;  💬     │    "make it config"  │
│               │                                                      │──────────────────────│
│               │  select lines → [💬 Comment] [❓ Ask]                │ ❓ Ask about the code │
└───────────────┴────────────────────────────────────────────────────┴──────────────────────┘
```

- **Findings** sit inline at their line and in the side list (worst first). Keep is the default; **Edit** rewrites the
  text you send; **Drop** removes it from Send (it stays visible, struck through).
- **Reading aids** (added 2026-10-13): `j` / `k` move focus to the next / previous finding on the page (`]` / `[`
  move between a guide's chapters). Generated files (lockfiles, minified or built output, `*.g.cs`, migration
  snapshots, `dist/`, `vendor/`) are tagged **generated** and their diff is hidden until **Show the diff**, unless
  the reviewer found something in them.
- **Search the whole branch** (added 2026-10-14): a box above the review (`/` focuses it, Esc clears) searches file
  names (**Files**) or text (**Text**, **Match case**) across the repository at the head commit. A hit in a changed file
  opens its diff (All files); any other file opens read-only below the box, at the line found. The match is marked as
  text (never HTML).
- **View file** (added 2026-10-14): every changed file's header (All files and a guided chapter's right pane) has
  **📄 View file**: the whole file at the head commit, read-only with line numbers, the lines the change added marked
  and the first one scrolled into view; **↩ Back to the diff** returns. A deleted file shows at the base commit
  (`ref=base`) with its removed lines marked. Big files are cut (it says so); a sent review can still view.
- **Resizable left panes** (added 2026-10-14): the All files tree and a guided chapter's left pane resize by dragging
  their right edge (arrow keys when the handle has focus, Shift for bigger steps, double-click for the default width).
  The width is kept per browser (`agentd.pane.review-tree`, `agentd.pane.guide-chapter`).
- **File tree** (All files, added 2026-10-14, like Plannotator's): the changed files as a tree on the left, folders
  first, a chain of single-child folders merged into one row, each folder with its summed +/- counts. A file row has its
  change letter (A/M/D/R), +/- counts, a badge for its findings (red when one is a blocker) and its comment count, and a
  **viewed** checkbox (kept per review in the browser, with an "x/y viewed" bar). Clicking a file scrolls to it; the
  row of the file in view is highlighted as you scroll. **Filter files** narrows it by path, **Collapse all** folds
  every folder, and the arrow keys move through it (Right/Left open and close folders).
- **Comment**: select lines (or a file, or nothing for the whole change) and write a note. It's sent with the kept
  findings.
- **Ask**: select code and ask ("why is this here?", "explain this flow"). The answer appears in the side panel and is
  kept with the session. On the server it has the repo and Azure DevOps context (like `!chat`); locally, your repo.
  The question's prompt also carries what agentd's reviewer already said (decided 2026-10-13): the summary, the guide's
  overview and chapters, and the guide's notes and the kept findings at the selected file (every kept finding when the
  whole change is selected), capped at 8000 characters. So "explain this chapter" or "why is this a problem?" needs no
  copying.
  Each question starts a **thread** (decided 2026-10-10): **Ask a follow-up** continues it at the same place, and the
  agent keeps the conversation (the thread's first question holds a Claude session that follow-ups `--resume`; if it
  can't be resumed, the follow-up starts a new session with the conversation so far in its prompt, and the thread
  keeps that one). One question per thread at a time: a follow-up waits until the last answer is in.
- **Prepare the comments** (decided 2026-10-10): **Draft a comment** on a thread asks its agent (same session) for
  only the comment to post, from the conversation; the draft is that thread's next answer. **Use as comment** on any
  answer opens it in an editor; **Add comment** puts it at the thread's place. The **To post** panel lists exactly
  what Send sends (kept and edited findings, then the comments), and each comment can be edited or removed there
  until the review is sent.
- **Live**: while the reviewer works the page says "Reviewing…" and checks the session every few seconds; the findings
  arrive together when the reviewer finishes (its review-findings block). The diff and comments work meanwhile.
  (Streaming findings one by one, over the SignalR hub, can come later if reviews get long.)
- **Send ▾** lists the destinations for where the session runs (§4), with a preview of the exact text that goes.
- Keyboard: `j`/`k` next/previous finding, `c` comment, `a` ask, `x` drop, `e` edit.

The same Vue app (`ClientApps/review`) serves both places; only its API base differs (`/api/reviews/<id>` on the
server, the CLI's `/api/review` locally).

## 2a. Guided review (decided 2026-10-12)

Inspired by Plannotator's Guided Review and Diffity's agent comments: the reviewer doesn't only find problems, it walks
the developer through the change, and they can ask about anything.

- **The guide.** After the `review-findings` block, the reviewer writes a `review-guide` block
  (`ReviewSessionReviewer.GuideRequest`):
  - `overview`: what the change does and how it fits together;
  - `chapters` by importance: the heart of the change first, then its consequences, then the glue (wiring, config,
    tests, docs). Each has a `title`, `why` it matters, and its `files` in reading order, each with a one-line `summary`;
  - `notes`: what non-obvious lines do and why (explanations, not problems);
  - `suggestions`: optional improvements (clearer, simpler, safer later). Never a finding again: a finding is a
    real problem in one of the rubric's areas (§3).
  - `callouts` (added 2026-10-13, from pi-review's "human reviewer callouts"): heads-ups that aren't problems, each a
    `kind` and a one-sentence `detail`: `migration`, `dependency`, `auth`, `contract`, `destructive`,
    `feature-flag` or `config`. Fit keeps the known kinds with a detail, once each, at most 8. The overview shows them
    as **Heads-up for you**.
- **Fitted to the change** (`ReviewGuides.Fit`): every changed file sits in exactly one chapter (the first that names
  it); files that didn't change are dropped; files the reviewer left out go to **Everything else**; notes stay only on
  changed files. A missing or unreadable guide never fails the review: the page falls back to the file list.
- **Stored** whole on the session (`review_sessions.guide`, `review_session_set_guide`) and served with it
  (`ReviewSessionVm.guide`). Each chapter also has an `attention` (`core`: read closely, `skim`; Everything else is
  `skim`) and up to five `focus` points ("While reading, check"); the guide has `before` / `after`; a note can be
  `critical` (a spot that needs care).
- **The page** (`GuidedReview`, after Diffity's guide and Plannotator's Guided Review; decided 2026-10-12: one chapter at
  a time, simpler than one long scroll). With a guide the page opens on **Guided** (`Guided | All files`):

  ```text
  step strip 0 1 2 3 (● needs care, ✓ reviewed) · 1 of 3 chapters reviewed            ┌ Suggestions ┐
  step 0: What this change does · Before | After · Heads-up · chapter cards · [Start]  │ Findings    │
  step n (decided 2026-10-14, like Plannotator's guided review):                        │ To post     │
  The overview's first sentence (the change's headline)                                 │ Ask         │
  the rest of the overview, muted · 3 chapters · from agentd · <model>                  │             │
  ┌ Chapter title             ⌃ ┬ the picked file's summary                          ┐ │             │
  │ 02 / 03 ☐ Reviewed · Core   │ src/export/export-writer.ts +148 -31              │ │             │
  │ why it matters, check: • …  │ ── 40 unmodified lines ─────────────────────────  │ │             │
  │ [Explain this chapter]      │ 41  export async function …                       │ │             │
  │ ⌄ src/export        +192 -31│▌42  - removed line (red, left accent)             │ │             │
  │   M export-writer.ts ① +148 │▌42  + added line (green, left accent)             │ │             │
  │   A export-writer.test.ts   │ ── 6 unmodified lines (click: show) ────────────  │ │             │
  │ [Mark reviewed and continue]│ 💡/⚠️ notes, findings and comments at their lines  │ │             │
  └─────────────────────────────┴───────────────────────────────────────────────────┘ └─────────────┘
  ```

  A chapter is two panes (stacked on narrow screens). The left pane has its story, a **Reviewed** checkbox (marks or
  unmarks it without moving on; **Mark reviewed and continue** still moves to the next) and its files as a tree, the
  same `ReviewFileTree` as All files in `bare` mode (no filter or viewed boxes). The right pane shows one file at a
  time, the one picked in the tree (the first at the start), with `DiffFileReview` in its `guided` look: the gap before
  each hunk as "N unmodified lines" (from its header) and unchanged runs of 8+ lines folded to 3 on each side until
  clicked (lines with notes, findings or comments never fold). Reviewed chapters are remembered in the browser
  (`agentd.guide.<id>`); `]` / `[` move between chapters. Suggestions sit apart from findings and aren't posted.
  Comments, Ask and decisions work as in All files.

Delivery (one PR each, under 1000 lines):
1. The guide on the server: the reviewer asks for it, agentd checks and fits it, stores and serves it.
2. The page: a **Guided** view, the default when there's a guide. Chapters replace the file list; each shows its
   overview, the file summaries and the real diffs, with 💡 notes and findings inline (Nuxt UI).
3. Suggestions (done 2026-10-13): shown apart from findings, off the PR unless kept. **Keep** adds the suggestion as
   your comment at its place (`✨ Suggestion: <title>`, its detail and its suggested change), so Send posts it and Fix
   it applies it like any comment, and you can edit or remove it there. **Undo** removes that comment. No new storage:
   the page knows a suggestion is kept by the comment at its place starting with its title.
4. Ask, made easier (done 2026-10-13): **Explain this chapter** in a chapter's story column, **Explain this file** on
   each file's header, and **Why is this a problem?** on each finding. Each asks a ready-made question through Ask,
   the whole change, the file, or the finding's line. The answer is a normal thread in Questions (scrolled into
   view), and the agent already has the guide and the findings in its prompt (§2, Ask). Hidden once the review is
   Sent or Closed.
5. A chat `!review` gets the guide too (done 2026-10-13). When the review has a page, its first prompt asks for the
   guide (`ReviewSessionReviewer.GuideAsk`, the same request as a page review). Any reply with a `review-guide`
   block updates the page's guide, fitted to the session's pinned change (`ReviewSessionService.MirrorGuideAsync`).
   The block is stripped from what the thread shows (`ReviewGuides.Strip`). Without a page, nothing changes.
   Still to come: keyboard navigation between findings (`]` / `[` already move between chapters), and generated
   files hidden.

## 3. On the server

**Start** from:
- **Web UI → Reviews → Open pull requests**: every registered repository's active PRs, newest first, with **Review**
  (or **My review** / **Review again** when you already reviewed it). `GET /api/reviews/pull-requests` reads them with
  agentd's identity, all repositories in parallel; `OpenPullRequests` keeps each repository's list one minute (one
  shared read for parallel callers, a failed read retried next time), and a repository that can't be read is named
  with why. The page re-reads every minute while it's shown and the tab is visible;
- **Web UI → Reviews → New review**: pick a repository, then a PR, a branch (against its base, or a branch you
  choose), or two commits;
- **chat**: `!review !3944` (today) or `!review branch:feature-x [--base develop]`;
- **a job's page**: "Review this branch" (its work so far).

**The pipeline:**
1. `git fetch` in the repository's bare clone (agentd's SSH key), resolve and pin `base` and `head`.
   A PR's `head` is the source commit of its latest push (its last iteration), not `lastMergeSourceCommit`: Azure DevOps
   stops recomputing the merge while a PR has conflicts, so that commit stays behind every later push (fixed
   2026-11-02, after a release PR with conflicts was re-checked at an old commit).
2. A read-only checkout of `head` (`worktrees/<repo>/review-<id>`), as `!review` does today.
3. The reviewer turn: the server's Claude (or the review step's profile) with `ReviewRules`, the diff, and the repository's `AGENTS.md` (or
   `CLAUDE.md`) and the `AGENTS.md` (or `CLAUDE.md`) of the folders the change touches, from the base commit, in the prompt ([ai-sdlc-kit.md §3.1](ai-sdlc-kit.md); `.agentd/` rules
   come with the kit). For a PR, the prompt also has its description and the open comment threads ("already raised,
   don't repeat them"). A chat `!review`, the review page and the reviewer account on the PR build this from the same
   code (`PullRequestReviewContext`, decided 2026-10-29), so they review alike; only the request line and where the
   findings go differ. Findings arrive as JSON (today's format) and stream into the session. A review turn (chat
   `!review` or page) may take 150 agent turns (`ClaudeBrainstormAgent.ReviewMaxTurns`; other thread turns keep 40). If
   it still runs out, the same session gets one short follow-up (5 turns) asking for the findings it has verified, so
   the work isn't lost; a failure then says it ran out of turns (raised 2026-11-05, after large PRs at max effort
   failed every review at 40). A chat review whose PR is completed or abandoned before it's posted (still Reviewing, or
   Reviewed and waiting for a choice) is closed by the review monitor with its checkout, like a posted one (fixed
   2026-11-05: one stayed Reviewing for hours after its PR was abandoned). What it's measured against
   (added 2026-10-12, the same for a chat `!review`):
   - **the team's review guide**: `ReviewRules` has the reviewer read `docs/reviewers/README.md` first when the
     repository has one, with the files it points to; a requirement it states counts as a finding (area
     `conventions`), even where the rubric's areas would leave it out;
   - **the repository's review rules** (added 2026-10-24): `.agentd/reviewers/general.md` and one file per area
     (`security.md`, `performance.md`, …) from the base commit, at most 16 KB together (`ReviewRubric.ForReviewAsync`);
     a requirement they state is a finding with the file in `rule`;
   - **the work items** (`ReviewWorkItems`): a PR's linked work items, or the one its branch names
     (`ai/5617-…`, `feature/5617-…`) when it links none, at most three, each with its type, acceptance criteria and
     description; a **Task's parent user story** comes right after it (once, even for several tasks). Two commits get
     none.
4. `Ready`. The checkout stays until the session is Sent or Closed (Ask uses it), then it's removed.

At most two reviews run at once (`ReviewSessionReviewer.MaxConcurrent`). A session left `Reviewing` by a restart is
started again by the review monitor's next pass. A usage limit, an unreadable reply or an error makes it `Failed`
with the reason shown on the page.

**The rubric** (`Application/Reviews/ReviewRubric.cs`, revised 2026-10-24; it was two kinds, `breaks` and
`performance`, in the Claude runner's instructions): the same text for every runner and model, in `ReviewRules`.
- **Areas:** `correctness` (bugs, crashes, data loss, silent failure, breaking changes, unmet acceptance criteria),
  `security` (injection, missing authorization, secrets, unchecked redirects, SSRF, unsafe deserialization, weak
  crypto, risky dependencies), `performance` (N+1, unbounded loops or results, blocking calls, missing paging or
  indexes), `reliability` (no timeouts, unbounded retries or fan-out, races, leaks, migrations without a safe rollback),
  `tests` (new behavior no test would catch, a fix with no regression test, a test that can't fail) and `conventions`
  (a requirement the repository states in `AGENTS.md` or its review rules, quoted in `rule`).
- **Severity:** `blocker` (breaks the app, a security hole, data loss or a broken stated rule: fix before merging),
  `major` (a real problem that doesn't break the app today) or `minor` (a small fix the author would want: at most 5,
  never style). In chat and on the PR it's a word, `🔴 Blocker`, `Major` or `Minor`: only a blocker gets an icon, so the
  colour isn't the only cue (changed 2026-11-25; the page keeps its own badges).
- **Confidence:** `high` (confirmed in the code), `medium` (likely; the default) or `low` (blockers only, worth a
  person's look). The PR and chat show it when it isn't high.
- **What qualifies** (from [pi-review](https://github.com/earendil-works/pi-review/blob/main/review.ts)'s rubric, kept):
  introduced by this change, provable (name the affected code), unintended, and one problem the author would fix; how
  to write it: why and when, not overstated, the most relevant line, a concrete fix.
- **Older reviews** keep their stored `breaks` and `performance`: they read as blocker and major, and a reply in the old
  shape is accepted the same way (`ReviewFindings.Normalize`).

Cleaner-code points (duplication, needless helpers, checks that hide programming errors) go to the guide's
suggestions (`CleanCodeSuggestions`), never to the findings.

Who may start one: anyone signed in to the web UI (or allowed in chat), for registered repositories.

## 4. Send: where the feedback goes

| Session | Destinations |
|---|---|
| a **PR** | **Post to the PR**: the kept findings and comments as PR threads plus the main message (today's `!review` posting), under **your name** when you've connected your Azure DevOps (`ado-user-delegation.md`); **Fix it**: fixes pushed to the PR's own branch, then round 2 |
| a **branch** | **Fix it**: fixes pushed to that branch, then round 2; **Copy as text** |
| a **range** | **Copy as text** |
| an **agentd job's branch** | **Send to the job's agent**: a fix round in its session (today's flow for PR comments) |
| an **upload** (`--share`) | **Back to my laptop**: the CLI that shared it picks it up (§5); **Copy as text** |

The text sent is the same everywhere: the kept and edited findings (worst first, with file:line and the fix), then
the comments, each with its location.

**The main message on the PR** lists each finding in a table: **Severity** and **Status** (Open, Fixed or Closed) in
words, the title, and **Where / What to do**: `file:line`, then the fix cut to one cell below it (the thread has all of
it). Added 2026-10-29; since 2026-11-25 there's no legend, and `file:line` is plain text instead of a link to the thread,
since Azure DevOps opens a comment's links in a new tab. Each finding's own thread is its severity and title, then why,
the fix and the rule, a blank line apart.

**Resolving on the PR** (added 2026-10-14): a post with no findings resolves its main message as it's posted (status
Fixed, "Resolved" in Azure DevOps; your comments stay active). A chat `!review`'s re-check resolves each fixed or
closed finding's thread, and once none is open it adds "all resolved ✅" to the main message and resolves it too; a
finding open again in a later re-check sets both active again.

**How a re-check answers** (added 2026-10-29): a fixed finding gets "✅ Fixed in `abc1234`." with a short, encouraging
thank-you naming what the change got right. A push-back closes a finding only once the reviewer has validated the reason in
the code, callers, tests or docs (a reason it can't confirm doesn't hold); it then thanks the author and says why the
reasoning holds ("👍 …"), and the thread is set to Resolved, like a fix. Otherwise the finding stays open and the reply says respectfully why, with the evidence
(`path:line`, the code) and what would resolve it. An open finding gets a reply only when someone replied on its thread
or the new commits changed its file (any commit, for a finding about the whole change): a push that didn't try to fix it
leaves its thread alone (added 2026-10-29). Findings and replies are Markdown: identifiers, paths, commands and
config keys in backticks, code of more than one line in a fenced block (kept as lines on the thread; inline in the main
message's table).

**A page's Send is re-checked too** (added 2026-10-14): a Send to a PR with findings is kept
(`agentd.review_session_posts`: each finding with its thread and status, the main message's thread, the PR head, the
replies seen, and the re-checks so far). On each review monitor pass (`ReviewSessionRechecker`), a new PR head or a new
reply on a finding's thread or on the main message, while one is open, gets one agent turn on a checkout of the new head (a fresh session, given
each finding's text and the replies), then the same update of the PR as a chat `!review` (`PostedRechecks`: replies and
statuses, threads for new findings, the main message edited and resolved or reopened, and replies on it answered in its
thread: the `review-recheck` block's `answer`), under the reviewer's own Azure
DevOps identity when they connected it. A reply without a readable `review-recheck` block is noted and waits for the next
push. A completed or abandoned PR ends it. The page shows **On PR !n**: each posted finding's status and the re-checks. A
session started from a chat `!review` is posted and re-checked from its thread, never twice.

## 5. `agentd review` on a laptop (the developer's own Claude)

```bash
agentd review                 # uncommitted changes (staged + unstaged), against HEAD
agentd review --base develop  # everything since develop: commits on the branch + uncommitted
agentd review --fix           # after Send, let my claude fix it, then review the result again
agentd review --share         # also put the session on the agentd server (needs `agentd login`)
```

1. **Collect**: `git diff` against the base (untracked files included with `--untracked`), and the changed files'
   contents for context. Nothing leaves the laptop.
2. **Review with your `claude`**: the CLI runs your installed Claude Code in the repository, read-only:
   `claude -p "<review prompt + diff>" --output-format json --permission-mode plan --allowedTools Read,Grep,Glob,Bash(git log:*),Bash(git show:*)`,
   with the same `ReviewRules` and the repo's `AGENTS.md` / `.agentd/` rules. It uses **your** login and
   subscription. Findings come back as the same JSON.
3. **Serve the page**: an in-process Kestrel on `127.0.0.1` and a random port, with a one-time token in the URL, and
   the same CSP as the web UI. It opens your browser; `--no-open` prints the URL. The session lives in
   `.agentd/reviews/<id>.json` while it runs.
4. **Ask** runs your `claude` too (read-only, in the repo).
5. **Send**:
   - **default**: the feedback is printed and written to `.agentd/review.md`; tell your agent "fix what's in
     `.agentd/review.md`". The CLI exits.
   - **`--fix`**: the CLI runs your `claude` in the repository with the feedback (`--permission-mode acceptEdits`,
     edits only, no commits or pushes), then re-collects the diff and reviews again: the page shows round 2. It warns
     first if the tree has changes it would mix with (it suggests a commit or stash).
6. **`--share`** uploads the session (the diff, the context files, the findings and comments; never the rest of the
   repo) so you can continue in the web UI on another device. Send from the web UI comes back to the waiting CLI
   (it long-polls the session) and is handled as above.

`agentd login <url>` (once) is only for `--share`. On the tailnet the server knows who you are (Tailscale identity),
so there's nothing to paste.

The CLI carries the page (the `review` app from Agentd.Web's build, embedded in the single-file binary) and the review
prompt, so a local review and a server review behave the same.

## 6. API

Server (`/api`, signed in, antiforgery on writes):

| | |
|---|---|
| `POST /api/reviews` | start: `{ repo, target: { pr } | { branch, base? } | { base, head }, model?, effort?, focus?, instructions? }` → the session. Model and effort override the `review` step's defaults; focus and instructions (like `!review --focus` and its free text, decided 2026-10-10) are kept on the session (`review_session_set_brief`), so a review resumed after a restart is asked the same |
| `GET /api/reviews` · `GET /api/reviews/{id}` | list (mine, recent) · one session: target, commits, summary, findings with decisions, comments, asks, status |
| `GET /api/reviews/{id}/diff` | the unified diff and file list (pinned commits) |
| `GET /api/reviews/{id}/search?q=&kind=file\|text&ignoreCase=&limit=` | the whole repository at the head commit, not just the diff: file paths containing every word (`git ls-tree`), or lines containing the text literally (`git grep --fixed-strings`, binary files skipped, 20 a file, 200 at most) with a snippet and the match's position (`IBranchSearch`, Infrastructure.Git) |
| `GET /api/reviews/{id}/file?path=&ref=head\|base` | one file, read-only, at the head commit (or the base, for a deleted file): cut at 512 KB, not read past 8 MB, binary not shown; the path is checked (no `..`, absolute or option-like paths) and read as `<commit>:<path>` |
| `PUT /api/reviews/{id}/findings/{n}` | `{ decision: kept | dropped | edited, text? }` |
| `POST /api/reviews/{id}/comments` · `PUT …/comments/{c}` · `DELETE …/comments/{c}` | `{ file?, line?, endLine?, text }` (PUT: `{ text }`; only its author, until Sent) |
| `POST /api/reviews/{id}/asks` | `{ file?, line?, endLine?, question }` → the answer (streamed on the hub) |
| `POST /api/reviews/{id}/asks/{threadId}/follow-ups` | `{ text }` → a follow-up in that thread (202); 409 while its last question waits for the answer |
| `POST /api/reviews/{id}/asks/{threadId}/draft` | → a follow-up asking for the comment to post (202); the draft is its answer; 409 like a follow-up |
| `POST /api/reviews/{id}/send` | `{ destination }` → what happened |
| `POST /api/reviews/uploads` | `agentd review --share`: `{ repo?, base, diff, files[], findings, comments }` |

The local CLI serves the same shapes under `/api/review` (one session), so the page code is shared.

## 7. Storage

`agentd.review_sessions` (the fields in §1; findings, decisions and the summary as `jsonb`), `review_comments`,
`review_asks`, and `review_uploads` (the uploaded diff and files, with an expiry). Routines in `Routines/review/`
with integration tests, including parallel callers for decisions and comments on the same session.

## 8. Security

- Server: the same sign-in, roles and antiforgery as the rest of the web UI. Uploads are size-capped (diff and files)
  and expire.
- Local: bound to 127.0.0.1 only, a random port, a one-time token (cookie after the first load), no CORS. The
  reviewer and Ask run read-only; only `--fix` edits, and never commits or pushes.
- Neither path gives the reviewer any agentd secret: locally it's the developer's own Claude; on the server the
  reviewer's environment is the agents' (no daemon secrets), as today.

## 9. Delivery (PRs under 1000 lines each)

1. **Sessions on the server**: the schema and routines, `ReviewSessionService` (start, pin, diff, decisions,
   comments), the API without the reviewer.
2. **The reviewer and the page**: the reviewer turn streaming findings; `ClientApps/review` (files, diff, inline
   findings, keep/edit/drop, comments, live).
3. **Ask, chat entry and Reviews list**: Ask on a selection, `!review branch:…`, Web UI → Reviews.
4. **`agentd review`**:
   - 4a: collect, your `claude` reviewer, the findings printed and written to `.agentd/review.md`
     (`Host/Cli/Review/LocalReview.cs`, `ReviewCommand`);
   - 4b: the local server and the embedded page, Send to `.agentd/review.md` (`LocalReviewServer`,
     `LocalReviewSession`, `ClientApps/review`: the dashboard's `ReviewView` plus a Send bar). One local session,
     id 1, in memory; the same JSON shapes as `/api/reviews`, so the page code is shared.
5. **`--fix` rounds and `--share`**:
   - 5a: `--fix [--rounds N]`: review → page → Send → your claude fixes (`--permission-mode acceptEdits`, edits and
     read-only git only) → review again, a new page each round (`LocalReview.FixAsync`, the loop in `ReviewCommand`);
   - 5b: `--share`.
6. **Send on the server**:
   - 6a: Post to the PR (under the reviewer's name when connected: the on-behalf-of part 3b; `ReviewSessionSend`)
     and Copy as text; the shared text is `ReviewFeedback`, also what `agentd review` sends;
   - 6b: Fix it (`ReviewSessionFixer`): a `ReviewFix` turn (the only thread turn that may edit: `acceptEdits`, no commit
     or push tools) on a checkout of the reviewed commit, agentd commits as agentd (with the repository's git hooks: one that
     refuses gives the fixer one more turn with its output, [ai-sdlc-kit.md](ai-sdlc-kit.md) §3.2) and pushes `HEAD:refs/heads/<branch>`
     (never forced, so a branch that moved on refuses it), then starts the next review of the PR or branch. Progress
     is the session's `sent_to`: `fix:running`, `fix:<next review>:<commit>`, `fix:nochange`, `fix:failed` (+ error).
     Decided 2026-10-10: fixes go to the PR's own branch, round after round, not to a separate fix PR.
   - later: Send to an agentd job's agent (a fix round in its session).

The PR Monitor and the system monitor come after, opening sessions for the fixes they propose.

## 10. The cross-check: reviewers on other models before a job's PR (added 2026-10-24)

A job's coder can't be the only check on its work: a reviewer on the same model tends to agree with it. With
`Jobs:CrossCheck` on, a job's `finish` is checked by reviewers on **other** models before agentd pushes and opens the PR
(`Application/Reviews/CrossCheck.cs`, called by `FinishWorkHandler`):

1. **When:** the job's first PR only. A fix round on an open PR and the hand-off's knowledge PR skip it (their PR is
   reviewed on Azure DevOps).
2. **What:** the job's committed work, from where it left the base branch (`merge-base origin/<base> HEAD`) to its
   `HEAD`, as a range review session per reviewer (`created_by` `agentd`; each on the Reviews page by its link). Every
   reviewer runs in parallel with its own `Model`, `Effort` and `Profile` (§3 and [model-profiles.md](model-profiles.md)),
   the rubric and the target branch's `AGENTS.md` and review rules. The work item is named in the instructions.
3. **Merge (no model):** the same file, area and a line within 3 is one finding, listed with every reviewer who
   reported it and the worst severity; two reviewers agreeing makes it high confidence. Blockers first.
4. **Gate:** any blocker sends `finish` back to the coder (`cross_check`, like unread messages: the blockers with
   where, why, the fix and the rule). The coder fixes and calls `finish` again, or says in the PR description why a
   blocker is wrong. At most `MaxRounds` (2) times; after that the PR opens anyway.
5. **The PR description** gets a **Cross-check** section: who reviewed (linked), the round, the merged findings as a
   table, and "the developer decides" for blockers still open. A reviewer that fails or doesn't finish within `Timeout`
   is named; with none left, the section says the cross-check didn't run, and the PR still opens.
6. **The job thread** hears each round: who reviews, and how many blockers went back.

```jsonc
"Jobs": {
  "Steps": { "implement": { "Model": "claude-opus-5-5" } },
  "CrossCheck": {
    "Enabled": true,
    "Reviewers": [ { "Profile": "deepseek" }, { "Model": "claude-sonnet-5-5" } ],
    "MaxRounds": 2,
    "Timeout": "00:12:00"   // under the agent's MCP tool timeout (15 minutes): finish waits for it
  }
}
```

Startup fails when it's on with no reviewers, a reviewer names an unknown profile, or a reviewer is the implement
step's own profile and model. Rounds are counted per job in the process, so a restart may give a job extra rounds,
never fewer checks.

## 11. The reviewer account: review on request (added 2026-10-25)

A person adds agentd's **reviewer account** to a pull request as a reviewer, the way they'd add a colleague; agentd
reviews it as that account, and keeps reviewing it while the PR is active. No branch policy is needed.

**The account, per organization.** `Agentd:AzureDevOps:Organizations:<org>:Reviewer` holds a service principal (`TenantId`,
`ClientId`, and the `…:Reviewer:ClientSecret` secret) or a dedicated user's PAT (`Auth: Pat`, the `…:Reviewer:Pat` secret).
It's separate from agentd's own sign-in: it needs only Read and Contribute to pull requests, and it never pushes or
approves. The default organization can have one too (an entry with `Auth` left out, which keeps its sign-in above).

**Signing in as it.** Calls run as the reviewer account only inside an `AdoReviewer` scope: `OrganizationAuthProvider`
then signs in with the organization's reviewer account and never with agentd's own, so a missing account fails instead of
posting under another name. A person's delegated token (`AdoActor`) never applies inside it. `IReviewerAccounts` lists the
organizations with one and learns who each is (`connectionData`, as it), which is how agentd finds the PRs it's added to.
A chat `!review` posts its findings and re-check replies the same way when the PR's organization has a reviewer account,
so the PR shows one reviewer's name whichever way the review was asked for; without one, it posts as agentd (decided
2026-11-05, after a chat review's 19 comments went up under the operator's own `az` login).

**Built so far:** the settings, the scope, `TestReviewerAsync` and a `agentd doctor` line per account (R1, #241); the
Settings form: Azure DevOps → Other organizations → **A reviewer account**, with **Test the reviewer account** (R1b);
reviewing on request (R2, #243); following the PR until it closes (R3).

**Reviewing on request (R2).** `ReviewOnRequest`, on each review monitor pass (2 minutes): for each organization with a
reviewer account, the active PRs that list it as a reviewer (`searchCriteria.reviewerId`, across the organization's
projects; drafts wait until they're published). A PR in a registered repository that the account hasn't reviewed yet gets
a review session (`created_by = agentd-reviewer`, the review step's model), and once it's ready the findings and the main
message are posted as the account's threads (`ReviewSessionSend` inside the `AdoReviewer` scope; without it, the post is
refused rather than made as agentd). Its vote is **waiting for the author** (-5) while any finding is open, and
**approved** (10) once none is: nothing found, or each fixed or closed (changed 2026-10-29; it used to vote only on
blockers and never approve). With each vote it posts the PR status `agentd/review` (failed, "2 open finding(s)", or
succeeded, "No open findings") on the reviewed push's iteration, so a **Status check** branch policy can require it
(with "reset on new changes", a push waits for the next review). Its approval counts toward a "minimum number of
reviewers" policy like anyone's. The Send is kept, so `ReviewSessionRechecker` re-checks it after each push and each
reply, as the account, and sets the vote and status again. When it starts, the account posts a notice thread ("👀
**Reviewing this PR** at `abc1234`. My findings will be here in a few minutes."), resolved once the review is posted, or
answered "⚠️ The review didn't finish" when it fails; a re-check after new commits starts with "🔄 **New commits**:
re-checking at `def5678`" on the main message (added 2026-10-29). A review a restart left unsent is sent on the next pass; a failed one is tried again on
a new push. A re-check whose updates to the PR fail doesn't count as done (changed 2026-11-04): a finding keeps its status unless its
reply and thread status reached the PR, the head stays, and it's tried again 15 minutes later, at most 3 tries for a head; then it moves on, with the
failure in the history. While the account can't sign in, no agent turn is spent. A PR in a repository agentd doesn't know is logged once.

**Following the PR (R3).** The reviewer account's review is kept even when it found nothing, and `ReviewSessionRechecker`
treats it apart from a person's Send:
- **Pushes settle first.** A new head is reviewed once it has stayed the PR's head for 5 minutes (`Agentd:Jobs:ReviewQuietPeriod`,
  configurable since 2026-11-25, checked on each `Agentd:Jobs:ReviewPollInterval` pass,
  timed from the pass that first saw it, in memory: a restart waits again), so a burst of pushes is reviewed once, at its
  last commit. A reply on a finding's thread or on the main message is answered on the next pass, even once everything's
  resolved.
- **New commits after everything's resolved.** A person's Send stops at "all resolved"; the account's review keeps going:
  the agent is told every finding is resolved and to review what the new commits change, and a new problem gets its thread,
  reopens the main message and sets the vote back to waiting for the author (and the status to failed).
- **A closing summary.** When the PR completes, the account posts a closed thread: `🏁 Review finished · the PR completed
  with 3 finding(s): 2 fixed, 1 closed, none open · re-checked 4 time(s), last at abc1234.` An abandoned PR just ends it.
