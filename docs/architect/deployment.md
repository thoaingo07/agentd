# agentd — Deployment: a standalone VPS that works on any repo

**Goal:** install agentd on **any Linux VPS** (or workstation), configure it in the browser (a
first-run **setup wizard**), add **any repository** by URL, and let it work unattended. There's no source checkout, no Aspire, and nothing tied to one developer machine.

The shape is inspired by [NetClaw](https://github.com/netclaw-dev/netclaw): **one `agentd` binary**
with a daemon and a CLI, a **config home** (`~/.agentd`), **`init` / `doctor`**, **encrypted
secrets**, a **systemd** user service, a **Docker** image, and **releases with `update`**.

Related: [Architecture](README.md) · [Data access](data-access.md) · [Model profiles](model-profiles.md) ·
[Security](../security/README.md) · [SSO](../security/authentication.md) · [Plan: Phase 1b](../plan/phase-01b-portable-distribution/README.md)

---

## 1. One binary: daemon + CLI

`agentd` is a single self-contained executable. The daemon is the Host, and every other verb is a
CLI command that talks to the daemon over a **Unix domain socket** (`~/.agentd/run/agentd.sock`).
Where the daemon isn't needed, the CLI talks to PostgreSQL through the Application layer.

How it's built (T1b.1):
- **A separate, tiny Kestrel** inside the daemon (`ControlSocket`) listens only on the socket. Adding a Unix socket
  to the main server would override `Web:Urls`, and this way `/control/*` can't exist on TCP at all. The TCP host also
  reserves `/control` (404).
- **Access control is the file system.** The socket is 0600 in the 0700 `run` folder, so there's no token.
- **At start:** a stale socket (a crash) is replaced, and a live one (another daemon on the same home) is left alone.
  A path over 100 bytes (the Unix limit) or a bind error is only a warning: the daemon runs without the socket.
- **Endpoints:**
  - `GET /control/health`;
  - `GET /control/status?all=`: the database rows plus the live phase, last activity and resources;
  - `POST /control/run/{id}?repo=`: claims the work item and wakes the scheduler at once.
- **The CLI's `status` and `run` ask the daemon first.** Without it they say `(daemon not running; from the
  database)` and use the Application queries. Windows uses the database (named pipes later).

| Command | Does |
|---|---|
| `agentd daemon run` | runs the daemon in the foreground (what systemd and Docker execute) |
| `agentd daemon install \| uninstall \| start \| stop \| status \| logs` | manages the **systemd user service** (`agentd.service`) |
| `agentd init` | **headless** alternative to the web setup wizard (§5a): writes `~/.agentd/config/agentd.json`, generates the SSH key, stores secrets, checks the prerequisites |
| `agentd doctor [--repo <name>]` | checks everything (§6) and prints fixes |
| `agentd db migrate` | applies the schema (the Migrator runs in-process) |
| `agentd repo add <url> [--name] [--base] [--tag repo:<x>] [--area-path …]` / `repo list` / `repo remove` | registers **any** repository (§3) |
| `agentd run <workItemId> [--repo] [--org]` · `agentd status [--all]` | starts a work item now (`contoso#7`, its link, or `--org` for another organization's) · lists jobs |
| `agentd secrets set \| list \| remove <key>` | the encrypted secret store (§4) |
| `agentd kit init <repo>` | opens the ai-sdlc kit PR ([ai-sdlc-kit.md](ai-sdlc-kit.md)) |
| `agentd update [--channel stable\|beta]` · `agentd version` | self-update from GitHub Releases |

Verbs parse with **System.CommandLine**, which gives subcommands, help and tab completion.

---

## 2. The config home: `~/.agentd`

```
~/.agentd/                      # AGENTD_HOME overrides the location
├── config/
│   ├── agentd.json             # operator config (the same schema as appsettings "Agentd")
│   └── secrets.json            # encrypted values (§4); never readable by agents
├── keys/                       # Data Protection keys (secrets + cookies); 0700
├── ssh/
│   ├── id_ed25519(.pub)        # agentd's own git identity (§5)
│   └── known_hosts
├── repos/                      # managed bare clones: <host>/<org>/<project>/<repo>.git
├── worktrees/                  # one per job: <repo>/wi-<id>
├── claude/                     # CLAUDE_CONFIG_DIR per model profile (sessions, subscription logins)
├── logs/                       # per-job transcripts (the daemon logs to journald/stdout)
└── run/agentd.sock             # CLI ↔ daemon
```

**Configuration layering** (lowest → highest priority):

1. built-in defaults;
2. `~/.agentd/config/agentd.json`;
3. environment variables with the **`AGENTD_`** prefix (e.g. `AGENTD_AzureDevOps__Organizations__0__Url`);
4. command-line options.

Secrets come from `secrets.json` (or from the environment in containers). `appsettings*.json` stays
only for development in the repository.

## 2a. Configuration in the database (added 2026-12-05)

So the daemon pod (§7D) and, later, the per-job pods need no config files, agentd's configuration moves into
PostgreSQL. Only the **bootstrap** stays outside: the connection string and a **master key** (environment variables,
from a Kubernetes Secret).

