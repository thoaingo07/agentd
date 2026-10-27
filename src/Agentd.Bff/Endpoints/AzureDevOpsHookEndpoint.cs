using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Agentd.Application.Jobs;
using Agentd.Application.Ports;
using Agentd.Application.Setup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Agentd.Bff.Endpoints;

/// <summary>
/// <c>POST /hooks/azure-devops</c>: Azure DevOps service hooks (docs/architect/pr-reviewer-and-monitor.md §2.1). Anonymous to
/// the web sign-in (Azure DevOps can't sign in to Cloudflare Access), so it checks its own secret: the Basic auth password must
/// be <c>Agentd:AzureDevOps:WebhookSecret</c> (Key Vault or the environment, else the secret store, which Settings → Service
/// hooks fills without a restart). A hook only wakes the poll it's about (<see cref="PollWake"/>); its payload is
/// read for the event type and nothing else. Body capped at 512 KB, rate-limited per IP.
/// </summary>
public static partial class AzureDevOpsHookEndpoint
{
    public const string Path = ServiceHookEvents.Path;
    public const string SecretKey = "Agentd:" + ServiceHookEvents.SecretKey;
    public const int MaxBodyBytes = 512 * 1024;
    public const string RateLimitPolicy = "azure-devops-hook";
    public const int PermitsPerMinute = 120;

    internal static void AddRateLimit(RateLimiterOptions o) =>
        o.AddPolicy(RateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "local",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = PermitsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

    public static IEndpointConventionBuilder MapAzureDevOpsHook(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost(Path, async (HttpContext http, IConfiguration configuration, PollWake wake, ILoggerFactory loggers) =>
        {
            if ((configuration[SecretKey] is { Length: > 0 } configured ? configured : http.RequestServices.GetService<ISecrets>()?.TryGet(ServiceHookEvents.SecretKey)) is not { Length: > 0 } secret)
            {
                return Results.NotFound();   // hooks aren't set up
            }

            if (!Authorized(http.Request.Headers.Authorization, secret))
            {
                return Results.Unauthorized();
            }

            if (http.Request.ContentLength > MaxBodyBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            var buffer = new byte[MaxBodyBytes + 1];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await http.Request.Body.ReadAsync(buffer.AsMemory(read), http.RequestAborted).ConfigureAwait(false)) > 0)
            {
                read += n;
            }

            if (read > MaxBodyBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            var eventType = EventType(buffer.AsSpan(0, read));
            var logger = loggers.CreateLogger(typeof(AzureDevOpsHookEndpoint).FullName!);
            if (Target(eventType) is { } target)
            {
                wake.Signal(target);
                LogWoke(logger, eventType, target);
            }
            else
            {
                LogIgnored(logger, eventType);
            }

            return Results.NoContent();
        })
        .AllowAnonymous()
        .RequireRateLimiting(RateLimitPolicy)
        .ExcludeFromDescription();

    /// <summary>The poll an event type wakes; null for events agentd doesn't act on.</summary>
    internal static PollTarget? Target(string eventType) =>
        ServiceHookEvents.PullRequests.Contains(eventType, StringComparer.Ordinal) ? PollTarget.PullRequests
        : ServiceHookEvents.WorkItems.Contains(eventType, StringComparer.Ordinal) ? PollTarget.WorkItems
        : null;

    /// <summary>The payload's <c>eventType</c>; empty when it isn't a JSON object with one.</summary>
    internal static string EventType(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json);
            using var doc = JsonDocument.ParseValue(ref reader);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("eventType", out var e) && e.ValueKind == JsonValueKind.String
                ? e.GetString()![..Math.Min(e.GetString()!.Length, 100)]
                : string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    /// <summary>Whether <c>Authorization: Basic</c> carries <paramref name="secret"/> as its password (any user name), in constant time.</summary>
    internal static bool Authorized(string? authorization, string secret)
    {
        const string scheme = "Basic ";
        if (authorization is null || !authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization[scheme.Length..].Trim()));
        }
        catch (FormatException)
        {
            return false;
        }

        var colon = decoded.IndexOf(':', StringComparison.Ordinal);
        var password = colon < 0 ? string.Empty : decoded[(colon + 1)..];
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(password)), SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Azure DevOps hook {EventType}: checking {Target} now")]
    private static partial void LogWoke(ILogger logger, string eventType, PollTarget target);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Azure DevOps hook {EventType} ignored")]
    private static partial void LogIgnored(ILogger logger, string eventType);
}
