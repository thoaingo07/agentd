using Agentd.Application.Messaging;
using Agentd.Domain.Messaging;
using Agentd.Host.Workers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentd.Host.Tests.Workers;

[TestClass]
public sealed class StartAnnouncerTests
{
    [TestMethod]
    public async Task Only_a_provider_that_asked_for_it_says_agentd_is_back()
    {
        var asked = new Chat("discord");
        var quiet = new Chat("telegram");

        await Announcer([asked, quiet], ("Discord", true), ("telegram", false)).AnnounceAsync(default);

        Assert.AreEqual(StartAnnouncer.Text, asked.Announced.Single().Markdown, "the setting's name is matched whatever its case");
        Assert.IsEmpty(quiet.Announced);
    }

    [TestMethod]
    public async Task A_provider_that_fails_doesnt_stop_the_others()
    {
        var broken = new Chat("discord") { Failure = new InvalidOperationException("Discord answered 403.") };
        var working = new Chat("telegram");

        await Announcer([broken, working], ("discord", true), ("telegram", true)).AnnounceAsync(default);

        Assert.HasCount(1, working.Announced);
    }

    [TestMethod]
    public async Task Stopping_before_it_settled_says_nothing()
    {
        var chat = new Chat("discord");
        using var announcer = Announcer([chat], ("discord", true));

        await announcer.StartAsync(default);
        await announcer.StopAsync(default);

        Assert.IsEmpty(chat.Announced);
    }

    private static StartAnnouncer Announcer(IReadOnlyList<IMessagingProvider> providers, params (string Name, bool Announce)[] settings)
    {
        var options = new MessagingOptions();
        foreach (var (name, announce) in settings)
        {
            options.Providers[name] = new MessagingProviderSettings { Enabled = true, AnnounceStart = announce };
        }

        return new StartAnnouncer(new Registry(providers), Microsoft.Extensions.Options.Options.Create(options), NullLogger<StartAnnouncer>.Instance);
    }

    private sealed class Registry(IReadOnlyList<IMessagingProvider> enabled) : IMessagingProviderRegistry
    {
        public IReadOnlyList<IMessagingProvider> Enabled { get; } = enabled;

        public IMessagingProvider Resolve(ProviderKey key) => Enabled.First(p => p.Key == key);
    }

    private sealed class Chat(string key) : IMessagingProvider
    {
        public List<OutboundMessage> Announced { get; } = [];

        public Exception? Failure { get; init; }

        public ProviderKey Key { get; } = ProviderKey.From(key);

        public MessagingCapabilities Capabilities { get; } = new(2000, true, false, false, true);

        public Task AnnounceAsync(OutboundMessage message, CancellationToken cancellationToken)
        {
            if (Failure is { } failure)
            {
                return Task.FromException(failure);
            }

            Announced.Add(message);
            return Task.CompletedTask;
        }

        public Task<ConversationRef> OpenConversationAsync(ConversationSpec spec, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<MessageRef> SendAsync(ConversationRef conversation, OutboundMessage message, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task EditAsync(MessageRef message, OutboundMessage replacement, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteAsync(MessageRef message, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteConversationAsync(ConversationRef conversation, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task CloseConversationAsync(ConversationRef conversation, string reason, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Uri? GetLink(ConversationRef conversation) => null;

        public Task<ProviderHealth> CheckHealthAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
