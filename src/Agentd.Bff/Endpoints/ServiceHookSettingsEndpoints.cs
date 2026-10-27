using System.Security.Claims;
using Agentd.Application.Setup;
using Agentd.Bff.Http;
using Agentd.Bff.ViewModels;
using Agentd.Domain.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Agentd.Bff.Endpoints;

/// <summary>
/// Settings → Service hooks (Admins, docs/architect/pr-reviewer-and-monitor.md §2.1): the hook URL, the secret's status, the
/// last hook, and <b>Connect</b>, which makes the subscriptions in each of agentd's projects.
/// </summary>
public static class ServiceHookSettingsEndpoints
{
    public const int MaxUrl = 2048;

    public static RouteGroupBuilder MapServiceHookSettings(this RouteGroupBuilder api)
    {
        var hooks = api.MapGroup("/settings/service-hooks").RequireAuthorization(p => p.RequireRole("Admin"));

        hooks.MapGet("/", ([FromServices] ServiceHookSettings settings) => TypedResults.Ok(ServiceHookStepVm.From(settings.Get())))
            .WithName("GetServiceHookSettings");

        hooks.MapPost("/connect", async Task<IResult> (ConnectServiceHooksRequest? body, ClaimsPrincipal user, [FromServices] ServiceHookSettings settings, CancellationToken ct) =>
        {
            if ((body?.Url?.Length ?? 0) > MaxUrl)
            {
                return DomainError.Validation($"The URL is at most {MaxUrl} characters.").ToProblem();
            }

            return (await settings.ConnectAsync(body?.Url, user.Identity?.Name ?? "admin", ct).ConfigureAwait(false))
                .ToHttpResult(r => TypedResults.Ok(r.Select(p => new ServiceHookProjectVm(p.Organization, p.Project, p.Subscriptions, p.Error)).ToList()));
        }).WithName("ConnectServiceHooks").Accepts<ConnectServiceHooksRequest>("application/json").Produces<List<ServiceHookProjectVm>>().ProducesProblem(StatusCodes.Status400BadRequest);

        return api;
    }
}
