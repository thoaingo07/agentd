using FluentMigrator;

namespace Agentd.Migrator.Migrations;

// One line per migration; the SQL lives in Migrations/{version}_{name}.up.sql (+ optional .down.sql).
// Versions are yyyyMMddNNNN so migrations from parallel branches don't collide.

[Migration(2026_09_29_0001, "Initial schema: jobs, events")]
public sealed class InitialSchema : SqlMigration;

[Migration(2026_09_30_0001, "Walking skeleton: full job record, one active job per work item")]
public sealed class WalkingSkeleton : SqlMigration;

[Migration(2026_09_30_0002, "Repositories registered by URL")]
public sealed class Repositories : SqlMigration;

[Migration(2026_09_30_0003, "Publish retry attempts")]
public sealed class PublishAttempts : SqlMigration;

[Migration(2026_10_01_0001, "Messaging: WaitingForHuman, conversations, outbox, inbound idempotency, users")]
public sealed class Messaging : SqlMigration;

[Migration(2026_10_03_0001, "Wait for human: waiting_since and wait_reminders")]
public sealed class WaitForHuman : SqlMigration;

[Migration(2026_10_04_0001, "Plan approval: plan_status and plan_estimate")]
public sealed class PlanApproval : SqlMigration;

[Migration(2026_10_05_0001, "Review loop: InReview state, fix_rounds, review_state")]
public sealed class ReviewLoop : SqlMigration;

[Migration(2026_10_06_0001, "Knowledge hand-off: handoff_status")]
public sealed class Handoff : SqlMigration;

[Migration(2026_10_07_0001, "Events partitioned by month")]
public sealed class EventsPartitioned : SqlMigration;

[Migration(2026_10_08_0001, "History indexes on jobs.updated_at")]
public sealed class HistoryIndex : SqlMigration;

[Migration(2026_10_09_0001, "Work item history indexes")]
public sealed class WorkItemHistory : SqlMigration;

[Migration(2026_10_10_0001, "Permission requests and remembered approvals")]
public sealed class Permissions : SqlMigration;

[Migration(2026_10_11_0001, "Brainstormed ideas and their conversation")]
public sealed class Ideas : SqlMigration;

[Migration(2026_10_12_0001, "Paused job state")]
public sealed class Paused : SqlMigration;

[Migration(2026_10_13_0001, "Remove permission rules made from quoted text and loop syntax; expire requests of finished jobs")]
public sealed class PermissionRuleCleanup : SqlMigration;

[Migration(2026_10_14_0001, "PR reviews in chat and their conversation")]
public sealed class PrReviews : SqlMigration;

[Migration(2026_10_15_0001, "A session per job and model profile; the approved plan per job")]
public sealed class JobSessions : SqlMigration;

[Migration(2026_10_16_0001, "Chats: read-only Q&A threads over the code")]
public sealed class Chats : SqlMigration;

[Migration(2026_10_17_0001, "Azure DevOps delegated sign-ins, one per person")]
public sealed class AdoUserConnections : SqlMigration;

[Migration(2026_10_18_0001, "Review sessions: findings with decisions, comments and questions")]
public sealed class ReviewSessions : SqlMigration;

[Migration(2026_10_19_0001, "The PR Monitor's watch list")]
public sealed class PrWatches : SqlMigration;

[Migration(2026_10_20_0001, "Azure DevOps connections by personal access token, and each person's commit name and email")]
public sealed class AdoUserPat : SqlMigration;

[Migration(2026_10_21_0001, "Review page questions become threads: follow-ups resume the first question's agent session")]
public sealed class ReviewAskThreads : SqlMigration;

[Migration(2026_10_22_0001, "Ideas can start on the Web UI, without a chat thread")]
public sealed class WebIdeas : SqlMigration;

[Migration(2026_10_23_0001, "PRs can be watched from the Web UI, without a 👀 thread; the monitor's notices are kept")]
public sealed class WebWatches : SqlMigration;

[Migration(2026_10_24_0001, "Artifacts: HTML pages agents publish, served at /artifacts/<slug>-<hash>.html")]
public sealed class Artifacts : SqlMigration;

[Migration(2026_10_25_0001, "Artifacts expire: the HTML is dropped after the retention, a tombstone keeps the link answering")]
public sealed class ArtifactRetention : SqlMigration;

[Migration(2026_10_26_0001, "System log: the daemon's own log in the database, shown in Settings")]
public sealed class SystemLogs : SqlMigration;

[Migration(2026_10_27_0001, "Code questions (!chat) can start on the Web UI, without a chat thread")]
public sealed class WebChats : SqlMigration;

[Migration(2026_10_28_0001, "Review sessions keep the focus and instructions they were started with")]
public sealed class ReviewSessionBrief : SqlMigration;

[Migration(2026_10_29_0001, "Artifacts come from any agent turn: a source kind and id replace job_id / chat_id")]
public sealed class ArtifactSources : SqlMigration;

[Migration(2026_10_30_0001, "Artifacts can be stored in S3-compatible storage (Cloudflare R2)")]
public sealed class ArtifactStorage : SqlMigration;

[Migration(2026_10_31_0001, "Reviews started in chat show on the Reviews page: a chat link, one session per chat PR review")]
public sealed class ReviewSessionChat : SqlMigration;

[Migration(2026_11_01_0001, "Guided reviews: the reviewer's guide to the change on the session")]
public sealed class ReviewSessionGuide : SqlMigration;

[Migration(2026_11_02_0001, "The prompt log: every prompt sent to an agent, its rules stored once")]
public sealed class AgentPrompts : SqlMigration;

[Migration(2026_11_03_0001, "The Inbox: every message agentd sends a person, one thread per source")]
public sealed class Inbox : SqlMigration;

[Migration(2026_11_04_0001, "The prompt log keeps a thread turn's transcript: every event of the agent's run")]
public sealed class AgentPromptEvents : SqlMigration;

[Migration(2026_11_05_0001, "A review page's Send to a PR is kept, so it's re-checked after pushes")]
public sealed class ReviewSessionPosts : SqlMigration;

[Migration(2026_11_06_0001, "Artifacts without S3 are HTML files in a local folder")]
public sealed class ArtifactLocal : SqlMigration;

[Migration(2026_11_07_0001, "The PR Monitor is turned off for now: its routines are dropped, its tables kept")]
public sealed class DropPrWatchRoutines : SqlMigration;

[Migration(2026_11_08_0001, "Incidents the monitor finds in Application Insights, and each app's read position")]
public sealed class Incidents : SqlMigration;

[Migration(2026_11_09_0001, "Incidents keep the investigating agent's analysis and session; prompts may come from incidents")]
public sealed class IncidentAnalysis : SqlMigration;

[Migration(2026_11_10_0001, "Messages in an incident's 🚨 thread find it by index")]
public sealed class IncidentThreadIndex : SqlMigration;

[Migration(2026_11_11_0001, "Reviews remember the model profile they run on")]
public sealed class ReviewProfiles : SqlMigration;

[Migration(2026_11_12_0001, "Jobs record their work item's organization; one active job per organization and work item")]
public sealed class WorkItemOrg : SqlMigration;

[Migration(2026_12_05_0001, "Configuration, secrets and the Data Protection key ring in the database")]
public sealed class ConfigInDb : SqlMigration;