| What | Where (migration `202612050001`) | How |
|---|---|---|
| Settings (everything in `agentd.json`) | `agentd.config_document`: one JSON document, shaped like `agentd.json` | Versioned: a save names the version it read (`config_save`), so two writers never lose each other's change; the loser re-reads and re-applies. One document, not one row per key, so arrays and sections behave exactly as in `agentd.json`. |
| Secrets (everything in `secrets.json`) | `agentd.config_secrets`: one row per key, case-insensitive | Encrypted by the daemon with Data Protection before they reach the database. |
| Data Protection key ring (`~/.agentd/keys`) | `agentd.data_protection_keys` | Each key's XML encrypted with the master key, which never reaches the database: a database dump alone decrypts nothing. |

Every change notifies `agentd_config` on commit (`settings` or `secrets`), so a running daemon reloads without a
restart. Rollout, one PR each:

1. The tables, routines and `IConfigDatabase` (`ConfigDatabase`).
2. A configuration source over the document and the secrets, in place of `agentd.json` and `secrets.json`, with
   live reload; `IConfigWriter`, `ISecrets` and the setup state on the database; a one-time import of the existing
   files on first start. Done; see below.
3. The key ring in the database, encrypted with the master key; the Helm chart passes the master key.

**Turning it on.** `AGENTD_Config__Store=Database` (or `--Agentd:Config:Store=Database`; `Files`, the default, keeps the
files). Only the environment, the command line and appsettings decide this, never `agentd.json` itself, and a value
that's neither name stops agentd at start. The connection string must then come from outside too
(`ConnectionStrings__agentd` or `AGENTD_Database__ConnectionString`), and the database must be migrated first.
The Helm chart sets it.

- **One provider** (`DatabaseConfig`, `DatabaseConfigurationSource`) takes the place of the two files in the layering
  (§2): the document's keys under `Agentd:`, then the secrets that decrypt. Key Vault, `AGENTD_*` and the command line
  still win over it, and Settings still names what wins (`ConfigurationLayers`).
- **First start:** while no document is saved, `secrets.json`'s entries are copied as they are (still encrypted, the
  same key ring), then `agentd.json` becomes version 1 (`updated_by` = `import`). The settings go last because they mark
  the import done, so a start that fails half-way imports again. The files stay on disk, unread.
- **Writes:** `DatabaseConfigWriter` (`IConfigWriter`) reads the document, applies the keys and saves over the version
  it read. If another writer saved first, it reads again and re-applies (up to 20 times, with jitter). Then it reloads
  the configuration at once, so `IOptionsMonitor` and the setup state see the change in the same request.
  `DatabaseSecretStore` (`ISecretStore`, behind `ISecrets` and `agentd secrets` when `AGENTD_Config__Store` is set) works
  the same way.
- **Other processes:** `ConfigChangeListener` (daemon only) runs `LISTEN agentd_config` on its own connection and
  reloads on every notification. It also reloads after each (re)connect, to catch changes made while it was
  disconnected. `RepositoryConfigWatcher` then follows the document's version instead of agentd.json's write time.
- Options bound once into singletons still apply only after a restart, as they did with the files.

---

## 3. Any repository: managed clones

Repositories aren't local folders in config. agentd **clones and owns** them:

- `agentd repo add git@erm-azdo:v3/ermsystem/Portal/sysmin` (or `https://dev.azure.com/ermsystem/Portal/_git/sysmin`)
  - parses the provider, organization, project and repo from the URL (Azure DevOps now; GitHub
    later, behind the same `IPullRequestService` port);
  - detects the **default branch** from the remote (`git ls-remote --symref … HEAD`), e.g. `develop`;
  - stores the registration in the **`repositories`** table (the config file can seed entries too);
  - creates a **bare clone** in `~/.agentd/repos/…` (`git clone --bare`, plus a refspec so
    `origin/*` branches exist).
- **Config entries without a restart (added 2026-12-05):** `Agentd:Repositories:Items` is seeded at start, and
  `RepositoryConfigWatcher` checks agentd.json's write time every 15 s. When it changed (Settings → Repositories, or an
  edit by hand), it reads the file's list again and seeds it, registering and cloning new entries and updating changed
  ones. The file is read directly, because the running configuration doesn't reload agentd.json. Taking an entry out of
  the file doesn't unregister it; Settings' remove does both.
- **Each job:** `git fetch` in the bare clone → `git worktree add ~/.agentd/worktrees/<repo>/wi-<id> -b ai/<id>-<slug> origin/<base>`.
  Many jobs on the same repo share one clone, so the fetch is cheap.
- **Matching a work item to a repo** is unchanged: a `repo:<name>` tag wins, otherwise the longest
  area-path prefix.
- **Multiple organizations:** `AzureDevOps:Organizations[]`, each with its own auth (the `az` login,
  a PAT secret, or a service principal).


**From chat (added 2026-10-05):**
- **`!repo list`** shows the registered repositories and what matches them.
- **`!repo add <clone url> [--name x] [--tag t] [--base b] [--area-path p]`** and **`!repo remove
  <name>`** do the same as the CLI.
  - They need the **Admin** role from `Agentd:Users`. Strangers accepted by `AllowEveryone` are
    Operators, so they can't register repositories for agents to clone.
- **A work item tagged with an unknown `repo:<name>`** gets a comment naming that repository, the
  registered ones, and the `!repo add` to fix it. Previously it said only "no registered repository
  matches".
