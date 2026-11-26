# Reviewing pull requests

`!review` asks an agent to review **any open pull request** of a registered repository. The findings stay in the
thread until **you** choose what gets posted to the PR.

## Start

```text
!review 3944
!review 3944 check the Helm probes and whether readiness can fail --model opus
!review https://dev.azure.com/myorg/MyProject/_git/my-repo/pullrequest/3944 --focus security
```

- **The PR:** the first word. It can be a link, `!3944` or `3944`. A link names its repository; with a number, add
  `--repo <name>` unless only one repository is registered.
- **Your instructions:** everything after the PR, passed to the reviewer.
- **Options:** `--focus security,tests` names what to look at first; `--model` and `--effort` pick the model (`!model`
  / `!effort` in the thread change it later).
- **Refused:** completed or abandoned PRs.

agentd opens **🔍 Review: PR !3944: <title>** and checks out the PR's head **read-only**.

## A branch, without a PR

```text
!review branch:feature/keyset
!review branch:feature/keyset --base release/1.2 --repo sysmin
```

agentd fetches the pushed branch, compares it with where it left its base (the repository's base branch, or
`--base`), and answers with the review's page in the web UI. When the reviewer is done it says so in the same
channel: "📝 The review of `feature/keyset` → `develop` is ready: 🔴 1 🟠 0 … <link>". The findings, keep/edit/drop,
comments and Ask are on that page (see [Web UI → Reviews](web-ui.md#reviews)).

## Your own changes, on your laptop

```bash
cd ~/src/sysmin
agentd review                 # your uncommitted changes (staged and unstaged)
agentd review --base develop  # everything since develop: your commits plus uncommitted changes
agentd review --untracked     # include new files git doesn't track yet
agentd review --model opus --effort high
```

It runs **your own `claude`** (your login, your subscription) in your repository, **read-only**, with the same rules
as the server's reviewer. It doesn't need the agentd server. The findings are printed and saved to
**`.agentd/review.md`**, so you can tell your agent "fix what's in `.agentd/review.md`" (keep that file out of git).

Then the **review page** opens in your browser, served by `agentd review` itself on `127.0.0.1` (the same page as the
web UI's Reviews): keep, edit or drop findings, click a line number to comment, and **Send to my agent**. Send
rewrites `.agentd/review.md` with only what you kept (edited ones in your words) and your comments. Only the link the
command printed opens it. `--no-open` prints the link instead of opening the browser; `--no-page` skips the page;
Ctrl+C stops (the file keeps every finding).

**`agentd review --fix`**: after Send, your `claude` fixes what you kept (edits only: it never commits or pushes),
then agentd reviews the result again and the page opens for round 2. It stops when nothing is left, when you keep
nothing, or after `--rounds` (default 3). With `--no-page`, every finding goes to the fix. `--share` comes next.

## What the reviewer looks at

Only two kinds of problems, so the review stays short:

- 🔴 **can break the app:**
  - a bug or wrong result, a crash or unhandled error, data loss;
  - a security hole (injection, missing authorization, secrets in the diff);
  - a breaking change (an API, contract, configuration key, or a migration without a safe rollback);
  - an acceptance criterion of the linked work item that isn't met.
- 🟠 **performance:** N+1 queries, unbounded loops or memory, blocking calls on hot paths, missing pagination or
  indexes for growing data.

Inside those two, it looks hard at:
- errors that are hidden, for example a `catch` that returns an empty list;
- untrusted input: SQL built from strings, unchecked redirects, or the server fetching a URL a user supplied;
- queues or retries with no limit.

A finding must be new in this change, provable (it names the code that's affected), and something the author would
fix. Style, naming, docs, missing tests and "could be cleaner" are left out of the findings. On the review page,
cleaner-code ideas appear as **suggestions** instead. The reviewer reads the code around each change and **only
reports what it could confirm**. It skips anything already raised in the PR's open comment threads.
At most 15 findings, worst first.

## Findings

```text
🔍 Review: Adds the deploy pipelines. One real bug; otherwise ready.
1. 🔴 Blocker · Readiness probe path is wrong · charts/api/values.yaml:12
   It points at /health, which never fails, so broken pods get traffic.
   Fix: use /health/ready.
2. Major · Every request re-reads the whole config file · src/Config.cs:30
   Fix: read it once at startup and cache it.
1 post all to the PR · 2 keep in chat · 3 discard · or post 1,3 / drop 2. Ask me about any finding first if you like.
```

### Searching the whole branch

On the review page, the box above the files (press `/`) searches the repository at the review's commit, not only
the changed files: **Files** finds file names (every word you type), **Text** finds lines containing your text (tick
**Match case** to be exact). A result in a changed file takes you to its diff; any other file opens read-only at the
line it was found. Esc clears the search.

### Viewing a whole file

Each changed file has **📄 View file**: the entire file at the review's commit, with the lines the change added
marked and the first change in view. **↩ Back to the diff** returns. A deleted file shows as it was before, with
the removed lines marked.

## Talk, then choose

**Keep talking:**
- "Why is #1 a problem?"
- "#2 is intended, drop it."
- "Look at the error handling in the API too."

The agent answers from the PR's code and sends a revised list when its findings change. If someone pushes new
commits, the next reply reviews the new head.

| Answer | What happens |
|---|---|
| **1** / `post` | each finding gets a short PR thread at its file and line, and **one main message** lists them all with their status |
| `post 1,3` | only those |
| `drop 2` | removes #2 and renumbers |
| **2** / `keep` | nothing is posted; the review stays in chat |
| **3** / `discard` | nothing is posted |

## On the pull request

```text
🤖 agentd review · 2 finding(s): 2 open, 0 fixed · checked at a1b2c3d

Adds the deploy pipelines. One real bug; otherwise ready.

| Severity   | Status | Finding                           | Where / What to do                              |
| 🔴 Blocker | Open   | Readiness probe path is wrong     | charts/api/values.yaml:12                       |
|            |        |                                   | Use /health/ready.                              |
| Major      | Open   | Every request re-reads the config | src/Config.cs:30                                |
|            |        |                                   | Read it once at startup and cache it.           |
```

Severity is a word; only a blocker is red. Each finding's own thread starts with its severity and title, then why and
the fix, a blank line apart. The main message is the one to follow: a finding's Status turns **Fixed** or **Closed**.

## Keep reviewing until it's fixed

After posting, the chat thread stays open and agentd **re-checks** the findings:
- **automatically,** within a couple of minutes of a **push** to the PR or a **reply** on a finding's thread, while
  findings are open (one re-check per push);
- when you say **review again** (or `recheck`) in the review's thread;
- when you run **`!review <the same PR>`**: it continues that review in its thread instead of starting a new one.

When the PR is completed or abandoned, the review ends ("🏁 PR !3944 is completed: this review is done.").

A re-check reads the new commits and people's replies on each finding's thread, then updates the PR:

| The reviewer finds | On the PR |
|---|---|
| the problem is gone (checked in the code, not just the reply) | `✅ Fixed in b7e9f01.` on its thread, the thread is **resolved**, and the main message shows **Fixed** |
| the author's reply convinced it | its reply, e.g. "Agreed: /health is the readiness path here.", and the thread is **closed** (the main message shows **Closed**) |
| still there | `Still open in b7e9f01: …` with what's still wrong (only when there's something new to say) |
| a new problem from the new commits | a new short thread, added to the main message |

The main message is edited in place: `x open, y fixed · checked at <commit>`. The chat thread gets one line:

```text
🔄 PR !3944 re-checked at b7e9f01: 1 fixed ✅, 1 open, 1 new.
```

agentd **never votes or approves**.

## Watching a PR

> **Turned off for now.** `!watch` and `!unwatch` answer that watching PRs is off, and the Reviews page has no Watch. What follows describes how it worked.

```text
!watch !3944
!watch https://dev.azure.com/myorg/MyProject/_git/my-repo/pullrequest/3944
!unwatch !3944
```

agentd opens a 👀 thread for the PR. It watches for **failed PR builds**, **merge conflicts** and **new comments**
from people it knows (comments already on the PR when you start don't count). For each, it prepares a fix and asks
in that thread before pushing anything: **1** push · **2** discard. Say **unwatch** in the thread to stop; a completed
or abandoned PR stops by itself.

How a fix round goes:
- agentd waits until nothing new happened for **5 minutes**, so one review pass is one round, and prepares at most
  **5 rounds** per PR (then it asks you to take over).
- It fixes a copy of the PR's latest commit. For conflicts it first **merges** the target branch in (never a rebase).
- The thread shows what changed and asks. **1** pushes to the PR's branch, never forced: if someone pushed meanwhile,
  the push is refused and the next change starts a new round. agentd then answers "Fixed in `abc1234`" on the comments
  it addressed, marks them fixed, and leaves a short note on the PR saying who approved it. **2** throws the fix away.
- A fix nobody answers is thrown away after **24 hours**.
