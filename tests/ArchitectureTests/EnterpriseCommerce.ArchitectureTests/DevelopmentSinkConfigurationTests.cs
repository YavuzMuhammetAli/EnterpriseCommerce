using System.Text.Json;

namespace EnterpriseCommerce.ArchitectureTests;

/// <summary>
/// No development mail sink ships enabled (ADR-041 section 7, ADR-042 section 7). Identity's own sink was retired in Phase 10;
/// Notification's <c>DevelopmentSink</c> provider is a configuration choice that only a developer's environment makes, so no
/// committed settings file may select it, and no file may bring back Identity's retired sink settings.
/// </summary>
public sealed class DevelopmentSinkConfigurationTests
{
    private static IEnumerable<string> CommittedSettingsFiles() =>
        Directory.EnumerateFiles(Path.Combine(Repository.Root, "src"), "appsettings*.json", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(segment => segment is "bin" or "obj"));

    private static JsonDocument Parse(string file) =>
        JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });

    [Fact]
    public void NoCommittedConfiguration_SelectsNotificationsDevelopmentSink()
    {
        var violations = new List<string>();
        foreach (var file in CommittedSettingsFiles())
        {
            using var json = Parse(file);
            if (json.RootElement.TryGetProperty("Notification", out var notification)
                && notification.TryGetProperty("Email", out var email)
                && email.TryGetProperty("Provider", out var provider)
                && string.Equals(provider.GetString(), "DevelopmentSink", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add(Path.GetRelativePath(Repository.Root, file));
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void NoCommittedConfiguration_BringsBackIdentitysRetiredMailSink()
    {
        var violations = new List<string>();
        foreach (var file in CommittedSettingsFiles())
        {
            using var json = Parse(file);
            if (json.RootElement.TryGetProperty("Identity", out var identity) && identity.TryGetProperty("DevelopmentMailSink", out _))
            {
                violations.Add(Path.GetRelativePath(Repository.Root, file));
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void NoSourceProject_IsADevelopmentOnlyAdapter() =>
        Assert.DoesNotContain(Repository.SourceProjects, project => project.Name.Contains(".Dev", StringComparison.Ordinal));
}
