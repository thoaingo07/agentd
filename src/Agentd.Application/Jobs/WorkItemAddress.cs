using System.Globalization;
using System.Text.RegularExpressions;
using Agentd.Domain.Jobs.ValueObjects;

namespace Agentd.Application.Jobs;

/// <summary>
/// A work item as people write it: <c>5617</c>, <c>#5617</c>, <c>contoso#5617</c> or its link
/// (<c>https://dev.azure.com/contoso/Shop/_workitems/edit/5617</c>). A number is unique only within its organization; none
/// given means the configured one.
/// </summary>
public static partial class WorkItemAddress
{
    /// <summary>The organization (null: not given) and number; false for anything else.</summary>
    public static bool TryParse(string? text, out string? organization, out WorkItemId id)
    {
        organization = null;
        id = default;
        var m = Address().Match(text?.Trim() ?? string.Empty);
        if (!m.Success || !int.TryParse(m.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || WorkItemId.Create(number) is not { IsSuccess: true } valid)
        {
            return false;
        }

        organization = m.Groups["org"].Success ? Uri.UnescapeDataString(m.Groups["org"].Value).ToLowerInvariant() : null;
        id = valid.Value;
        return true;
    }

    /// <summary>How agentd writes it back: <c>#5617</c>, or <c>contoso#5617</c> when the organization is given.</summary>
    public static string Format(string? organization, int id) =>
        string.Create(CultureInfo.InvariantCulture, $"{(string.IsNullOrWhiteSpace(organization) ? string.Empty : organization.Trim())}#{id}");

    [GeneratedRegex(@"^(?:https://dev\.azure\.com/(?<org>[^/\s]+)/[^/\s]+/_workitems/edit/(?<id>\d+)/?|(?:(?<org>[A-Za-z0-9][A-Za-z0-9-]*)#|#)?(?<id>\d+))$", RegexOptions.IgnoreCase)]
    private static partial Regex Address();
}
