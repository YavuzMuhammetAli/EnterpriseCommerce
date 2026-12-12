using System.Net;
using System.Text.RegularExpressions;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Infrastructure.Rendering;

namespace EnterpriseCommerce.Notification.UnitTests.Infrastructure;

/// <summary>The renderer and the embedded templates (ADR-040 section 9, PHASE_10 section 8).</summary>
public sealed partial class TemplateRendererTests
{
    private const string Link = "https://accounts.example.test/account/confirm?token=a+b&next=%2Fhome";

    private static readonly string[] Cultures = ["en", "tr"];

    [GeneratedRegex(@"\{\{([#/]?)([A-Za-z0-9]+)\}\}")]
    private static partial Regex PlaceholderPattern();

    public static TheoryData<string, string> KindsAndCultures()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in NotificationKind.All)
        {
            foreach (var culture in Cultures)
            {
                data.Add(kind.Key, culture);
            }
        }

        return data;
    }

    private static TemplateRenderer Renderer(string defaultCulture = "en") => new(defaultCulture);

    private static Dictionary<string, string> Sample(NotificationKind kind, bool withOptional = true)
    {
        var values = new Dictionary<string, string>();
        foreach (var spec in kind.Keys.Where(spec => spec.IsRequired || withOptional))
        {
            values[spec.Name] = spec.Format switch
            {
                TemplateValueFormat.OrderNumber => "EC-0000000042",
                TemplateValueFormat.Amount => "1234.5",
                TemplateValueFormat.CurrencyCode => "EUR",
                TemplateValueFormat.CarrierName => "Parcel Express",
                _ => "TRACK-123",
            };
        }

        return values;
    }

    private static RenderedEmail Render(NotificationKind kind, string culture, IReadOnlyDictionary<string, string>? data = null, TemplateRenderer? renderer = null) =>
        (renderer ?? Renderer()).Render(kind, kind.TemplateVersion, culture, data ?? Sample(kind), kind.IsSecurityEmail ? Link : null);

    private static NotificationKind Kind(string key) => NotificationKind.TryParse(key, out var kind) ? kind : throw new InvalidOperationException(key);

    [Theory]
    [MemberData(nameof(KindsAndCultures))]
    public void EveryKindAndCulture_Renders_WithSampleData(string key, string culture)
    {
        var kind = Kind(key);

        var email = Render(kind, culture);

        Assert.Equal((kind.TemplateVersion, culture), (email.TemplateVersion, email.Culture));
        Assert.False(string.IsNullOrWhiteSpace(email.Subject));
        Assert.DoesNotContain('\r', email.Subject);
        Assert.DoesNotContain('\n', email.Subject);
        Assert.DoesNotContain("{{", email.Subject + email.TextBody + email.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("}}", email.Subject + email.TextBody + email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains($"<html lang=\"{culture}\">", email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("<meta charset=\"utf-8\">", email.HtmlBody, StringComparison.Ordinal);

        // No remote images, no scripts, no tracking, and no link except the security link.
        Assert.DoesNotContain("<img", email.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", email.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<table", email.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(kind.IsSecurityEmail, email.HtmlBody.Contains("http", StringComparison.Ordinal));
        Assert.Equal(kind.IsSecurityEmail, email.TextBody.Contains("http", StringComparison.Ordinal));

        foreach (var spec in kind.Keys.Where(spec => spec.IsRequired && spec.Name != TemplateKeys.Currency))
        {
            Assert.Contains(spec.Name == TemplateKeys.Total ? (culture == "tr" ? "1.234,50" : "1,234.50") : Sample(kind)[spec.Name], email.TextBody, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("account-confirmation", "en")]
    [InlineData("password-reset", "tr")]
    public void ASecurityEmail_CarriesTheLink_VerbatimInText_AndEncodedInHtml(string key, string culture)
    {
        var email = Render(Kind(key), culture, new Dictionary<string, string>());

        Assert.Contains(Link, email.TextBody, StringComparison.Ordinal);
        Assert.DoesNotContain(Link, email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("&amp;next=", email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("href=\"", email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains(Link, WebUtility.HtmlDecode(email.HtmlBody), StringComparison.Ordinal);
        Assert.DoesNotContain(Link, email.Subject, StringComparison.Ordinal);
    }

    [Fact]
    public void ASecurityEmail_NeedsALink_AndOtherKindsTakeNone()
    {
        var renderer = Renderer();

        Assert.Throws<TemplateRenderException>(() => renderer.Render(NotificationKind.AccountConfirmation, 1, "en", new Dictionary<string, string>(), null));
        Assert.Throws<TemplateRenderException>(() => renderer.Render(NotificationKind.AccountConfirmation, 1, "en", new Dictionary<string, string>(), string.Empty));
        Assert.Throws<TemplateRenderException>(() => renderer.Render(NotificationKind.OrderExpired, 1, "en", Sample(NotificationKind.OrderExpired), Link));
    }

    [Fact]
    public void Values_AreHtmlEncodedInHtml_AndVerbatimInText()
    {
        var data = Sample(NotificationKind.ShipmentDispatched);
        data[TemplateKeys.CarrierName] = "A&B \"x\" 'y' <script>alert(1)</script>";

        var email = Render(NotificationKind.ShipmentDispatched, "en", data);

        Assert.DoesNotContain("<script", email.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("A&amp;B &quot;x&quot; &#x27;y&#x27; &lt;script&gt;alert(1)&lt;/script&gt;", email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("A&B \"x\" 'y' <script>alert(1)</script>", email.TextBody, StringComparison.Ordinal);
    }

    [Fact]
    public void ASubject_NeverHoldsALineBreak_SoAValueCannotInjectAHeader()
    {
        var data = Sample(NotificationKind.OrderConfirmed);
        data[TemplateKeys.OrderNumber] = "EC-1\r\nBcc: evil@example.test\nX: y\u0007";

        var email = Render(NotificationKind.OrderConfirmed, "en", data);

        Assert.DoesNotContain('\r', email.Subject);
        Assert.DoesNotContain('\n', email.Subject);
        Assert.Equal("Your order EC-1 Bcc: evil@example.test X: y is confirmed", email.Subject);
    }

    [Fact]
    public void TheTextPart_NormalizesLineBreaks_AndDropsControlCharacters()
    {
        var data = Sample(NotificationKind.ShipmentDispatched);
        data[TemplateKeys.TrackingReference] = "a\r\nb\rc\u0007d";

        var email = Render(NotificationKind.ShipmentDispatched, "en", data);

        Assert.DoesNotContain('\r', email.TextBody);
        Assert.DoesNotContain('\u0007', email.TextBody);
        Assert.Contains("Tracking reference: a\nb\ncd", email.TextBody, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en", "Tracking reference")]
    [InlineData("tr", "Takip numarası")]
    public void TheTrackingReference_IsShownOnlyWhenPresent(string culture, string label)
    {
        var kind = NotificationKind.ShipmentDispatched;

        var with = Render(kind, culture, Sample(kind));
        var without = Render(kind, culture, Sample(kind, withOptional: false));

        Assert.Contains($"{label}: TRACK-123", with.TextBody, StringComparison.Ordinal);
        Assert.Contains("TRACK-123", with.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain(label, without.TextBody + without.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("\n\n\n", without.TextBody, StringComparison.Ordinal);
        Assert.Contains("Parcel Express", without.TextBody + without.HtmlBody, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1234.5", "en", "1,234.50")]
    [InlineData("1234.5", "tr", "1.234,50")]
    [InlineData("59.90", "tr", "59,90")]
    [InlineData("0.5", "en", "0.50")]
    [InlineData("1000000", "tr", "1.000.000,00")]
    public void TheTotal_IsFormattedWithTheCulturesSeparators_NotTheMachines(string total, string culture, string expected)
    {
        var data = Sample(NotificationKind.OrderConfirmed);
        data[TemplateKeys.Total] = total;

        var email = Render(NotificationKind.OrderConfirmed, culture, data);

        Assert.Contains($"{expected} EUR", email.TextBody, StringComparison.Ordinal);
        Assert.Contains($"{expected} EUR", email.HtmlBody, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tr", "en", "tr")]
    [InlineData("tr-TR", "en", "tr")]
    [InlineData("EN-gb", "tr", "en")]
    [InlineData("fr", "tr", "tr")]
    [InlineData("fr", "en", "en")]
    [InlineData("", "tr", "tr")]
    [InlineData("zz-ZZ_x", "en", "en")]
    public void ACulture_SelectsTheTemplate_AndAnUnknownOneFallsBackToTheDefault(string culture, string defaultCulture, string expected)
    {
        var email = Renderer(defaultCulture).Render(NotificationKind.OrderExpired, 1, culture, Sample(NotificationKind.OrderExpired), null);

        Assert.Equal(expected, email.Culture);
        Assert.Contains($"<html lang=\"{expected}\">", email.HtmlBody, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDefaultCulture_MustBeOneOfTheShippedOnes()
    {
        Assert.Throws<ArgumentException>(() => new TemplateRenderer("fr"));
    }

    [Fact]
    public void Turkish_KeepsItsCharacters_InEveryPart()
    {
        var data = Sample(NotificationKind.ShipmentDispatched);
        data[TemplateKeys.CarrierName] = "Yurtiçi Kargo ğüşiöç İĞ";

        var email = Render(NotificationKind.ShipmentDispatched, "tr", data);

        Assert.Contains("Siparişiniz kargoya verildi", email.TextBody, StringComparison.Ordinal);
        Assert.Contains("Taşıyıcı: Yurtiçi Kargo ğüşiöç İĞ", email.TextBody, StringComparison.Ordinal);
        Assert.Contains("Taşıyıcı: Yurtiçi Kargo ğüşiöç İĞ", WebUtility.HtmlDecode(email.HtmlBody), StringComparison.Ordinal);
        Assert.Contains("Siparişiniz kargoya verildi", email.HtmlBody, StringComparison.Ordinal);
        Assert.Equal("EC-0000000042 numaralı siparişiniz kargoya verildi", email.Subject);
    }

    [Fact]
    public void TheDeliveredWording_SaysTheMerchantReportsIt()
    {
        var en = Render(NotificationKind.OrderDelivered, "en");
        var tr = Render(NotificationKind.OrderDelivered, "tr");

        Assert.Contains("The merchant reports", en.Subject, StringComparison.Ordinal);
        Assert.Contains("merchant has reported", en.TextBody, StringComparison.Ordinal);
        Assert.Contains("Satıcı", tr.Subject, StringComparison.Ordinal);
        Assert.Contains("bildirdi", tr.TextBody, StringComparison.Ordinal);
    }

    [Fact]
    public void TheShippedWording_DoesNotCallTheTrackingReferenceProofOfDelivery()
    {
        var en = Render(NotificationKind.ShipmentDispatched, "en");
        var tr = Render(NotificationKind.ShipmentDispatched, "tr");

        Assert.Contains("does not confirm that the order has been delivered", en.TextBody, StringComparison.Ordinal);
        Assert.Contains("doğrulamaz", tr.TextBody, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownTemplateVersion_Throws()
    {
        Assert.Throws<TemplateRenderException>(() => Renderer().Render(NotificationKind.OrderExpired, 2, "en", Sample(NotificationKind.OrderExpired), null));
    }

    [Fact]
    public void AMissingRequiredValue_AndAnUnknownDataKey_Throw()
    {
        var renderer = Renderer();
        var missing = Sample(NotificationKind.OrderConfirmed);
        missing.Remove(TemplateKeys.Total);
        var unknown = Sample(NotificationKind.OrderExpired);
        unknown["address"] = "somewhere";

        Assert.Throws<TemplateRenderException>(() => renderer.Render(NotificationKind.OrderConfirmed, 1, "en", missing, null));
        Assert.Throws<TemplateRenderException>(() => renderer.Render(NotificationKind.OrderExpired, 1, "en", unknown, null));
        Assert.Throws<TemplateRenderException>(() => renderer.Render(NotificationKind.OrderConfirmed, 1, "en", new Dictionary<string, string> { [TemplateKeys.OrderNumber] = string.Empty, [TemplateKeys.Total] = "1", [TemplateKeys.Currency] = "EUR" }, null));
        Assert.Throws<TemplateRenderException>(() => renderer.Render(NotificationKind.OrderConfirmed, 1, "en", new Dictionary<string, string> { [TemplateKeys.OrderNumber] = "EC-1", [TemplateKeys.Total] = "abc", [TemplateKeys.Currency] = "EUR" }, null));
    }

    [Theory]
    [InlineData("<p>{{nope}}</p>", "not a placeholder")]
    [InlineData("<p>{{orderNumber}</p>", "not closed")]
    [InlineData("<p>orderNumber}}</p>", "no opening tag")]
    [InlineData("{{#orderNumber}}x{{/orderNumber}}", "not an optional key")]
    [InlineData("{{#trackingReference}}x", "not closed")]
    [InlineData("x{{/trackingReference}}", "does not match")]
    [InlineData("{{trackingReference}}", "outside a section")]
    [InlineData("{{#trackingReference}}{{#trackingReference}}x{{/trackingReference}}{{/trackingReference}}", "do not nest")]
    [InlineData("{{}}", "not a placeholder")]
    [InlineData("{{link}}", "not a placeholder")]
    public void AMalformedOrUnknownPlaceholder_IsRefused_WhenTheTemplateLoads(string html, string reason)
    {
        var renderer = WithReplacedPart(NotificationKind.ShipmentDispatched, "html", html);

        var failure = Assert.Throws<TemplateRenderException>(() => renderer.Render(NotificationKind.ShipmentDispatched, 1, "en", Sample(NotificationKind.ShipmentDispatched), null));

        Assert.Contains(reason, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARequiredKeyThatATemplateNeverUses_IsRefused()
    {
        var renderer = WithReplacedPart(NotificationKind.OrderConfirmed, "txt", "Order {{orderNumber}}\n");

        var failure = Assert.Throws<TemplateRenderException>(() => renderer.Render(NotificationKind.OrderConfirmed, 1, "en", Sample(NotificationKind.OrderConfirmed), null));

        Assert.Contains("never uses the required key", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASecurityTemplate_ThatNeverUsesTheLink_AndASubjectThatHoldsIt_AreRefused()
    {
        var withoutLink = WithReplacedPart(NotificationKind.SecurityReset, "html", "<p>Reset</p>");
        var subjectLink = WithReplacedPart(NotificationKind.SecurityReset, "subject", "Reset {{link}}");

        Assert.Throws<TemplateRenderException>(() => withoutLink.Render(NotificationKind.SecurityReset, 1, "en", new Dictionary<string, string>(), Link));
        Assert.Throws<TemplateRenderException>(() => subjectLink.Render(NotificationKind.SecurityReset, 1, "en", new Dictionary<string, string>(), Link));
    }

    [Fact]
    public void AMissingTemplatePart_IsRefused()
    {
        var renderer = new TemplateRenderer("en", key => key.EndsWith(".html", StringComparison.Ordinal) ? null : TemplateRenderer.ReadEmbeddedResource(key));

        var failure = Assert.Throws<TemplateRenderException>(() => renderer.Render(NotificationKind.OrderExpired, 1, "en", Sample(NotificationKind.OrderExpired), null));

        Assert.Contains("does not exist", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Every embedded template, read directly: the files are exactly the catalog, and every placeholder is a key of its kind.</summary>
    [Fact]
    public void TheEmbeddedTemplates_AreExactlyTheCatalog_InBothCultures_WithOnlyAllowedPlaceholders()
    {
        var expected = (from kind in NotificationKind.All
                        from culture in Cultures
                        from part in new[] { "subject", "txt", "html" }
                        select TemplateRenderer.ResourceKey(kind.Key, kind.TemplateVersion, culture, part))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        var actual = TemplateRenderer.EmbeddedResourceNames().OrderBy(name => name, StringComparer.Ordinal).ToList();

        Assert.Equal(expected, actual);

        foreach (var kind in NotificationKind.All)
        {
            var allowed = kind.Keys.Select(spec => spec.Name).Concat(kind.IsSecurityEmail ? [TemplateRenderer.LinkName] : []).ToHashSet(StringComparer.Ordinal);
            var perCulture = new Dictionary<string, string[]>();

            foreach (var culture in Cultures)
            {
                foreach (var part in new[] { "subject", "txt", "html" })
                {
                    var name = TemplateRenderer.ResourceKey(kind.Key, kind.TemplateVersion, culture, part);
                    var content = TemplateRenderer.ReadEmbeddedResource(name);
                    Assert.False(string.IsNullOrWhiteSpace(content), name);
                    Assert.DoesNotContain('\r', content);

                    var names = PlaceholderPattern().Matches(content!).Select(match => match.Groups[2].Value).ToList();
                    Assert.All(names, placeholder => Assert.True(allowed.Contains(placeholder), $"{name} uses '{placeholder}', which {kind.Key} does not allow."));

                    // Every opening or closing brace pair is a tag the pattern understood: no stray braces.
                    Assert.Equal(PlaceholderPattern().Matches(content!).Count * 2, content!.Split("{{").Length - 1 + content.Split("}}").Length - 1);

                    if (part != "subject")
                    {
                        foreach (var spec in kind.Keys.Where(spec => spec.IsRequired))
                        {
                            Assert.Contains(spec.Name, names);
                        }

                        if (kind.IsSecurityEmail)
                        {
                            Assert.Contains(TemplateRenderer.LinkName, names);
                        }
                    }

                    perCulture[$"{culture}.{part}"] = [.. names.Distinct().Order(StringComparer.Ordinal)];
                }
            }

            // The two cultures say the same thing: the same placeholders, per part.
            foreach (var part in new[] { "subject", "txt", "html" })
            {
                Assert.Equal(perCulture[$"en.{part}"], perCulture[$"tr.{part}"]);
            }
        }
    }

    [Theory]
    [MemberData(nameof(KindsAndCultures))]
    public void EveryTemplate_PassesTheRenderersOwnChecks(string key, string culture)
    {
        var kind = Kind(key);

        var loaded = Renderer().Load(kind, kind.TemplateVersion, culture);

        Assert.NotNull(loaded);
    }

    private static TemplateRenderer WithReplacedPart(NotificationKind kind, string part, string content)
    {
        var replaced = TemplateRenderer.ResourceKey(kind.Key, kind.TemplateVersion, "en", part);
        return new TemplateRenderer("en", key => key == replaced ? content : TemplateRenderer.ReadEmbeddedResource(key));
    }
}
