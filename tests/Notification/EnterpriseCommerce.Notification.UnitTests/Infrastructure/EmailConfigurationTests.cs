using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Infrastructure;
using EnterpriseCommerce.Notification.Infrastructure.Email;
using EnterpriseCommerce.Notification.Infrastructure.Processing;
using EnterpriseCommerce.Notification.Infrastructure.Rendering;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.UnitTests.Infrastructure;

/// <summary>The validation of <c>Notification:Email</c> (ADR-041 sections 6 and 7) and how the host composes the sender from it.</summary>
public sealed class EmailConfigurationTests
{
    private static EmailOptions ValidSmtp() => new()
    {
        Provider = "Smtp",
        Host = "smtp.example.com",
        Port = 587,
        Security = "StartTls",
        Username = "notifier",
        Secret = "not-a-real-secret",
        FromAddress = "notifications@example.com",
        FromName = "EnterpriseCommerce",
    };

    private static EmailOptions ValidSink() => new()
    {
        Provider = "DevelopmentSink",
        Host = "127.0.0.1",
        Port = 1025,
        Security = "None",
        FromAddress = "notifications@example.com",
    };

    private static void AssertInvalid(EmailOptions options, bool isDevelopment, string expectedFragment)
    {
        var (settings, errors) = options.Evaluate(isDevelopment);

        Assert.Null(settings);
        Assert.Contains(errors, error => error.Contains(expectedFragment, StringComparison.Ordinal));
    }