---

## 4. Secrets

- `agentd secrets set AzureDevOps:ermsystem:Pat`, `…Discord:BotToken`, `…Models:claude-max:OAuthToken` (from `claude setup-token`), …
- They are stored in `~/.agentd/config/secrets.json`, **encrypted with ASP.NET Core Data
  Protection** (keys in `~/.agentd/keys`, mode 0700). `list` shows the key names only.
- They are loaded as a configuration source by the daemon. **They are never placed in an agent's
  environment**, except the one credential its model profile needs
  ([model-profiles.md §6](model-profiles.md#6-security-and-terms)).
- In containers, the same keys can come from environment variables or mounted files instead.

**As built (T1b.2):**
- **Names are configuration paths** under `Agentd`: `AzureDevOps:Pat` fills `Agentd:AzureDevOps:Pat`. A name
  starting with `ConnectionStrings:` is used as is, so `ConnectionStrings:agentd` can hold the database password.
- **Layering:** `agentd.json` < `secrets.json` < Azure Key Vault (when `Agentd:KeyVault:Uri` is set) < `AGENTD_*`
  variables < command line. Containers can still override a
  secret with the environment.
- **`agentd secrets set <name>`** reads the value from **piped stdin or a no-echo prompt**, and refuses a value given
  as an argument, which would end up in the shell history and `ps`. `list` shows names, dates, who set them, and
  whether each one still decrypts. Values are at most 64 KiB.
- **Encryption:** Data Protection with purpose `agentd.secrets.v1`, on the daemon's key ring (`~/.agentd/keys`,
  application name `agentd`). The file is replaced atomically (temp file + rename, mode 0600) under a lock file.
- **A secret that no longer decrypts** (the key ring was replaced) is skipped, with one warning naming the key and
  never the value. Set it again to fix it.
- **The daemon reads secrets at startup:** restart it after a change.
- **Azure Key Vault** (decided 2026-10-10): `KeyVaultConfigurationSource` reads every enabled secret once at start with
  `DefaultAzureCredential` (managed identity, service principal env vars, or `az login`). Names use `--` for `:` and map
  like `secrets.json` keys (`Agentd:` prefixed, except `ConnectionStrings:*`); `Agentd:KeyVault:Prefix` limits it to
  names that start with the prefix, and `Agentd:KeyVault:TenantId` signs in to the vault's directory when it isn't the
  sign-in's default (decided 2026-10-11). A vault that can't be read is a warning naming only the vault; agentd starts without it.

---

## 5. Credentials on a headless server

| For | Recommended on a VPS | Alternatives |
|---|---|---|
| **Azure DevOps API** | a **PAT** per organization (a secret), scopes Work Items R/W, Code R/W, Build R, Wiki R (`!chat`) | `az login --use-device-code` (works headless, but tokens expire and need a re-login); a **service principal** (`"Auth": "ServicePrincipal"`: tenant, client id and a client secret, set in Settings → Azure DevOps; agentd gets Entra tokens itself, added 2026-10-09); **the machine's own Entra sign-in** (`"Auth": "Entra"`, added 2026-10-14: `DefaultAzureCredential` without a browser, so the environment's service principal, a managed identity, Visual Studio, Azure PowerShell, `az` or `azd`; an optional `TenantId` picks the directory; for Windows machines without the az CLI); workload identity. **Per organization** (added 2026-10-25): `Agentd:AzureDevOps:Organizations:<org>` gives an organization its own sign-in (any of these; e.g. another tenant's service principal), chosen per request from the URL's organization (`AdoAuthHandler.OrganizationName`: `dev.azure.com/<org>`, its subdomains, `<org>.visualstudio.com`) by `OrganizationAuthProvider`; the others use the default |
| **git push / fetch** | **Azure DevOps: HTTPS with agentd's Azure DevOps sign-in** (the API row: `az login`, a service principal or a PAT; decided 2026-10-12, after SSH keys stopped working when the org moved to Entra ID). An Azure DevOps SSH remote (`git@ssh.dev.azure.com:v3/org/project/repo`, or an SSH host alias with a `v3/` path) is used as `https://dev.azure.com/org/project/_git/repo`, and existing clones are moved to it. An HTTPS remote is used in one canonical form, `https://dev.azure.com/org/project/_git/repo` (no `org@` user name, which makes git ask for a password; `https://org.visualstudio.com/[DefaultCollection/]project/_git/repo` moved to dev.azure.com), and always gets the sign-in, even with SSH kept for SSH remotes (2026-10-14). Azure DevOps then needs no SSH key: the wizard's Git access step, Health and `agentd doctor` say so. The header goes to each command that reaches Azure DevOps as environment config (`GIT_CONFIG_COUNT`, `http.https://dev.azure.com/.extraHeader`), never in the arguments, a log or a clone's config; it's agentd's own sign-in (the remote's organization's, when it has its own), never a person's delegated token. **Other remotes (GitHub): agentd's own SSH key**, generated by `agentd init`, passed with `GIT_SSH_COMMAND="ssh -i ~/.agentd/ssh/id_ed25519 -o UserKnownHostsFile=~/.agentd/ssh/known_hosts"`, so it doesn't depend on `~/.ssh/config` | Azure DevOps over SSH with the key: `Agentd:Git:AzureDevOpsOverHttps = false` |
| **Claude Code** | **the Claude subscription (the default; no API key needed):** a **long-lived token per subscription profile** (run `claude setup-token` once on any machine with a browser, paste the token into the wizard, and it's stored as a secret) | log the profile in on the server over SSH (`CLAUDE_CONFIG_DIR=~/.agentd/claude/<profile> claude auth login --claudeai`); an API key profile if you have one | an interactive `claude login` into the profile's `CLAUDE_CONFIG_DIR` over SSH |
| **Chat** | bot tokens as secrets | — |
| **Web UI** | served **by the daemon, on the same server** (decided 2026-10-03). **Not exposed publicly** without sign-in: an SSH tunnel, or **Cloudflare Tunnel + Cloudflare Access** with `Auth.Mode = CloudflareAccess` (§7.1); SSO when bound beyond loopback ([authentication.md](../security/authentication.md)) | Tailscale |

Headless Claude Code authentication must be verified against the installed CLI version during
Phase 1b (`agentd doctor` checks it).
- **How it's checked (2026-10-06):** `doctor` sends a tiny real prompt (`--model haiku --max-turns 1 --tools ""`) in
  exactly the environment agents get (`SafeEnvironment`: the profile's `CLAUDE_CODE_OAUTH_TOKEN` or its
  `CLAUDE_CONFIG_DIR` login, no daemon secrets). A configured `claude setup-token` token is therefore proven to work,
  not just present.
- **Verified so far:** the logged-in path, a claude.ai Max login answering in about 2 s with CLI 2.1.292.
- **Still to verify:** the token path, on the VPS demo once a token has been created there.

---

## 5a. Setup UI: first-run wizard and Settings

Setting agentd up happens in the **browser**. `agentd init` is the headless equivalent, and both call
the **same Application use cases** (`SetupService`).

### Getting to the wizard safely (before any login exists)

1. On first start with no completed setup, the daemon binds **loopback only** and prints a
   **one-time setup link**: `http://127.0.0.1:7780/setup?token=…` (token: 32 random bytes; valid
   until setup completes; also in `agentd daemon logs` and via `agentd setup-link`).
2. You reach it over an **SSH tunnel** (`ssh -L 7780:127.0.0.1:7780 vps`) or Tailscale, and open the
   link. The token is exchanged for a short-lived **setup session** (an HttpOnly cookie), and the
   token is removed from the URL.
3. Once setup completes, the setup session ends, the token is invalidated, and from then on **only
   an Admin** (SSO, or the local admin created in the wizard) can change settings.

How it's built (T1b.10):
- **"Set up"** means `Agentd:Setup:CompletedAt` is set, in `agentd.json` (read from disk, because the wizard writes it
  while the daemon runs) or as `AGENTD_Setup__CompletedAt`. Until then, every `Web:Urls` entry is rewritten to
  `127.0.0.1` (same scheme and port).
- **The token** is 32 random bytes (base64url). Only its SHA-256 is kept, in `~/.agentd/run/setup-token` (0600), and
  it's compared in constant time. Every daemon start issues a new one and logs the link once. `agentd setup-link`
  issues a new one too, and the old link stops working. Neither works once setup is complete.
- **The setup session** is the `agentd.setup` cookie: HttpOnly, SameSite=Strict, a browser-session cookie whose ticket
  lasts 30 minutes, sliding. Its `Setup` policy opens **only `/api/setup/*`** (`GET /api/setup/session`,
  `GET /api/setup/antiforgery`, then T1b.11's use cases). It isn't a sign-in for `/api`, `/bff` or the hub. It is
  rejected as soon as setup is complete.
- **Logs:** request logging (`Microsoft.AspNetCore.Hosting.Diagnostics`) stays at Warning, so the only log line
  carrying the token is the announcement itself.

### Wizard steps (`ClientApps/setup`, a separate small SPA at `/setup/wizard`)

`GET /setup?token=…` exchanges the link and redirects to `/setup/wizard`. Without a setup session the wizard says how
to get a link (`agentd setup-link`). It fetches its antiforgery token from `/api/setup/antiforgery`, and each step
calls only `/api/setup/*`. Built: Database, Azure DevOps, Git access, Claude, Models (providers and per-step routing), Chat, Repositories, Review &
finish. (Step 1, admin access, comes with SSO in Phase 5.)

| Step | Asks for | "Test" button |
|---|---|---|
| 1. Admin access | SSO providers (Entra / Google client IDs + secrets) **or** a local admin account; which email becomes Admin | the sign-in round trip |
| 2. Database | PostgreSQL connection (or "use the bundled container" with Docker) → runs migrations | connect + `db migrate` |
| 3. Azure DevOps | one or more organizations: URL + **PAT** (or "use `az login` on the server") | a WIQL query per organization |
| 4. Git access | **Generate agentd's SSH key** → shows the public key with copy button + links to *Azure DevOps → SSH public keys* / GitHub deploy keys | `git ls-remote` to a URL you enter |
| 5. Models | **Claude subscription first:** paste the token from `claude setup-token` (with instructions), or "I logged in on the server"; optional extra subscriptions / DeepSeek / GLM / Gemini / API keys; the routing defaults | `claude auth status` + a tiny test prompt per profile |
| 6. Chat (optional) | Discord / Telegram bot tokens, channel/chat IDs, your user IDs | a test message |
| 7. Repositories | `repo add` by URL; the default branch is detected; the tag / area-path match | clone + fetch |
| 8. Review | a **doctor** report (every check ✅/⚠️/❌ with its fix), then **Finish** | — |

### After setup: Settings (Admin)

The same forms stay available under **Settings → Access, Azure DevOps, Git, Models, Chat,
Repositories**, plus **Artifacts** (storage; Settings only, not a wizard step), and **Health** shows the live `doctor`
report. Settings pages share a vertical menu (`SettingsLayout`: General, the areas, System log; Admins only).

**Folders** (added 2026-10-13; Settings only) sets where agentd works on disk: the **worktree root**
(`Agentd:Git:WorktreeRoot`, each job's checkout at `{root}/{repository}/wi-{id}`) and the **repository clones**
(`Agentd:Git:RepositoriesRoot`). Each is a full path or one under `~/`, without `..`; empty goes back to the default in
agentd's home.
- **Test folders** creates each folder if needed, then writes and removes a small file there (`FolderProbe`), and
  reports the free space.
- **Save** writes `agentd.json`, and the change applies after a restart. Existing worktrees and clones stay where they
  are; new ones go to the new folders.

A value supplied over agentd.json or the secret store (Key Vault, an `AGENTD_*` variable, the command line) is named
in the form (`overriddenBy`, from `ConfigurationLayers`: the last configuration provider holding the key), and its
secret field has no Replace: saving there would change nothing (added 2026-10-11).

**Restart now** (decided 2026-10-11; production runs agentd in a container): settings apply at start, so the save banner
and Settings → General offer an Admin-only restart (`POST /api/settings/restart`, audited). agentd stops gracefully
(running agents end as on `docker stop`; startup recovery resumes their jobs) and `agentd daemon run` exits with **75**
(EX_TEMPFAIL, non-zero for `Restart=on-failure`); the supervisor starts it again and the page reloads once it answers.
It's offered only with `Agentd:Daemon:Supervised` (`ENV AGENTD_Daemon__Supervised=true` in the image; `Environment=` in
the unit `agentd daemon install` writes); otherwise Settings says to run `agentd daemon restart`.

**Nothing running first** (added 2026-10-14): `GET /api/settings/restart` lists what a restart would cut off. That means
jobs **preparing, running or publishing** (a job waiting for a person, in review or paused doesn't count) and agent
**thread turns in progress** (idea, chat, review, Ask, fix and follow-up turns). Thread turns are counted in memory
(`ThreadTurns`) by a decorator on whichever `IBrainstormAgent` is registered (`TrackThreadTurns`), so any runner is
covered. The button reads the list again when clicked:
- **With nothing running,** it asks once.
- **Otherwise** it names each item and asks **Restart anyway?**, then posts `?force=true`.

The server checks too: a `POST` without `force` while anything runs answers 409 with the list. The CLI's
`agentd daemon restart` doesn't check.

How it's built: `/api/settings/*` mounts the same step endpoints for **Admins** (the normal session with
antiforgery; the setup cookie doesn't count) without Finish, and **Health** is `GET /api/settings/review`. The
dashboard's `/settings/<area>` pages reuse the wizard's step components (`ClientApps/shared/setup`), with their store
pointed at `/api/settings`. The mirror has the same shapes, so `openapi.json` documents the steps once, under `/api/setup`. Access waits for SSO (Phase 5); Models is Phase 6.

### How secrets are handled in the UI

- Secret fields are **write-only**. The UI shows "set · updated 2026-09-29 by tngo" and never the
  value. Submitting a new value replaces it, and there's a "Remove" action.
- Values travel only over the same-origin BFF (`POST /api/settings/*`, with antiforgery and the Admin
  policy). They are stored **encrypted** (`secrets.json`), never logged, never sent back to the
  browser, and **never put into agent environments**, except the one credential a model profile needs.
- Every change is audited (`settings.changed`: who, what key, when; never the value). It's a JSON line in
  `~/.agentd/logs/settings-audit.jsonl` (0600) plus a log line, not a database event, because setup runs before the
  database exists.
- The setup use cases write through ports (T1b.11): `IConfigWriter` (`agentd.json`: merged under a lock, atomic 0600
  rename, keys matched case-insensitively, numeric segments are array items as in configuration; comments don't survive a write), `ISecrets` (the encrypted store; values
  are read only server-side, to test a connection) and `ISettingsAudit`.

### The setup API (T1b.11)

`SetupService` (Application) holds the steps. The wizard (`/api/setup/*`, setup session only), Settings
(`/api/settings/*`, Admin) and `agentd init` all call it. Each step has:
- a GET with the current values (secrets as `{ set, updatedAt, updatedBy }`);
- a PUT that saves them;
- a POST `…/test` that tests the given values, or the saved ones when they're left out, **without saving them**.

A save answers `{ restartRequired }`, because the daemon reads these settings at start.

| Step | Endpoints | Writes |
|---|---|---|
| Database | `GET`/`PUT /api/setup/database`, `POST …/test` (connect, then the schema: missing, pending migrations or current), `POST …/migrate` | secret `ConnectionStrings:agentd` |
| Azure DevOps | `GET`/`PUT /api/setup/azure-devops`, `POST …/test` (the daemon's own WIQL query, through a one-off client that never follows redirects) | `AzureDevOps:Organization/Project/Auth` in `agentd.json` (the organization from a name or URL); secret `AzureDevOps:Pat` (kept when left empty) |
| Git access | `GET`/`POST /api/setup/git-key` (generate an ed25519 key once; never replaced from the UI), `POST …/test` (`git ls-remote` with agentd's key) | `~/.agentd/ssh/id_ed25519` (0600); used by every git command as soon as it exists, no restart |
| Claude | `GET`/`PUT /api/setup/claude` (the server's CLI version and `claude auth status`), `DELETE …/token`, `POST …/test` (a tiny Haiku prompt in the agents' own environment: the given token, else the saved one, else the server's login) | secret `Claude:OAuthToken` (from `claude setup-token`) |
| Chat (Discord) | `GET`/`PUT /api/setup/chat`, `POST …/test` (checks the token and that the channel is in that server, then posts a test message) | `Messaging:Providers:Discord:Enabled/GuildId/ChannelId`; you in `Users` (a new Admin, or your Discord ID on the user with that name); secret `Messaging:Providers:Discord:BotToken` |
| Repositories | `GET`/`POST /api/setup/repositories` (add: the URL parsed, duplicates refused, the default branch detected, the `repo:<name>` tag by default, as `agentd repo add`), `POST …/test` | `Repositories:Items:N` in `agentd.json`; the daemon registers and clones them at its next start (it doesn't need the database yet). Configuration merges lists by index, so add and remove write the whole list: one from appsettings is copied into `agentd.json` first. A remove that a source under `agentd.json` would undo (an item or a value it can't take away) is refused with the key and the file to edit |
| Review & finish | `GET /api/setup/review` (each step's own Test against the **saved** settings, not the running daemon's; chat only checked for completeness), `POST /api/setup/finish` (needs Database, Azure DevOps and Claude to pass) | `Setup:CompletedAt` in `agentd.json`; the link is revoked and the setup session ends |

---

## 6. `agentd doctor`

Each check prints ✅/⚠️/❌ and a one-line fix. Only ❌ fails the run (exit 5); ⚠️ is shown but passes. `--skip-live`
skips the Claude test prompt.

- the config and its schema are valid, and the secrets decrypt;
- PostgreSQL is reachable and the schema is up to date (otherwise: `agentd db migrate`);
- `git` ≥ 2.40; `git ls-remote` works against every registered repo (Azure DevOps over HTTPS with agentd's sign-in, others with the SSH key);
- Azure DevOps: each organization authenticates, and the WIQL test query works;
- **Node ≥ 24 and the `claude` CLI** are present, and each model profile can authenticate (a tiny
  test prompt);
- the chat providers connect;
- disk space in `~/.agentd` and a free concurrency budget;
- `--repo <name>`: the repo's **toolchain** is present, meaning the commands in the kit's `verify`
  section resolve (`dotnet`, `npm`, `mvn`, …).

---

## 7. Install options

### A. Bare-metal VPS (recommended for "any repo")

Agents build and test the target repos, so the VPS needs **those repos' toolchains**. On a VPS
you control, you install them once (`apt install dotnet-sdk-10.0 nodejs …`), and `agentd doctor
--repo` tells you what's missing.

```bash
curl -fsSL https://github.com/thoaingo07/agentd/releases/latest/download/install.sh | bash   # → ~/.local/bin/agentd
docker run -d --name agentd-pg -v agentd-pg:/var/lib/postgresql/data -e POSTGRES_PASSWORD=… postgres:17   # or apt postgresql
agentd daemon install && agentd daemon start     # prints the one-time setup link
# on your laptop:  ssh -L 7780:127.0.0.1:7780 vps   → open the setup link → complete the wizard (§5a)
```

Headless alternative: `agentd init`, then `agentd db migrate`, then `agentd repo add <url>`.

Run it as a **dedicated, unprivileged `agentd` Unix user** with no sudo. Agents inherit that user's
permissions.

### 7.1 Publishing the Web UI with Cloudflare Tunnel + Access

The daemon keeps listening on `127.0.0.1` only, and `cloudflared` on the same server is the way in.

1. **Tunnel:** `cloudflared tunnel create agentd`. Add an ingress rule from `agentd.<your domain>`
   to `http://127.0.0.1:7780` that publishes `/`, `/api`, `/bff`, `/hubs` and `/_content`.
   **Never publish `/mcp`**, the agents' endpoint.
2. **Access:** create a self-hosted application for `agentd.<your domain>`, with an allow policy
   for your email(s) (email one-time code, GitHub or Google login).
3. **agentd:** set `Auth.Mode = CloudflareAccess`, plus `TeamDomain` and the application's
   `Audience` (its AUD tag). agentd verifies the `Cf-Access-Jwt-Assertion` token on every request,
   and uses its email as the user (T3.14):
   ```jsonc
   // ~/.agentd/config/agentd.json (none of these are secrets)
   "Agentd": {
     "Auth": {
       "Mode": "CloudflareAccess",
       "CloudflareAccess": {
         "TeamDomain": "<team>.cloudflareaccess.com",
         "Audience": "<AUD tag from the Access application>",
         "AllowedEmails": ["you@example.com"],   // optional, on top of the Access policy
         "AdminEmails": ["you@example.com"]
       }
     },
     "Web": { "Urls": "http://127.0.0.1:7780", "PublicOrigin": "https://agentd.<your domain>" }
   }
   ```
   The daemon still listens on `127.0.0.1` only. It trusts `X-Forwarded-Proto` from cloudflared,
   so it knows the browser is on https. `PublicOrigin` is only needed if the tunnel rewrites the
   `Host` header.

4. **Azure DevOps service hooks (optional):** publish `/hooks/azure-devops` in the tunnel too, and add a second Access
   application for `agentd.<your domain>/hooks/azure-devops` with a **Bypass** policy (Everyone), since Azure DevOps can't
   sign in to Access. Only that path is bypassed. Then Settings → Service hooks → **Connect service hooks** with
   `https://agentd.<your domain>`: agentd makes the hook's secret and the subscriptions in each project. A hook only makes
   agentd poll sooner ([pr-reviewer-and-monitor.md §2.1](pr-reviewer-and-monitor.md)).

**Never point a tunnel or reverse proxy at the daemon in Mode `None`.** Every proxied request
arrives from `127.0.0.1`. That's why Mode `None` rejects requests carrying forwarding headers
(`X-Forwarded-For`, `Cf-Connecting-IP`, and so on), instead of treating them as the local user.

### B. Docker Compose

`ghcr.io/thoaingo07/agentd` (amd64 and arm64, pushed by the release workflow: `:<version>`, `:latest`, `:beta`) holds:
- the single-file `agentd`;
- git 2.47, openssh, **Node 24** and the **Claude Code CLI**;
- `tini` as PID 1;
- `az` optionally (`--build-arg INSTALL_AZ=true`).

It runs as an unprivileged `agentd` user (uid 10001), with `AGENTD_HOME=/home/agentd/.agentd` as a volume. No secrets
are baked in.

```bash
echo "POSTGRES_PASSWORD=$(openssl rand -hex 24)" > .env      # optional: POSTGRES_PORT=55432, AGENTD_VERSION=0.2.0
docker compose up -d && docker compose logs -f agentd
docker compose exec -it agentd agentd secrets set AzureDevOps:Pat    # secrets go into the volume, encrypted
docker compose restart agentd
```

**What `compose.yaml` runs:** PostgreSQL 17, then a one-shot **`migrate`** (`agentd db migrate`, a no-op when up to
date, because the daemon never migrates), then **`agentd`**.

**Host networking, on purpose.** Both use `network_mode: host` and listen on **127.0.0.1 only**.
- In Mode `None` agentd refuses non-loopback bindings and non-loopback callers.
- Publishing a container port would need a proxy that makes every visitor look local, which is the hole that rule
  exists to prevent.
- So the Web UI is `http://127.0.0.1:7780` on the host, reached like a bare-metal install: an SSH tunnel, or Cloudflare
  Tunnel + Access (§7.1).
- This targets Linux hosts; Docker Desktop's host networking is limited.

**Toolchains** for the target repos are added by **extending the image**:

```dockerfile
FROM ghcr.io/thoaingo07/agentd:latest
USER root
RUN apt-get update && apt-get install -y --no-install-recommends dotnet-sdk-10.0 && rm -rf /var/lib/apt/lists/*
USER agentd
```

**Verified (2026-10-06):**
- `docker compose up` on a test port: the migration applied all 17, and the daemon answered `/health/live` and the
  dashboard with its assets, on 127.0.0.1 only.
- Inside the image, `agentd doctor` reports the missing database, Azure DevOps and Claude login instead of crashing.
- CI builds the image on every PR and smoke-tests it.

### D. Kubernetes (Helm, added 2026-12-05)

`deploy/helm/agentd` installs agentd as **one pod** on a cluster with an **external PostgreSQL** (e.g. k0s on a VPS that
already runs PostgreSQL). It's the Compose setup (§7B) in Kubernetes terms:

- **A StatefulSet with exactly one replica.** agentd polls Azure DevOps and owns its jobs' worktrees and sessions, so two
  daemons must never run at once; a StatefulSet stops the old pod before it starts the new one.
- **A volume for `~/.agentd`** (`volumeClaimTemplates`, ReadWriteOnce): config, encrypted secrets, data-protection keys,
  clones, worktrees, Claude sessions and logs. Agents run inside the pod, as on a VPS (§8.1: one machine per job).
- **`agentd db migrate`** in an init container before every start (a no-op when up to date).
- **The database** comes from a Secret you create (`database.existingSecret`, key `connectionString`).
- **Secrets as environment variables** from Secrets you create (`secretEnvFrom`), e.g. `AGENTD_Claude__OAuthToken` (from
  `claude setup-token`) and `AGENTD_AzureDevOps__Pat`; or `agentd secrets set` inside the pod (stored encrypted on the
  volume). Plain settings go in `env` (`AGENTD_<Section>__<Key>`). The pod gets no Kubernetes API token.
- **The UI stays on 127.0.0.1** inside the pod, for the same reason Compose uses host networking (Mode `None` only trusts
  local callers): reach it with `kubectl port-forward`, or publish it with the optional **cloudflared sidecar**
  (`cloudflared.enabled`, Cloudflare Tunnel + Access, §7.1). There's no Ingress. Probes run `curl` inside the pod
  (`/alive`, `/healthz`), since before setup agentd listens on loopback only.
- **Settings → Restart now** exits the process; the kubelet starts the container again.

```bash
kubectl create namespace agentd
kubectl -n agentd create secret generic agentd-db \
  --from-literal=connectionString='Host=<pg host>;Port=5432;Username=agentd;Password=<…>;Database=agentd'
kubectl -n agentd create secret generic agentd-secrets --from-literal=AGENTD_Claude__OAuthToken=<…>
helm install agentd deploy/helm/agentd -n agentd \
  --set database.existingSecret=agentd-db --set 'secretEnvFrom[0]=agentd-secrets'
kubectl -n agentd port-forward statefulset/agentd 7780:7780   # then open the setup link from the log
```

**Moving an existing install:** keep the new instance's `AGENTD_Scheduler__Enabled=false` until it's verified. Then
stop the old daemon, restore its database into the new PostgreSQL (`pg_dump` / `pg_restore`), copy its `~/.agentd` into
the volume (or re-run setup), and turn the scheduler on. Only one agentd may poll a project at a time.

### C. Later: per-repo dev containers

Each job runs its agent inside the repo's **devcontainer** (`.devcontainer/devcontainer.json`), so
toolchains become per repo and agents are isolated from each other. This is planned for v2 (see
[Architecture decision #5](README.md#8-open-decisions)).

---

## 8. Operating a VPS

- **Sizing:** each running agent is one `claude` process plus the repo's builds and tests. Start
  with **4 vCPU / 16 GB** for `MaxConcurrent: 2–3`.
- **Network:** a firewall with only SSH open (or nothing public, with Tailscale). agentd binds the
  web UI to loopback only: reach it with an SSH tunnel (over Tailscale too) or Cloudflare Tunnel + Access.
- **Step by step:** [the VPS guide](../public-ui/vps.md) (T1b.9). Outbound traffic goes to Azure DevOps, Anthropic (or other
  model providers) and the chat platforms.
- **Updates:** `agentd update` downloads the new release, verifies its checksum, runs
  `db migrate`, and restarts the service. In-flight jobs resume from their checkpoints.
- **Backups:** `pg_dump` + `~/.agentd/{config,keys,ssh}`. The repos and worktrees can be recreated.
- **Worktree cleanup** (2026-10-06). Branches are never deleted.
  - **Done or cancelled jobs:** the worktree goes as before.
  - **Idea and review checkouts:** removed when their thread is closed.
  - **An hourly sweep** (`SweepWorktrees`) removes what nothing uses:
    - `wi-<id>`: 3 days after a failure (`Jobs:RetainFailedWorktrees`, so `!retry` can resume first), and 1 day after
      done (`Jobs:RetainFinishedWorktrees`, for talk-only follow-ups).
    - `idea-<id>`: once the idea is no longer being brainstormed or proposed.
    - `review-<id>`: once the review is closed or discarded.
    - Folders it doesn't recognise are left alone, then `git worktree prune` runs.
  - **`agentd doctor`** shows the number of checkouts, their size and the free disk; a warning below 5 GB or 5%.
- **Logs:** `agentd daemon logs` (journald), per-job transcripts in `~/.agentd/logs`, and an optional
  OpenTelemetry exporter.

---

### 8.1 Limitation: one machine per job (decided 2026-10-03)
A job runs and **resumes only on the machine that started it**. The database stores the Claude
session id, but the session content (`~/.claude/projects/<encoded-worktree-path>/<id>.jsonl`), the
worktree (`~/.agentd/worktrees/<repo>/wi-<id>`), unpushed commits and uncommitted edits are local.
Claude resolves a session by its working directory, so resuming needs the same machine and path.

- **Consequences:** run **one daemon per job set**. Don't point two daemons at the same database
  expecting failover. A machine that is lost mid-job loses that job's local state; the PR branch only
  has what was pushed, and the job can be retried.
- **If multi-machine resume is ever needed:** archive the session file per turn, push checkpoint
  commits per turn (`refs/agentd/checkpoints/wi-<id>`), use the same `AGENTD_HOME` path on every
  machine, and add worker leases. This is out of scope until then.

## 9. What changes in the code

| Area | Change |
|---|---|
| `Agentd.Host` | becomes the `agentd` executable: a System.CommandLine root; `daemon run` starts the web host and workers; the other verbs are CLI commands |
| Config | `~/.agentd` config home + `AGENTD_` env prefix + the encrypted `secrets.json` source |
| Repositories | a `repositories` table + `IRepositoryRegistry` (DB-backed, config-seeded); bare clones in `Infrastructure.Git` |
| Migrator | usable **in-process** by `agentd db migrate` (the Host references it). It still ships as its own console app for Aspire and CI. |
| Web assets | embedded in `Agentd.Web.dll` (`EmbeddedWebAssets`, a fallback after the files on disk), so the single-file `agentd` serves the UI by itself (T1b.6) |
| Release pipeline | a GitHub Actions workflow publishes self-contained builds (linux-x64/arm64, osx-arm64, win-x64) + checksums + `install.sh`, and a multi-arch Docker image to GHCR |
