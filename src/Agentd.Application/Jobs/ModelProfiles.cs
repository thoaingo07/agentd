using Microsoft.Extensions.Options;

namespace Agentd.Application.Jobs;

/// <summary>
/// <c>Agentd:Models:Profiles:&lt;name&gt;</c>: other model providers for the agent, ahead of Phase 6. Two kinds:
/// <c>AnthropicCompatible</c>, Claude Code against the provider's Anthropic-compatible endpoint (DeepSeek, GLM, …), and
/// <c>GoogleAccount</c>, Google's Antigravity CLI signed in with a Google account (Gemini; <see cref="ModelProfile.Runner"/>).
/// </summary>
public sealed class ModelsOptions
{
    public const string Section = "Agentd:Models";

    public IDictionary<string, ModelProfile> Profiles { get; } = new Dictionary<string, ModelProfile>(StringComparer.OrdinalIgnoreCase);
}

public sealed class ModelProfile
{
    public const string AnthropicCompatible = "AnthropicCompatible";

    /// <summary>The Antigravity CLI's own Google sign-in (<c>agy</c>, run once interactively); no key or endpoint.</summary>
    public const string GoogleAccount = "GoogleAccount";

    /// <summary>Which agent CLI runs the profile's turns (<see cref="AgentRunners"/>); default Claude Code.</summary>
    public string Runner { get; set; } = AgentRunners.ClaudeCode;

    /// <summary>How the runner reaches the provider; default: the runner's only kind.</summary>
    public string? Kind { get; set; }

    /// <summary><see cref="Kind"/>, or the runner's default kind.</summary>
    public string KindOrDefault => Kind is { Length: > 0 } kind ? kind : AgentRunners.IsAntigravity(Runner) ? GoogleAccount : AnthropicCompatible;

    /// <summary>The provider's Anthropic-compatible endpoint, e.g. <c>https://api.deepseek.com/anthropic</c>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The model ID at the provider (its docs name the current ones), e.g. <c>deepseek-flash</c>.</summary>
    public string? Model { get; set; }

    /// <summary>The cheaper model for background tasks and subagents; default: <see cref="Model"/>.</summary>
    public string? SmallModel { get; set; }

    /// <summary>A secret: <c>agentd secrets set Models:Profiles:&lt;name&gt;:ApiKey</c>. Only this profile's processes get it.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The agent CLI's config and session folder; default <c>~/.agentd/claude/profiles/&lt;name&gt;</c>.</summary>
    public string? ConfigDir { get; set; }

    /// <summary>Extra variables the provider's docs ask for (e.g. <c>CLAUDE_CODE_AUTO_COMPACT_WINDOW</c>).</summary>
    public IDictionary<string, string> Environment { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>Fails startup on a profile that can't work, or a step naming a profile that doesn't exist.</summary>
public sealed class ModelsOptionsValidator(IOptions<JobOptions> jobs) : IValidateOptions<ModelsOptions>
{
    public ValidateOptionsResult Validate(string? name, ModelsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        foreach (var (profile, p) in options.Profiles)
        {
            if (AgentRunners.IsAntigravity(p.Runner))
            {
                if (!string.Equals(p.KindOrDefault, ModelProfile.GoogleAccount, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"Agentd:Models:Profiles:{profile}:Kind '{p.Kind}' doesn't work with the {AgentRunners.Antigravity} runner (only {ModelProfile.GoogleAccount}).");
                }

                continue;
            }

            if (!string.Equals(p.Runner, AgentRunners.ClaudeCode, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Agentd:Models:Profiles:{profile}:Runner '{p.Runner}' isn't supported (only {AgentRunners.ClaudeCode} or {AgentRunners.Antigravity}).");
                continue;
            }

            if (!string.Equals(p.KindOrDefault, ModelProfile.AnthropicCompatible, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Agentd:Models:Profiles:{profile}:Kind '{p.Kind}' isn't supported yet (only {ModelProfile.AnthropicCompatible}; the rest come with Phase 6).");
            }

            if (!Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback)
            {
                errors.Add($"Agentd:Models:Profiles:{profile}:BaseUrl must be an https URL (or http on this machine, for a gateway).");
            }

            if (string.IsNullOrWhiteSpace(p.ApiKey))
            {
                errors.Add($"Agentd:Models:Profiles:{profile}:ApiKey is missing: agentd secrets set Models:Profiles:{profile}:ApiKey");
            }
        }

        foreach (var (step, model) in jobs.Value.Steps)
        {
            if (model.Profile is { Length: > 0 } profile && !options.Profiles.ContainsKey(profile))
            {
                errors.Add($"Agentd:Jobs:Steps:{step}:Profile '{profile}' isn't in Agentd:Models:Profiles.");
            }
            else if (model.Profile is { Length: > 0 } other && AgentRunners.IsAntigravity(options.Profiles[other].Runner) && JobSteps.All.Contains(step, StringComparer.OrdinalIgnoreCase))
            {
                // Job turns (plan, implement, fix, hand-off) need agentd's job tools and a resumable session: Claude Code only, for now.
                errors.Add($"Agentd:Jobs:Steps:{step}:Profile '{other}' runs on {AgentRunners.Antigravity}, which can't run job turns yet (only review, chat and the cross-check).");
            }
        }

        // A reviewer on the coder's own profile and model tends to agree with it: the cross-check needs another model.
        var coder = jobs.Value.Steps.TryGetValue(JobSteps.Implement, out var implement) ? implement : new StepModel();
        foreach (var (reviewer, i) in jobs.Value.CrossCheck.Reviewers.Select((r, i) => (r, i)))
        {
            if (reviewer.Profile is { Length: > 0 } profile && !options.Profiles.ContainsKey(profile))
            {
                errors.Add($"Agentd:Jobs:CrossCheck:Reviewers:{i}:Profile '{profile}' isn't in Agentd:Models:Profiles.");
            }
            else if (string.Equals(Blank(reviewer.Profile), Blank(coder.Profile), StringComparison.OrdinalIgnoreCase)
                && string.Equals(Blank(reviewer.Model), Blank(coder.Model), StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Agentd:Jobs:CrossCheck:Reviewers:{i} is the implement step's own profile and model: give it another one.");
            }
        }

        if (jobs.Value.CrossCheck.Enabled && jobs.Value.CrossCheck.Reviewers.Count == 0)
        {
            errors.Add("Agentd:Jobs:CrossCheck is on but has no Reviewers.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>The agent CLIs a profile can run on (<see cref="ModelProfile.Runner"/>).</summary>
public static class AgentRunners
{
    /// <summary>Claude Code (<c>claude</c>): every kind of turn.</summary>
    public const string ClaudeCode = "ClaudeCode";

    /// <summary>Google's Antigravity CLI (<c>agy</c>, Gemini models): read-only thread turns (reviews, chat, the cross-check).</summary>
    public const string Antigravity = "Antigravity";

    public static bool IsAntigravity(string? runner) => string.Equals(runner, Antigravity, StringComparison.OrdinalIgnoreCase);
}