    [Fact]
    public void ASmtpConfiguration_IsValid_OutsideDevelopment()
    {
        var (settings, errors) = ValidSmtp().Evaluate(isDevelopment: false);

        Assert.Empty(errors);
        Assert.NotNull(settings);
        Assert.Equal((EmailProviderKind.Smtp, "smtp.example.com", 587, SmtpSecurity.StartTls, "example.com"), (settings.Provider, settings.Host, settings.Port, settings.Security, settings.FromDomain));
        Assert.Equal(TimeSpan.FromSeconds(30), settings.Timeout);
        Assert.DoesNotContain("not-a-real-secret", settings.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void NoProvider_IsValidInDevelopment_AndRefusedOutsideIt()
    {
        var (settings, errors) = new EmailOptions().Evaluate(isDevelopment: true);

        Assert.Null(settings);
        Assert.Empty(errors);
        AssertInvalid(new EmailOptions(), isDevelopment: false, "Provider is required");
        AssertInvalid(new EmailOptions { Provider = "  " }, isDevelopment: false, "Provider is required");
    }

    [Theory]
    [InlineData("Sendgrid")]
    [InlineData("None")]
    [InlineData("1")]
    public void AnUnknownProvider_IsRefused_Everywhere(string provider)
    {
        var options = ValidSmtp();
        options.Provider = provider;

        AssertInvalid(options, isDevelopment: true, "Provider must be Smtp or DevelopmentSink");
        AssertInvalid(options, isDevelopment: false, "Provider must be Smtp or DevelopmentSink");
    }

    [Fact]
    public void TheDevelopmentSink_IsRefusedOutsideDevelopment_EvenWithALocalHost()
    {
        AssertInvalid(ValidSink(), isDevelopment: false, "DevelopmentSink is refused outside Development");
        Assert.Empty(ValidSink().Evaluate(isDevelopment: true).Errors);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData("127.0.0.1")]
    [InlineData("127.5.5.5")]
    [InlineData("::1")]
    [InlineData("mailpit")]
    public void TheDevelopmentSink_AcceptsOnlyLocalHosts(string host)
    {
        var options = ValidSink();
        options.Host = host;

        var (settings, errors) = options.Evaluate(isDevelopment: true);

        Assert.Empty(errors);
        Assert.Equal(EmailProviderKind.DevelopmentSink, settings!.Provider);
    }

    [Theory]
    [InlineData("smtp.example.com")]
    [InlineData("10.0.0.5")]
    [InlineData("mailpit.example.com")]
    [InlineData("localhost.example.com")]
    [InlineData("192.168.1.10")]
    [InlineData("::ffff:10.0.0.1")]
    public void TheDevelopmentSink_RefusesAnyOtherHost(string host)
    {
        var options = ValidSink();
        options.Host = host;

        AssertInvalid(options, isDevelopment: true, "Host must be localhost, a loopback address or mailpit");
    }

    [Fact]
    public void TheDevelopmentSink_TakesNoTlsAndNoAuthentication()
    {
        var withTls = ValidSink();
        withTls.Security = "StartTls";
        var withAuth = ValidSink();
        withAuth.Username = "notifier";
        var withSecret = ValidSink();
        withSecret.Secret = "x";

        AssertInvalid(withTls, isDevelopment: true, "Security must be None for DevelopmentSink");
        AssertInvalid(withAuth, isDevelopment: true, "must not be set for DevelopmentSink");
        AssertInvalid(withSecret, isDevelopment: true, "must not be set for DevelopmentSink");
    }

    [Fact]
    public void Smtp_RequiresTls_InEveryEnvironment()
    {
        var options = ValidSmtp();
        options.Security = "None";

        AssertInvalid(options, isDevelopment: false, "Security must be StartTls or SslOnConnect for Smtp");
        AssertInvalid(options, isDevelopment: true, "Security must be StartTls or SslOnConnect for Smtp");

        options.Security = "SslOnConnect";
        Assert.Empty(options.Evaluate(isDevelopment: false).Errors);
    }

    [Fact]
    public void Smtp_OutsideDevelopment_NeedsAUsernameAndASecret()
    {
        var noSecret = ValidSmtp();
        noSecret.Secret = null;
        var noUsername = ValidSmtp();
        noUsername.Username = "";
        var neither = ValidSmtp();
        neither.Username = null;
        neither.Secret = null;

        AssertInvalid(noSecret, isDevelopment: false, "Username and Secret");
        AssertInvalid(noUsername, isDevelopment: false, "Username and Secret");
        AssertInvalid(neither, isDevelopment: false, "Username and Secret are required outside Development");

        // Development may relay without authentication, but never with half of it.
        Assert.Empty(neither.Evaluate(isDevelopment: true).Errors);
        AssertInvalid(noSecret, isDevelopment: true, "must be set together");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void APortOutOfRange_IsRefused(int port)
    {
        var options = ValidSmtp();
        options.Port = port;

        AssertInvalid(options, isDevelopment: false, "Port must be 1 to 65535");
    }

    [Fact]
    public void AMissingHostOrSecurity_IsRefused()
    {
        var noHost = ValidSmtp();
        noHost.Host = " ";
        var noSecurity = ValidSmtp();
        noSecurity.Security = null;
        var badSecurity = ValidSmtp();
        badSecurity.Security = "Tls13";

        AssertInvalid(noHost, isDevelopment: false, "Host is required");
        AssertInvalid(noSecurity, isDevelopment: false, "Security is required");
        AssertInvalid(badSecurity, isDevelopment: false, "Security must be StartTls, SslOnConnect or None");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not an address")]
    [InlineData("no-domain@")]
    [InlineData("@example.com")]
    [InlineData("Name <a@example.com>")]
    [InlineData("a@example.com\r\nBcc: b@example.com")]
    public void ABadFromAddress_IsRefused(string? from)
    {
        var options = ValidSmtp();
        options.FromAddress = from;

        AssertInvalid(options, isDevelopment: false, "FromAddress must be an address");
    }

    [Fact]
    public void ABadFromName_IsRefused()
    {
        var tooLong = ValidSmtp();
        tooLong.FromName = new string('x', 101);
        var control = ValidSmtp();
        control.FromName = "Shop\r\nBcc: x";

        AssertInvalid(tooLong, isDevelopment: false, "FromName must be");
        AssertInvalid(control, isDevelopment: false, "FromName must be");
    }

    [Theory]
    [InlineData("00:00:00.500")]
    [InlineData("00:05:01")]
    [InlineData("-00:00:01")]
    public void ATimeoutOutOfRange_IsRefused(string timeout)
    {
        var options = ValidSmtp();
        options.Timeout = TimeSpan.Parse(timeout, System.Globalization.CultureInfo.InvariantCulture);

        AssertInvalid(options, isDevelopment: false, "Timeout must be 1 second to 5 minutes");
    }

    [Fact]
    public void TheLeaseRule_UsesTheSmtpTimeout()
    {
        var options = new NotificationDeliveryOptions { LeaseDuration = TimeSpan.FromSeconds(59) };
        var declaration = new OutboundTimeoutDeclaration("smtp", ValidSmtp().Timeout);

        Assert.Single(options.Validate([declaration]));
        options.LeaseDuration = TimeSpan.FromSeconds(60);
        Assert.Empty(options.Validate([declaration]));
    }

    // ---- composition ----

    private static ServiceProvider Compose(bool? development, IDictionary<string, string?> settings, Action<IServiceCollection>? configure = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        if (development is { } isDevelopment)
        {
            services.AddSingleton<IHostEnvironment>(new FakeEnvironment(isDevelopment ? Environments.Development : Environments.Production));
        }

        configure?.Invoke(services);
        services.AddNotificationInfrastructure(configuration);
        return services.BuildServiceProvider();
    }

    private static Dictionary<string, string?> Settings(params (string Key, string Value)[] pairs)
    {
        var values = new Dictionary<string, string?> { ["ConnectionStrings:NotificationDatabase"] = "Server=unused" };
        foreach (var (key, value) in pairs)
        {
            values[$"Notification:{key}"] = value;
        }

        return values;
    }

    [Fact]
    public void WithNoProvider_InDevelopment_TheRefusingSenderStays_AndTheRealRendererIsUsed()
    {
        using var provider = Compose(development: true, Settings());

        Assert.Equal("NotConfiguredEmailSender", provider.GetRequiredService<IEmailSender>().GetType().Name);
        Assert.IsType<TemplateRenderer>(provider.GetRequiredService<ITemplateRenderer>());
    }

    [Fact]
    public void WithTheDevelopmentSink_InDevelopment_TheSmtpAdapterIsRegistered()
    {
        using var provider = Compose(
            development: true,
            Settings(("Email:Provider", "DevelopmentSink"), ("Email:Host", "localhost"), ("Email:Port", "1025"), ("Email:Security", "None"), ("Email:FromAddress", "notifications@example.com")));

        Assert.IsType<SmtpEmailSender>(provider.GetRequiredService<IEmailSender>());
    }

    [Fact]
    public void WithTheDevelopmentSink_OutsideDevelopment_TheHostRefusesToStart()
    {
        using var provider = Compose(
            development: false,
            Settings(("Email:Provider", "DevelopmentSink"), ("Email:Host", "localhost"), ("Email:Port", "1025"), ("Email:Security", "None"), ("Email:FromAddress", "notifications@example.com")));

        var failure = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<EmailOptions>>().Value);

        Assert.Contains("DevelopmentSink is refused outside Development", failure.Message, StringComparison.Ordinal);
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IEmailSender>());
    }

    [Fact]
    public void WithoutAHostEnvironment_TheStrictRulesApply()
    {
        using var provider = Compose(development: null, Settings());

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<EmailOptions>>().Value);
    }

    [Fact]
    public void AnEmailTimeoutLongerThanHalfTheLease_RefusesTheDeliverySettings()
    {
        using var provider = Compose(
            development: false,
            Settings(
                ("Email:Provider", "Smtp"), ("Email:Host", "smtp.example.com"), ("Email:Port", "587"), ("Email:Security", "StartTls"), ("Email:Username", "u"),
                ("Email:Secret", "s"), ("Email:FromAddress", "notifications@example.com"), ("Email:Timeout", "00:00:40"), ("Delivery:LeaseDuration", "00:01:00"), ("ServiceClient:TokenEndpoint", "https://identity.example.com/connect/token"), ("ServiceClient:PrivateKeyPath", "/keys/unused.pem"), ("ServiceClient:Issuer", "https://identity.example.com/"), ("OrderContexts:BaseAddress", "https://order.example.com/"), ("MerchantRecipients:BaseAddress", "https://tenant-merchant.example.com/"), ("RecipientAddresses:BaseAddress", "https://identity.example.com/")));

        var failure = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<NotificationDeliveryOptions>>().Value);

        Assert.Contains("lease must be at least 2 times", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ALeaseTwiceTheEmailTimeout_IsAccepted()
    {
        using var provider = Compose(
            development: false,
            Settings(
                ("Email:Provider", "Smtp"), ("Email:Host", "smtp.example.com"), ("Email:Port", "587"), ("Email:Security", "StartTls"), ("Email:Username", "u"),
                ("Email:Secret", "s"), ("Email:FromAddress", "notifications@example.com"), ("Email:Timeout", "00:00:40"), ("Delivery:LeaseDuration", "00:01:20"), ("ServiceClient:TokenEndpoint", "https://identity.example.com/connect/token"), ("ServiceClient:PrivateKeyPath", "/keys/unused.pem"), ("ServiceClient:Issuer", "https://identity.example.com/"), ("OrderContexts:BaseAddress", "https://order.example.com/"), ("MerchantRecipients:BaseAddress", "https://tenant-merchant.example.com/"), ("RecipientAddresses:BaseAddress", "https://identity.example.com/")));

        Assert.Equal(TimeSpan.FromSeconds(80), provider.GetRequiredService<IOptions<NotificationDeliveryOptions>>().Value.LeaseDuration);
        Assert.IsType<SmtpEmailSender>(provider.GetRequiredService<IEmailSender>());
    }

    [Fact]
    public void ARegisteredSender_WinsOverTheConfiguredOne()
    {
        using var provider = Compose(development: true, Settings(), services => services.AddSingleton<IEmailSender>(new StubSender()));

        Assert.IsType<StubSender>(provider.GetRequiredService<IEmailSender>());
    }

    [Fact]
    public void ATemplateDefaultCulture_ThatIsNotShipped_RefusesTheOptions()
    {
        using var provider = Compose(development: true, Settings(("Templates:DefaultCulture", "fr")));

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<TemplateOptions>>().Value);
    }

    [Fact]
    public void ATemplateDefaultCulture_OfTr_IsUsedByTheRenderer()
    {
        using var provider = Compose(development: true, Settings(("Templates:DefaultCulture", "tr")));

        var email = provider.GetRequiredService<ITemplateRenderer>().Render(
            Notification.Domain.Notifications.NotificationKind.OrderExpired, 1, "fr", new Dictionary<string, string> { ["orderNumber"] = "EC-0000000042" }, null);

        Assert.Equal("tr", email.Culture);
    }

    private sealed class StubSender : IEmailSender
    {
        public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken) =>
            Task.FromResult(EmailSendResult.Accepted(TimeSpan.Zero));
    }

    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "test";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
