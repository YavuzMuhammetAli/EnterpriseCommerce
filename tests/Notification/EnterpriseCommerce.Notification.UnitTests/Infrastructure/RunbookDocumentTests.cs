using EnterpriseCommerce.Notification.Infrastructure.Processing;

namespace EnterpriseCommerce.Notification.UnitTests.Infrastructure;

/// <summary>The runbook an operator follows is exactly the SQL the tests run (NOTIFICATION_OPERATIONS.md section 6).</summary>
public sealed class RunbookDocumentTests
{
    [Fact]
    public void TheOperationsDocument_ContainsTheTestedRequeueVerbatim()
    {
        Assert.Contains(OperatorRunbook.RequeueSql.ReplaceLineEndings("\n"), Document(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheOperationsDocument_ContainsTheInterventionListVerbatim()
    {
        Assert.Contains(OperatorRunbook.InterventionListSql.ReplaceLineEndings("\n"), Document(), StringComparison.Ordinal);
    }

    private static string Document() =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "operations", "NOTIFICATION_OPERATIONS.md")).ReplaceLineEndings("\n");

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
