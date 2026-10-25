using Agentd.Application.Jobs;

namespace Agentd.Application.Tests.Jobs;

[TestClass]
public sealed class WorkItemAddressTests
{
    [TestMethod]
    [DataRow("5617", null, 5617)]
    [DataRow(" #5617 ", null, 5617)]
    [DataRow("Contoso#7", "contoso", 7)]
    [DataRow("my-org#7", "my-org", 7)]
    [DataRow("https://dev.azure.com/Contoso/Shop/_workitems/edit/7", "contoso", 7)]
    public void People_write_a_work_item_as_its_number_org_hash_number_or_its_link(string text, string? organization, int id)
    {
        Assert.IsTrue(WorkItemAddress.TryParse(text, out var org, out var parsed));

        Assert.AreEqual((organization, id), (org, parsed.Value));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("nope")]
    [DataRow("0")]
    [DataRow("-3")]
    [DataRow("a b#7")]
    [DataRow("https://example.com/contoso/Shop/_workitems/edit/7")]
    public void Anything_else_isnt_one(string text) => Assert.IsFalse(WorkItemAddress.TryParse(text, out _, out _));

    [TestMethod]
    public void It_is_written_back_with_the_organization_only_when_there_is_one()
    {
        Assert.AreEqual("#7", WorkItemAddress.Format(null, 7));
        Assert.AreEqual("contoso#7", WorkItemAddress.Format("contoso", 7));
    }
}
