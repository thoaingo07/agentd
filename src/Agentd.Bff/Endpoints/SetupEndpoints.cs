using System.Security.Claims;
using Agentd.Application.Abstractions;
using Agentd.Application.Repositories;
using Agentd.Application.Setup;
using Agentd.Bff.Http;
using Agentd.Bff.ViewModels;
using Agentd.Domain.Common;
using Agentd.Domain.Jobs.ValueObjects;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Agentd.Bff.Endpoints;

/// <summary>
/// <c>/api/setup/*</c>: the wizard's steps through <see cref="SetupService"/>, for the setup session only (T1b.11).
/// Secrets go in, never out: responses carry <see cref="SecretStatusVm"/>.
/// </summary>
public static class SetupEndpoints
{
    public const int MaxSecretLength = 4096;

    /// <summary>
    /// Maps the steps on <paramref name="setup"/>: once on <c>/api/setup</c> for the wizard (with Finish), and once on
    /// <c>/api/settings</c> for Admins (Settings and Health). <paramref name="prefix"/> keeps the operation names unique.
    /// </summary>
    public static RouteGroupBuilder MapSetupSteps(this RouteGroupBuilder setup, string prefix = "Setup", bool finish = true)
    {
        ArgumentNullException.ThrowIfNull(setup);

        setup.MapGet("/database", ([FromServices] SetupService service) => TypedResults.Ok(new DatabaseStepVm(SecretStatusVm.From(service.GetDatabase().ConnectionString))))
            .WithName($"Get{prefix}Database");
        setup.MapPut("/database", async (DatabaseRequest? body, ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            TooLong(body?.ConnectionString) ?? (await service.SaveDatabaseAsync(body?.ConnectionString ?? string.Empty, By(user), ct).ConfigureAwait(false)).ToHttpResult(Saved))
            .WithName($"Save{prefix}Database").Accepts<DatabaseRequest>("application/json").Produces<SaveResultVm>().ProducesProblem(StatusCodes.Status400BadRequest);
        setup.MapPost("/database/test", async (DatabaseRequest? body, [FromServices] SetupService service, CancellationToken ct) =>
            TooLong(body?.ConnectionString) ?? Check(await service.TestDatabaseAsync(body?.ConnectionString, ct).ConfigureAwait(false)))
            .WithName($"Test{prefix}Database").Accepts<DatabaseRequest>("application/json").Produces<StepCheckVm>().ProducesProblem(StatusCodes.Status400BadRequest);
        setup.MapPost("/database/migrate", async (ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            Check(await service.MigrateDatabaseAsync(By(user), ct).ConfigureAwait(false)))
            .WithName($"Migrate{prefix}Database").Produces<StepCheckVm>();

        setup.MapGet("/azure-devops", ([FromServices] SetupService service) =>
            {
                var step = service.GetAzureDevOps();
                return TypedResults.Ok(new AzureDevOpsStepVm(step.Organization, step.Project, step.Auth, SecretStatusVm.From(step.Pat),
                    step.TenantId, step.ClientId, SecretStatusVm.From(step.ClientSecret ?? SecretStatus.Missing), [.. (step.Organizations ?? []).Select(OrganizationVm.From)]));
            })
            .WithName($"Get{prefix}AzureDevOps");
        setup.MapPut("/azure-devops", async (AzureDevOpsRequest? body, ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            TooLong(body?.Pat) ?? TooLong(body?.ClientSecret) ?? (await service.SaveAzureDevOpsAsync(Input(body), By(user), ct).ConfigureAwait(false)).ToHttpResult(Saved))
            .WithName($"Save{prefix}AzureDevOps").Accepts<AzureDevOpsRequest>("application/json").Produces<SaveResultVm>().ProducesProblem(StatusCodes.Status400BadRequest);
        setup.MapPost("/azure-devops/test", async (AzureDevOpsRequest? body, [FromServices] SetupService service, CancellationToken ct) =>
            TooLong(body?.Pat) ?? TooLong(body?.ClientSecret) ?? Check(await service.TestAzureDevOpsAsync(body is null ? null : Input(body), ct).ConfigureAwait(false)))
            .WithName($"Test{prefix}AzureDevOps").Accepts<AzureDevOpsRequest>("application/json").Produces<StepCheckVm>().ProducesProblem(StatusCodes.Status400BadRequest);
        setup.MapPut("/azure-devops/organizations", async (OrganizationRequest? body, ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            TooLong(body?.Pat) ?? TooLong(body?.ClientSecret) ?? TooLong(body?.Reviewer?.ClientSecret) ?? (await service.SaveOrganizationAsync(Organization(body), By(user), ct).ConfigureAwait(false)).ToHttpResult(Saved))
            .WithName($"Save{prefix}AzureDevOpsOrganization").Accepts<OrganizationRequest>("application/json").Produces<SaveResultVm>().ProducesProblem(StatusCodes.Status400BadRequest);
        setup.MapDelete("/azure-devops/organizations/{name}", async (string name, ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            (await service.RemoveOrganizationAsync(name, By(user), ct).ConfigureAwait(false)).ToHttpResult(Saved))
            .WithName($"Remove{prefix}AzureDevOpsOrganization").Produces<SaveResultVm>().ProducesProblem(StatusCodes.Status404NotFound);
        setup.MapPost("/azure-devops/organizations/test", async (OrganizationRequest? body, [FromServices] SetupService service, CancellationToken ct) =>
            TooLong(body?.Pat) ?? TooLong(body?.ClientSecret) ?? Check(await service.TestOrganizationAsync(Organization(body), ct).ConfigureAwait(false)))
            .WithName($"Test{prefix}AzureDevOpsOrganization").Accepts<OrganizationRequest>("application/json").Produces<StepCheckVm>().ProducesProblem(StatusCodes.Status400BadRequest);
        setup.MapPost("/azure-devops/organizations/reviewer/test", async (OrganizationRequest? body, [FromServices] SetupService service, CancellationToken ct) =>
            TooLong(body?.Reviewer?.ClientSecret) ?? Check(await service.TestReviewerAsync(Organization(body), ct).ConfigureAwait(false)))
            .WithName($"Test{prefix}AzureDevOpsReviewer").Accepts<OrganizationRequest>("application/json").Produces<StepCheckVm>().ProducesProblem(StatusCodes.Status400BadRequest);

        setup.MapGet("/git-key", ([FromServices] SetupService service) => TypedResults.Ok(GitKeyStepVm.From(service.GetGitKey())))
            .WithName($"Get{prefix}GitKey");
        setup.MapPost("/git-key", async (ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            (await service.GenerateGitKeyAsync(By(user), ct).ConfigureAwait(false)).ToHttpResult(k => TypedResults.Ok(GitKeyStepVm.From(k))))
            .WithName($"Generate{prefix}GitKey").Produces<GitKeyStepVm>().ProducesProblem(StatusCodes.Status409Conflict);
        setup.MapPost("/git-key/test", async (GitTestRequest? body, [FromServices] SetupService service, CancellationToken ct) =>
            Check(await service.TestGitAccessAsync(body?.Url, ct).ConfigureAwait(false)))
            .WithName($"Test{prefix}GitAccess").Accepts<GitTestRequest>("application/json").Produces<StepCheckVm>();

        setup.MapGet("/claude", async ([FromServices] SetupService service, CancellationToken ct) =>
                TypedResults.Ok(ClaudeStepVm.From(await service.GetClaudeAsync(ct).ConfigureAwait(false))))
            .WithName($"Get{prefix}Claude");
        setup.MapPut("/claude", async (ClaudeTokenRequest? body, ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            TooLong(body?.Token) ?? (await service.SaveClaudeTokenAsync(body?.Token ?? string.Empty, By(user), ct).ConfigureAwait(false)).ToHttpResult(Saved))
            .WithName($"Save{prefix}ClaudeToken").Accepts<ClaudeTokenRequest>("application/json").Produces<SaveResultVm>().ProducesProblem(StatusCodes.Status400BadRequest);
        setup.MapDelete("/claude/token", async (ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            Saved(await service.RemoveClaudeTokenAsync(By(user), ct).ConfigureAwait(false)))
            .WithName($"Remove{prefix}ClaudeToken").Produces<SaveResultVm>();
        setup.MapPost("/claude/test", async (ClaudeTokenRequest? body, [FromServices] SetupService service, CancellationToken ct) =>
            TooLong(body?.Token) ?? Check(await service.TestClaudeAsync(body?.Token, ct).ConfigureAwait(false)))
            .WithName($"Test{prefix}Claude").Accepts<ClaudeTokenRequest>("application/json").Produces<StepCheckVm>().ProducesProblem(StatusCodes.Status400BadRequest);

        setup.MapGet("/artifact-storage", ([FromServices] ArtifactStorageSettings settings) => TypedResults.Ok(ArtifactStorageStepVm.From(settings.Get())))
            .WithName($"Get{prefix}ArtifactStorage");
        setup.MapPut("/artifact-storage", async (ArtifactStorageRequest? body, ClaimsPrincipal user, [FromServices] ArtifactStorageSettings settings, CancellationToken ct) =>
            TooLong(body?.AccessKeyId) ?? TooLong(body?.SecretAccessKey) ?? (await settings.SaveAsync(Storage(body), By(user), ct).ConfigureAwait(false)).ToHttpResult(Saved))
            .WithName($"Save{prefix}ArtifactStorage").Accepts<ArtifactStorageRequest>("application/json").Produces<SaveResultVm>().ProducesProblem(StatusCodes.Status400BadRequest);
        setup.MapPost("/artifact-storage/test", async (ArtifactStorageRequest? body, [FromServices] ArtifactStorageSettings settings, CancellationToken ct) =>
            TooLong(body?.AccessKeyId) ?? TooLong(body?.SecretAccessKey) ?? Check(await settings.TestAsync(Storage(body), ct).ConfigureAwait(false)))
            .WithName($"Test{prefix}ArtifactStorage").Accepts<ArtifactStorageRequest>("application/json").Produces<StepCheckVm>().ProducesProblem(StatusCodes.Status400BadRequest);

        setup.MapGet("/folders", ([FromServices] FolderSettings settings) => TypedResults.Ok(FoldersStepVm.From(settings.Get())))
            .WithName($"Get{prefix}Folders");
        setup.MapPut("/folders", async (FoldersRequest? body, ClaimsPrincipal user, [FromServices] FolderSettings settings, CancellationToken ct) =>
            TooLong(body?.Worktrees) ?? TooLong(body?.Repositories) ?? (await settings.SaveAsync(new FoldersInput(body?.Worktrees, body?.Repositories), By(user), ct).ConfigureAwait(false)).ToHttpResult(Saved))
            .WithName($"Save{prefix}Folders").Accepts<FoldersRequest>("application/json").Produces<SaveResultVm>().ProducesProblem(StatusCodes.Status400BadRequest);
        setup.MapPost("/folders/test", (FoldersRequest? body, [FromServices] FolderSettings settings) =>
            TooLong(body?.Worktrees) ?? TooLong(body?.Repositories) ?? Check(settings.Test(new FoldersInput(body?.Worktrees, body?.Repositories))))
            .WithName($"Test{prefix}Folders").Accepts<FoldersRequest>("application/json").Produces<StepCheckVm>().ProducesProblem(StatusCodes.Status400BadRequest);

        setup.MapGet("/chat", ([FromServices] SetupService service) => TypedResults.Ok(ChatStepVm.From(service.GetChat())))
            .WithName($"Get{prefix}Chat");
        setup.MapPut("/chat", async (ChatRequest? body, ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            TooLong(body?.BotToken) ?? (await service.SaveChatAsync(Chat(body), By(user), ct).ConfigureAwait(false)).ToHttpResult(Saved))
            .WithName($"Save{prefix}Chat").Accepts<ChatRequest>("application/json").Produces<SaveResultVm>().ProducesProblem(StatusCodes.Status400BadRequest);
        setup.MapPost("/chat/test", async (ChatRequest? body, [FromServices] SetupService service, CancellationToken ct) =>
            TooLong(body?.BotToken) ?? Check(await service.TestChatAsync(Chat(body), ct).ConfigureAwait(false)))
            .WithName($"Test{prefix}Chat").Accepts<ChatRequest>("application/json").Produces<StepCheckVm>().ProducesProblem(StatusCodes.Status400BadRequest);

        setup.MapGet("/repositories", ([FromServices] SetupService service) =>
                TypedResults.Ok(service.GetRepositories().Select(RepositoryEntryVm.From).ToList()))
            .WithName($"Get{prefix}Repositories");
        setup.MapPost("/repositories", async (RepositoryRequest? body, ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            (await service.AddRepositoryAsync(new RepositoryInput(body?.Url ?? string.Empty, body?.Name, body?.BaseBranch, body?.MatchTag, body?.MatchAreaPaths), By(user), ct).ConfigureAwait(false))
                .ToHttpResult(r => TypedResults.Ok(RepositoryEntryVm.From(r))))
            .WithName($"Add{prefix}Repository").Accepts<RepositoryRequest>("application/json").Produces<RepositoryEntryVm>()
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict);
        setup.MapDelete("/repositories/{name}", async Task<IResult> (string name, ClaimsPrincipal user, [FromServices] SetupService service,
            [FromServices] ICommandHandler<RemoveRepository, Unit>? unregister, CancellationToken ct) =>
        {
            // Out of agentd.json (so it isn't registered again at the next start) and out of the running registry; job history stays.
            var fromConfig = await service.RemoveRepositoryAsync(name, By(user), ct).ConfigureAwait(false);
            if (!fromConfig.IsSuccess)
            {
                return fromConfig.Error.ToProblem();   // set under agentd.json too: it would come back at the next start
            }

            var fromRegistry = unregister is not null && RepositoryName.Create(name) is { IsSuccess: true } valid
                && (await unregister.Handle(new RemoveRepository(valid.Value), ct).ConfigureAwait(false)).IsSuccess;
            return fromConfig.Value || fromRegistry ? TypedResults.NoContent() : DomainError.NotFound($"Repository '{name}'").ToProblem();
        }).WithName($"Remove{prefix}Repository").Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
        setup.MapPost("/repositories/test", async (GitTestRequest? body, [FromServices] SetupService service, CancellationToken ct) =>
            Check(await service.TestRepositoryAsync(body?.Url, ct).ConfigureAwait(false)))
            .WithName($"Test{prefix}Repository").Accepts<GitTestRequest>("application/json").Produces<StepCheckVm>();

        setup.MapGet("/models", ([FromServices] SetupService service) => TypedResults.Ok(ModelsStepVm.From(service.GetModels())))
            .WithName($"Get{prefix}Models");
        setup.MapPut("/models/profiles", async (ProfileRequest? body, ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            TooLong(body?.ApiKey) ?? (await service.SaveProfileAsync(Profile(body), By(user), ct).ConfigureAwait(false)).ToHttpResult(Saved))
            .WithName($"Save{prefix}ModelProfile").Accepts<ProfileRequest>("application/json").Produces<SaveResultVm>().ProducesProblem(StatusCodes.Status400BadRequest);
        setup.MapDelete("/models/profiles/{name}", async (string name, ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            (await service.RemoveProfileAsync(name, By(user), ct).ConfigureAwait(false)).ToHttpResult(Saved))
            .WithName($"Remove{prefix}ModelProfile").Produces<SaveResultVm>().ProducesProblem(StatusCodes.Status409Conflict);
        setup.MapPost("/models/profiles/test", async (ProfileRequest? body, [FromServices] SetupService service, CancellationToken ct) =>
            TooLong(body?.ApiKey) ?? Check(await service.TestProfileAsync(Profile(body), ct).ConfigureAwait(false)))
            .WithName($"Test{prefix}ModelProfile").Accepts<ProfileRequest>("application/json").Produces<StepCheckVm>().ProducesProblem(StatusCodes.Status400BadRequest);
        setup.MapPut("/models/steps", async (IReadOnlyList<StepModelVm>? body, ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            (await service.SaveStepsAsync([.. (body ?? []).Select(s => new StepView(s.Step, s.Model, s.Effort, s.Profile))], By(user), ct).ConfigureAwait(false)).ToHttpResult(Saved))
            .WithName($"Save{prefix}ModelSteps").Accepts<IReadOnlyList<StepModelVm>>("application/json").Produces<SaveResultVm>().ProducesProblem(StatusCodes.Status400BadRequest);

        setup.MapGet("/review", async ([FromServices] SetupService service, CancellationToken ct) =>
                TypedResults.Ok((await service.ReviewAsync(ct).ConfigureAwait(false)).Select(ReviewItemVm.From).ToList()))
            .WithName($"Get{prefix}Review");
        if (!finish)
        {
            return setup;
        }

        setup.MapPost("/finish", async (ClaimsPrincipal user, [FromServices] SetupService service, CancellationToken ct) =>
            (await service.FinishAsync(By(user), ct).ConfigureAwait(false)).ToHttpResult(f => TypedResults.Ok(new FinishVm(f.CompletedAt))))
            .WithName($"Finish{prefix}").Produces<FinishVm>().ProducesProblem(StatusCodes.Status400BadRequest);

        return setup;
    }

    /// <summary>The PostgreSQL connection string (a secret). On Test, empty means "the saved one".</summary>
    public sealed record DatabaseRequest(string? ConnectionString);

    /// <summary><c>Auth</c> is <c>Pat</c> or <c>AzCli</c>. An empty <c>Pat</c> keeps the saved one.</summary>
    /// <param name="Organization">A name or URL.</param>
    /// <param name="Project">The project name.</param>
    /// <param name="Auth"><c>Pat</c>, <c>AzCli</c>, <c>Entra</c> or <c>ServicePrincipal</c>.</param>
    /// <param name="Pat">A new token; empty keeps the stored one.</param>
    /// <param name="TenantId">The service principal's directory (tenant) id.</param>
    /// <param name="ClientId">The service principal's application (client) id.</param>
    /// <param name="ClientSecret">A new client secret; empty keeps the stored one.</param>
    public sealed record AzureDevOpsRequest(string? Organization, string? Project, string? Auth, string? Pat, string? TenantId = null, string? ClientId = null, string? ClientSecret = null);

    /// <summary>An organization's own settings. An empty <c>Pat</c> or <c>ClientSecret</c> keeps the saved one.</summary>
    /// <param name="Name">The organization's name or URL.</param>
    /// <param name="Auth"><c>Pat</c>, <c>AzCli</c>, <c>Entra</c>, <c>ServicePrincipal</c>, or <c>Default</c> (the sign-in above; then it needs projects).</param>
    /// <param name="TenantId">The service principal's (or Entra sign-in's) directory.</param>
    /// <param name="ClientId">The service principal's application (client) id.</param>
    /// <param name="Pat">A new token; empty keeps the stored one.</param>
    /// <param name="ClientSecret">A new client secret; empty keeps the stored one.</param>
    /// <param name="Projects">Its projects whose tagged work items agentd picks up (none: it only signs in, for its repositories' PRs).</param>
    /// <param name="Reviewer">Its reviewer account; null: none.</param>
    public sealed record OrganizationRequest(string? Name, string? Auth, string? TenantId, string? ClientId, string? Pat, string? ClientSecret, IReadOnlyList<string>? Projects = null,
        ReviewerRequest? Reviewer = null);

    /// <summary>A reviewer account's service principal. An empty <c>ClientSecret</c> keeps the saved one.</summary>
    public sealed record ReviewerRequest(string? TenantId, string? ClientId, string? ClientSecret);

    /// <summary>A token from <c>claude setup-token</c>. On Test, empty means "the saved one, else the server's login".</summary>
    public sealed record ClaudeTokenRequest(string? Token);

    /// <summary>Discord settings. An empty <c>BotToken</c> keeps the saved one; <c>UserName</c> + <c>UserDiscordId</c> add you as a user.</summary>
    public sealed record ChatRequest(bool Enabled, string? GuildId, string? ChannelId, string? BotToken, string? UserName, string? UserDiscordId);

    /// <param name="Worktrees">The worktree root; empty: the default in agentd's home.</param>
    /// <param name="Repositories">The clones' folder; empty: the default.</param>
    public sealed record FoldersRequest(string? Worktrees, string? Repositories);

    /// <summary>Artifact storage. An empty <c>Url</c> keeps new pages in the database; empty keys keep the saved ones.</summary>
    /// <param name="Url">The S3 API URL ending with the bucket (<c>https://&lt;account&gt;.r2.cloudflarestorage.com/agentd</c>).</param>
    /// <param name="PublicUrl">The bucket's public domain (<c>https://agentd.example.com</c>); empty links pages to agentd.</param>
    /// <param name="AccessKeyId">A new access key ID; empty keeps the stored one.</param>
    /// <param name="SecretAccessKey">A new secret access key; empty keeps the stored one.</param>
    /// <param name="Folder">Without S3, pages are HTML files here (absolute or under ~/); empty goes back to the default.</param>
    public sealed record ArtifactStorageRequest(string? Url, string? PublicUrl, string? AccessKeyId, string? SecretAccessKey, string? Folder = null);

    /// <summary>A repository to add. Only <c>Url</c> is required; the rest defaults like <c>agentd repo add</c>.</summary>
    public sealed record RepositoryRequest(string? Url, string? Name, string? BaseBranch, string? MatchTag, IReadOnlyList<string>? MatchAreaPaths);

    /// <summary>A provider (Anthropic-compatible endpoint). An empty <c>ApiKey</c> keeps the saved one.</summary>
    public sealed record ProfileRequest(string? Name, string? BaseUrl, string? Model, string? SmallModel, string? ApiKey);

    /// <summary>A repository's clone URL (SSH for agentd's key).</summary>
    public sealed record GitTestRequest(string? Url);

    private static AzureDevOpsInput Input(AzureDevOpsRequest? body) =>
        new(body?.Organization ?? string.Empty, body?.Project ?? string.Empty, body?.Auth ?? SetupService.AzCliAuth, body?.Pat, body?.TenantId, body?.ClientId, body?.ClientSecret);

    private static OrganizationInput Organization(OrganizationRequest? body) =>
        new(body?.Name ?? string.Empty, body?.Auth ?? SetupService.AzCliAuth, body?.TenantId, body?.ClientId, body?.Pat, body?.ClientSecret, body?.Projects,
            body?.Reviewer is { } r ? new ReviewerInput(r.TenantId, r.ClientId, r.ClientSecret) : null);

    private static ProfileInput Profile(ProfileRequest? body) =>
        new(body?.Name ?? string.Empty, body?.BaseUrl, body?.Model, body?.SmallModel, body?.ApiKey);

    private static ArtifactStorageInput Storage(ArtifactStorageRequest? body) => new(body?.Url, body?.PublicUrl, body?.AccessKeyId, body?.SecretAccessKey, body?.Folder);

    private static ChatInput Chat(ChatRequest? body) =>
        new(body?.Enabled ?? false, body?.GuildId, body?.ChannelId, body?.BotToken, body?.UserName, body?.UserDiscordId);

    private static IResult? TooLong(string? secret) => secret is { Length: > MaxSecretLength }
        ? new Domain.Common.DomainError("validation", $"At most {MaxSecretLength} characters.").ToProblem()
        : null;

    private static IResult Saved(SaveResult r) => TypedResults.Ok(new SaveResultVm(r.RestartRequired));

    private static Microsoft.AspNetCore.Http.HttpResults.Ok<StepCheckVm> Check(StepCheck c) => TypedResults.Ok(new StepCheckVm(c.Ok, c.Message, c.Fix));

    private static string By(ClaimsPrincipal user) => user.Identity?.Name ?? "setup";
}
