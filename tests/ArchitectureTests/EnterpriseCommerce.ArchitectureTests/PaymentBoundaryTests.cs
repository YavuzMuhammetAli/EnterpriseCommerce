using System.Reflection;

namespace EnterpriseCommerce.ArchitectureTests;

/// <summary>
/// The payment boundaries (ADR-034 sections 1 and 4): the simulated provider lives only in Payment's Infrastructure,
/// behind the provider port, so the domain and the use cases never depend on it; and no Payment type holds card data,
/// because payments are simulated and raw card data is never collected, stored or processed.
/// </summary>
public sealed class PaymentBoundaryTests
{
    private const string SimulatedNamespace = "EnterpriseCommerce.Payment.Infrastructure.Providers.Simulated";

    /// <summary>Member-name words that would mean a service handles raw card data.</summary>
    private static readonly string[] CardDataWords = ["CardNumber", "Cvv", "Cvc", "Cardholder", "CardExpiry", "ExpiryMonth", "ExpiryYear", "Pan"];

    public static TheoryData<string> PaymentAssemblies() =>
        [.. SourceProject.Layers.Select(layer => $"EnterpriseCommerce.Payment.{layer}")];

    [Fact]
    public void TheSimulatedProvider_LivesOnlyInPaymentInfrastructure()
    {
        var elsewhere = CompiledDependencyTests.ImplementedServices
            .SelectMany(service => SourceProject.Layers.Select(layer => $"EnterpriseCommerce.{service}.{layer}"))
            .Where(name => name != "EnterpriseCommerce.Payment.Infrastructure")
            .SelectMany(name => Assembly.Load(name).GetTypes())
            .Where(type => type.Name.Contains("Simulated", StringComparison.Ordinal) || (type.Namespace ?? string.Empty).StartsWith(SimulatedNamespace, StringComparison.Ordinal))
            .Select(type => type.FullName);

        Assert.Empty(elsewhere);
        Assert.Contains(Assembly.Load("EnterpriseCommerce.Payment.Infrastructure").GetTypes(), type => type.Namespace == SimulatedNamespace);
    }

    [Theory]
    [MemberData(nameof(PaymentAssemblies))]
    public void NoPaymentType_HoldsCardData(string assemblyName)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        var violations = Assembly.Load(assemblyName).GetTypes()
            .SelectMany(type => type.GetProperties(all).Select(property => property.Name)
                .Concat(type.GetFields(all).Select(field => field.Name.TrimStart('_', '<')))
                .Select(member => (Type: type.FullName, Member: member)))
            .Where(entry => CardDataWords.Any(word => IsWord(entry.Member, word)))
            .Select(entry => $"{entry.Type}.{entry.Member}");

        Assert.Empty(violations);
    }

    /// <summary>Whether <paramref name="word"/> is a whole PascalCase word of <paramref name="name"/> (so "Pan" never matches "Company").</summary>
    private static bool IsWord(string name, string word)
    {
        for (var index = name.IndexOf(word, StringComparison.OrdinalIgnoreCase); index >= 0; index = name.IndexOf(word, index + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = index + word.Length;
            var startsWord = index == 0 || char.IsUpper(name[index]) || !char.IsLetter(name[index - 1]);
            var endsWord = end == name.Length || char.IsUpper(name[end]) || !char.IsLetter(name[end]);
            if (startsWord && endsWord)
            {
                return true;
            }
        }

        return false;
    }
}
