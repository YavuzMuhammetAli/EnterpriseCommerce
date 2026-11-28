using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;

namespace EnterpriseCommerce.BuildingBlocks.Messaging.UnitTests;

/// <summary>The version selection of ADR-023 section 7: the result depends only on (S, p, P), never on arrival order.</summary>
public sealed class VersionSelectorTests
{
    public static TheoryData<int[], int, int[], int?> Table() => new()
    {
        // C1: v1 supported, v2 unsupported, dual-published fact.
        { [1], 1, [1, 2], 1 },

        // C2: v1 unsupported, v2 supported.
        { [2], 2, [1, 2], 2 },

        // C3a and C3b: both supported, the preference decides.
        { [1, 2], 2, [1, 2], 2 },
        { [1, 2], 1, [1, 2], 1 },

        // C3c: a fact published only in the non-preferred version falls back to it.
        { [1, 2], 2, [1], 1 },
        { [1, 2], 1, [2], 2 },

        // The fallback is the highest common version.
        { [1, 2, 3], 3, [1, 2], 2 },

        // No version in common: unsupported.
        { [1], 1, [2], null },
        { [2, 3], 3, [1], null },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void TheSelectedVersion_FollowsTheTable(int[] supported, int preferred, int[] published, int? expected)
    {
        Assert.Equal(expected, VersionSelector.Select(supported.ToHashSet(), preferred, published));
    }

    [Fact]
    public void TheSelection_DoesNotDependOnTheOrderOfPublishedVersions()
    {
        var supported = new HashSet<int> { 1, 2, 3 };

        Assert.Equal(VersionSelector.Select(supported, 2, [1, 2, 3]), VersionSelector.Select(supported, 2, [3, 1, 2]));
        Assert.Equal(VersionSelector.Select(supported, 3, [2, 1]), VersionSelector.Select(supported, 3, [1, 2]));
    }

    [Fact]
    public void APreferredVersionOutsideTheSupportedSet_IsAProgrammingError()
    {
        Assert.Throws<ArgumentException>(() => VersionSelector.Select(new HashSet<int> { 1 }, 2, [1]));
    }
}
