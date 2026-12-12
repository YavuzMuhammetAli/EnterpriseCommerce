using System.Text.Json;
using System.Text.RegularExpressions;

namespace EnterpriseCommerce.ArchitectureTests;

/// <summary>
/// Notification's email provider boundary (ADR-041): the SMTP library lives in Notification's Infrastructure project only, no
/// committed configuration enables the development sink, and no committed configuration holds an SMTP secret.
/// </summary>
public sealed partial class NotificationEmailBoundaryTests
{
    private const string AllowedProject = "EnterpriseCommerce.Notification.Infrastructure";

    private static readonly string[] SmtpPackages = ["MailKit", "MimeKit"];

    private static readonly string[] SmtpAssemblyPrefixes = ["MailKit", "MimeKit"];

    [GeneratedRegex(@"Notification__Email__(?<name>Provider|Secret)\s*[=:]\s*(?<value>[^\s#]*)", RegexOptions.IgnoreCase)]
    private static partial Regex EnvironmentAssignmentPattern();

    public static TheoryData<string> AllSourceProjects() => [.. Repository.SourceProjects.Select(project => project.Name)];

    public static TheoryData<string> ServiceAssemblies() => CompiledDependencyTests.ServiceAssemblies();

    [Theory]
    [MemberData(nameof(AllSourceProjects))]
    public void TheSmtpLibrary_IsDeclaredOnlyByNotificationInfrastructure(string projectName)
    {
        var project = Repository.SourceProjects.Single(candidate => candidate.Name == projectName);
        var declares = project.PackageReferences.Any(package => SmtpPackages.Contains(package, StringComparer.OrdinalIgnoreCase));

        Assert.False(declares && projectName != AllowedProject, $"{projectName} declares MailKit or MimeKit. Only {AllowedProject} may (ADR-041 section 2).");
    }

    [Fact]
    public void NotificationInfrastructure_DeclaresTheSmtpLibrary()
    {
        var project = Assert.Single(Repository.SourceProjects, candidate => candidate.Name == AllowedProject);

        Assert.Contains("MailKit", project.PackageReferences);
    }

    [Theory]
    [MemberData(nameof(ServiceAssemblies))]
    public void TheSmtpLibrary_IsCompiledIntoNotificationInfrastructureOnly(string assemblyName)
    {
        var references = CompiledDependencyTests.ReferencedAssemblyNames(assemblyName)
            .Where(name => SmtpAssemblyPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)));

        Assert.False(references.Any() && assemblyName != AllowedProject, $"{assemblyName} references the SMTP library.");
    }

    [Fact]
    public void NoTestProject_DeclaresTheSmtpPackageItself()
    {
        // The Notification tests parse messages with MimeKit that flows transitively from the Infrastructure project; no test
        // project adds the package itself, so Central Package Management keeps one declaration.
        var violations = Directory.EnumerateFiles(Path.Combine(Repository.Root, "tests"), "*.csproj", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))
            .Where(path => SmtpPackages.Any(package => File.ReadAllText(path).Contains($"Include=\"{package}\"", StringComparison.OrdinalIgnoreCase)))
            .Select(path => Path.GetRelativePath(Repository.Root, path));

        Assert.Empty(violations);
    }

    [Fact]
    public void NoCommittedNotificationConfiguration_EnablesTheDevelopmentSink()
    {
        var violations = new List<string>();
        foreach (var file in NotificationSettingsFiles())
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
            if (TryGetEmailSection(json.RootElement, out var email)
                && email.TryGetProperty("Provider", out var provider)
                && provider.ValueKind == JsonValueKind.String
                && string.Equals(provider.GetString(), "DevelopmentSink", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add(Path.GetRelativePath(Repository.Root, file));
            }
        }

        foreach (var assignment in CommittedEnvironmentAssignments())
        {
            if (assignment.Name.Equals("Provider", StringComparison.OrdinalIgnoreCase) && assignment.Value.Trim('"', '\'').Equals("DevelopmentSink", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add(assignment.File);
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void NoCommittedConfiguration_HoldsAnSmtpSecret()
    {
        var violations = new List<string>();
        foreach (var file in NotificationSettingsFiles())
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
            if (TryGetEmailSection(json.RootElement, out var email)
                && email.TryGetProperty("Secret", out var secret)
                && (secret.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(secret.GetString())))
            {
                violations.Add(Path.GetRelativePath(Repository.Root, file));
            }
        }

        foreach (var assignment in CommittedEnvironmentAssignments())
        {
            if (assignment.Name.Equals("Secret", StringComparison.OrdinalIgnoreCase) && assignment.Value.Trim('"', '\'').Length > 0 && !assignment.Value.StartsWith("${", StringComparison.Ordinal))
            {
                violations.Add(assignment.File);
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void TheNotificationSettingsFiles_AreFound()
    {
        // Guards the scans above: they must never pass because they looked at nothing.
        Assert.NotEmpty(NotificationSettingsFiles());
    }

    private static List<string> NotificationSettingsFiles() =>
        Directory.EnumerateFiles(Path.Combine(Repository.Root, "src", "Services", "Notification"), "appsettings*.json", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))
            .ToList();

    private static bool TryGetEmailSection(JsonElement root, out JsonElement email)
    {
        email = default;
        return root.TryGetProperty("Notification", out var notification) && notification.ValueKind == JsonValueKind.Object && notification.TryGetProperty("Email", out email);
    }

    /// <summary>Every <c>Notification__Email__Provider</c> or <c>__Secret</c> assignment in a committed deployment file.</summary>
    private static IEnumerable<(string File, string Name, string Value)> CommittedEnvironmentAssignments()
    {
        var deploy = Path.Combine(Repository.Root, "deploy");
        if (!Directory.Exists(deploy))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(deploy, "*", SearchOption.AllDirectories)
                     .Where(path => Path.GetFileName(path) != ".env")
                     .Where(path => path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
                         || path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
                         || path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                         || path.Contains(".env", StringComparison.OrdinalIgnoreCase)))
        {
            var text = File.ReadAllText(file);
            foreach (Match match in EnvironmentAssignmentPattern().Matches(text))
            {
                yield return (Path.GetRelativePath(Repository.Root, file), match.Groups["name"].Value, match.Groups["value"].Value);
            }
        }
    }
}
