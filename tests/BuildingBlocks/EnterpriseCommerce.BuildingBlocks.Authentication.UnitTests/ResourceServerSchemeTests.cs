using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace EnterpriseCommerce.BuildingBlocks.Authentication.UnitTests;

/// <summary>
/// The named schemes of the resource-server block: one scheme per audience group, and the unchanged default scheme every
/// other service uses. Validation is exercised with the schemes' real validation parameters and a local signing key (the
/// key-fetching metadata is the only part replaced).
/// </summary>
public sealed class ResourceServerSchemeTests
{
    private const string Issuer = "https://identity.test/";

    private static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "test" };

    private static IOptionsMonitor<JwtBearerOptions> Options(Action<AuthenticationBuilder> register)
    {
        var services = new ServiceCollection();
        register(services.AddAuthentication());
        return services.BuildServiceProvider().GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();
    }

    private static ResourceServerTokenSettings Settings(params string[] audiences) => new(Issuer, null, audiences, RequireHttpsMetadata: true);

    private static string Token(string audience, string type = ResourceServerAuthentication.AccessTokenType) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Subject = new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("sub", "user-1")]),
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.RsaSha256),
            AdditionalHeaderClaims = new Dictionary<string, object> { ["typ"] = type },
        });

    private static async Task<bool> IsValidAsync(JwtBearerOptions options, string token)
    {
        var parameters = options.TokenValidationParameters.Clone();
        parameters.IssuerSigningKey = SigningKey;
        return (await new JsonWebTokenHandler().ValidateTokenAsync(token, parameters)).IsValid;
    }

    [Fact]
    public async Task ANamedScheme_ValidatesItsOwnAudienceOnly()
    {
        var options = Options(builder => builder.AddResourceServerJwtBearerScheme("merchant", Settings("ec-merchant")));
        var merchant = options.Get("merchant");

        Assert.True(await IsValidAsync(merchant, Token("ec-merchant")));
        Assert.False(await IsValidAsync(merchant, Token("ec-storefront")));
        Assert.False(await IsValidAsync(merchant, Token("ec-merchant", type: "JWT")));
    }

    [Fact]
    public async Task TwoSchemesSideBySide_DoNotLeakAudiences()
    {
        var options = Options(builder => builder
            .AddResourceServerJwtBearerScheme("merchant", Settings("ec-merchant"))
            .AddResourceServerJwtBearerScheme("customer", Settings("ec-storefront")));
        var merchant = options.Get("merchant");
        var customer = options.Get("customer");

        Assert.Equal(["ec-merchant"], merchant.TokenValidationParameters.ValidAudiences);
        Assert.Equal(["ec-storefront"], customer.TokenValidationParameters.ValidAudiences);
        Assert.True(await IsValidAsync(merchant, Token("ec-merchant")));
        Assert.False(await IsValidAsync(merchant, Token("ec-storefront")));
        Assert.True(await IsValidAsync(customer, Token("ec-storefront")));
        Assert.False(await IsValidAsync(customer, Token("ec-merchant")));
    }

    [Fact]
    public async Task TheDelegatingMethod_StillRegistersTheDefaultSchemeWithEveryAudience()
    {
        var services = new ServiceCollection();
        services.AddResourceServerJwtBearer(Settings("payment-api", "ec-storefront"));
        var provider = services.BuildServiceProvider();

        var defaults = provider.GetRequiredService<IOptions<AuthenticationOptions>>().Value;
        var options = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);

        Assert.Equal(JwtBearerDefaults.AuthenticationScheme, defaults.DefaultScheme);
        Assert.Equal(Issuer, options.Authority);
        Assert.Equal(Issuer, options.TokenValidationParameters.ValidIssuer);
        Assert.Equal(["payment-api", "ec-storefront"], options.TokenValidationParameters.ValidAudiences);
        Assert.Equal([ResourceServerAuthentication.Algorithm], options.TokenValidationParameters.ValidAlgorithms);
        Assert.Equal([ResourceServerAuthentication.AccessTokenType], options.TokenValidationParameters.ValidTypes);
        Assert.Equal(ResourceServerAuthentication.ClockSkew, options.TokenValidationParameters.ClockSkew);
        Assert.False(options.MapInboundClaims);
        Assert.True(options.RequireHttpsMetadata);
        Assert.True(await IsValidAsync(options, Token("payment-api")));
        Assert.True(await IsValidAsync(options, Token("ec-storefront")));
        Assert.False(await IsValidAsync(options, Token("ec-merchant")));
    }

    [Fact]
    public void ASchemeWithoutAudiences_IsRefused()
    {
        var builder = new ServiceCollection().AddAuthentication();

        Assert.Throws<ArgumentException>(() => builder.AddResourceServerJwtBearerScheme("merchant", Settings()));
    }
}
