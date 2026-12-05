using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Persistence;

/// <summary>The runbook an operator follows is exactly the SQL the tests run (FULFILLMENT_OPERATIONS.md section 5).</summary>
public sealed class RunbookDocumentTests
{
    [Fact]
    public void TheOperationsDocument_ContainsTheTestedRequeueVerbatim()
    {
        var document = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "operations", "FULFILLMENT_OPERATIONS.md")).ReplaceLineEndings("\n");

        Assert.Contains(FulfillmentRunbook.RequeueSql.ReplaceLineEndings("\n"), document, StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "EnterpriseCommerce.sln")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (EnterpriseCommerce.sln) was not found.");
    }
}
