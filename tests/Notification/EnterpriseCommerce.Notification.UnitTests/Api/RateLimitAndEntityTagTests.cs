using EnterpriseCommerce.Notification.Api.Common;
using EnterpriseCommerce.Notification.Api.Hosting;
using EnterpriseCommerce.Notification.Application.Common;
using Microsoft.AspNetCore.Http;

namespace EnterpriseCommerce.Notification.UnitTests.Api;

/// <summary>The limiter settings and the limiter of the public routes, and the tag of the preferences (NOTIFICATION_API_CONTRACT.md sections 2.2 and 4).</summary>
public sealed class RateLimitAndEntityTagTests
{
    [Fact]
    public void TheDefaults_AreValid() => Assert.Empty(new NotificationRateLimitSettings().Validate());

    [Theory]
    [InlineData(0, 60)]
    [InlineData(-1, 60)]
    [InlineData(10_001, 60)]
    [InlineData(60, 0)]
    [InlineData(60, 3_601)]
    public void ALimitOrWindowOutOfRange_IsRefused(int permits, int windowSeconds) =>
        Assert.NotEmpty(new NotificationRateLimitSettings { PermitLimit = permits, WindowSeconds = windowSeconds }.Validate());

    [Fact]
    public void ASubject_IsLimitedAlone()
    {
        using var limiter = new SubjectRateLimiter(new NotificationRateLimitSettings { PermitLimit = 2, WindowSeconds = 30 });

        Assert.Null(limiter.TryAcquire("a"));
        Assert.Null(limiter.TryAcquire("a"));
        var wait = limiter.TryAcquire("a");

        Assert.NotNull(wait);
        Assert.InRange(wait.Value, 1, 30);
        Assert.Null(limiter.TryAcquire("b"));
        Assert.Null(limiter.TryAcquire("b"));
        Assert.NotNull(limiter.TryAcquire("b"));
    }

    [Theory]
    [InlineData("\"0\"", 0)]
    [InlineData("\"7\"", 7)]
    [InlineData("\"9223372036854775807\"", long.MaxValue)]
    public void AStrongQuotedNumber_IsAVersion(string header, long version)
    {
        var precondition = Read(header);

        Assert.Equal((EntityTagKind.Version, version), (precondition.Kind, precondition.Version));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("W/\"1\"")]
    [InlineData("1")]
    [InlineData("\"\"")]
    [InlineData("\"-1\"")]
    [InlineData("\"1.5\"")]
    [InlineData("\"a\"")]
    [InlineData("\"9223372036854775808\"")]
    [InlineData("\"1\", \"2\"")]
    public void Anything_ElseThatIsPresent_IsMalformed(string header) => Assert.Equal(EntityTagKind.Malformed, Read(header).Kind);

    [Fact]
    public void NoHeader_IsMissing()
    {
        var context = new DefaultHttpContext();

        Assert.Equal(EntityTagKind.Missing, EntityTags.ReadIfMatch(context.Request).Kind);
    }

    [Fact]
    public void TheTag_IsTheQuotedVersion() => Assert.Equal("\"12\"", EntityTags.Of(12));

    private static EntityTagPrecondition Read(string header)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.IfMatch = header;
        return EntityTags.ReadIfMatch(context.Request);
    }
}
