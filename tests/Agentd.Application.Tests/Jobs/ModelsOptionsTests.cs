using Agentd.Application.Jobs;

namespace Agentd.Application.Tests.Jobs;

[TestClass]
public sealed class ModelsOptionsTests
{
    [TestMethod]
    public void A_complete_profile_and_a_step_using_it_are_valid()
    {
        var (models, jobs) = Config();

        Assert.IsTrue(Validate(models, jobs).Succeeded);
    }

    [TestMethod]
    public void Reviews_may_run_on_another_provider()
    {
        var (models, jobs) = Config();
        jobs.Steps["review"] = new StepModel { Profile = "deepseek" };

        Assert.IsTrue(Validate(models, jobs).Succeeded);
    }

    [TestMethod]
    [DataRow("key", "the ApiKey")]
    [DataRow("url", "BaseUrl")]
    [DataRow("kind", "isn't supported yet")]
    [DataRow("step", "isn't in Agentd:Models:Profiles")]
    [DataRow("review", "isn't in Agentd:Models:Profiles")]
    public void A_profile_that_cant_work_fails_startup(string defect, string message)
    {
        var (models, jobs) = Config();
        var deepseek = models.Profiles["deepseek"];
        switch (defect)
        {
            case "key": deepseek.ApiKey = null; break;
            case "url": deepseek.BaseUrl = "http://api.deepseek.com/anthropic"; break;
            case "kind": deepseek.Kind = "OpenAiApi"; break;
            case "step": jobs.Steps["fix"] = new StepModel { Profile = "glm" }; break;
            case "review": jobs.Steps["review"] = new StepModel { Profile = "glm" }; break;
        }

        var result = Validate(models, jobs);

        Assert.IsFalse(result.Succeeded);
        Assert.Contains(message.Replace("the ", "", StringComparison.Ordinal), result.FailureMessage ?? string.Empty);
    }

    [TestMethod]
    public void An_antigravity_profile_needs_no_key_or_endpoint_and_may_review()
    {
        var (models, jobs) = Config();
        models.Profiles["gemini"] = new ModelProfile { Runner = "antigravity", Model = "gemini-4-neon-medium" };
        jobs.Steps["review"] = new StepModel { Profile = "gemini" };
        jobs.CrossCheck.Enabled = true;
        jobs.CrossCheck.Reviewers.Add(new StepModel { Profile = "gemini" });

        Assert.IsTrue(Validate(models, jobs).Succeeded);
        Assert.AreEqual(ModelProfile.GoogleAccount, models.Profiles["gemini"].KindOrDefault);
    }

    [TestMethod]
    [DataRow("implement", "can't run job turns yet")]
    [DataRow("kind", "doesn't work with the Antigravity runner")]
    [DataRow("runner", "Runner 'Codex' isn't supported")]
    public void An_antigravity_profile_that_cant_work_fails_startup(string defect, string message)
    {
        var (models, jobs) = Config();
        var gemini = new ModelProfile { Runner = AgentRunners.Antigravity };
        models.Profiles["gemini"] = gemini;
        switch (defect)
        {
            case "implement": jobs.Steps["implement"] = new StepModel { Profile = "gemini" }; break;
            case "kind": gemini.Kind = ModelProfile.AnthropicCompatible; break;
            case "runner": gemini.Runner = "Codex"; break;
        }

        var result = Validate(models, jobs);

        Assert.IsFalse(result.Succeeded);
        Assert.Contains(message, result.FailureMessage ?? string.Empty);
    }

    private static (ModelsOptions, JobOptions) Config()
    {
        var models = new ModelsOptions();
        models.Profiles["DeepSeek"] = new ModelProfile { BaseUrl = "https://api.deepseek.com/anthropic", Model = "deepseek-flash", ApiKey = "sk-test" };
        var jobs = new JobOptions();
        jobs.Steps["implement"] = new StepModel { Profile = "deepseek" };
        return (models, jobs);
    }

    private static Microsoft.Extensions.Options.ValidateOptionsResult Validate(ModelsOptions models, JobOptions jobs) =>
        new ModelsOptionsValidator(Microsoft.Extensions.Options.Options.Create(jobs)).Validate(null, models);
}
