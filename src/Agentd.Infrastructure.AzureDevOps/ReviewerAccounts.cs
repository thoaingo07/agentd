using System.Collections.Concurrent;
using Agentd.Application.AzureDevOps;
using Microsoft.Extensions.Options;

namespace Agentd.Infrastructure.AzureDevOps;

/// <summary>
/// The reviewer accounts in <c>Agentd:AzureDevOps:Organizations:&lt;org&gt;:Reviewer</c>. Who each one is comes from Azure DevOps
/// (<c>connectionData</c>, signed in as it), and is remembered once known.
/// </summary>
public sealed class ReviewerAccounts(IHttpClientFactory http, IOptions<AzureDevOpsOptions> options, AdoReviewer reviewer) : IReviewerAccounts
{
    private readonly ConcurrentDictionary<string, ReviewerIdentity> _known = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> Organizations =>
        [.. options.Value.Organizations.Where(o => o.Value.Reviewer is { IsSet: true }).Select(o => o.Key.Trim().ToLowerInvariant()).Order(StringComparer.Ordinal)];

    public async Task<ReviewerIdentity> WhoAsync(string organization, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(organization);
        if (_known.TryGetValue(organization.Trim(), out var known))
        {
            return known;
        }

        using (reviewer.Begin())
        {
            var (id, name) = await AdoConnection.IdentityAsync(http.CreateClient(DependencyInjection.HttpClientName), organization, cancellationToken).ConfigureAwait(false);
            if (id == Guid.Empty)
            {
                throw new AdoException($"Azure DevOps didn't say who {organization}'s reviewer account is.");
            }

            return _known[organization.Trim()] = new ReviewerIdentity(organization.Trim().ToLowerInvariant(), id, name);
        }
    }
}
