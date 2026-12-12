using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;

namespace EnterpriseCommerce.Notification.Infrastructure.Rendering;

/// <summary>The settings of <c>Notification:Templates</c> (ADR-040 section 9).</summary>
internal sealed class TemplateOptions
{
    public const string SectionName = "Notification:Templates";

    /// <summary>The culture of a template that has none for the notification's culture. One of <see cref="TemplateRenderer.Cultures" />.</summary>
    public string DefaultCulture { get; set; } = "en";
}

/// <summary>
/// Renders the embedded templates (ADR-040 section 9, PHASE_10 section 8): <c>{{name}}</c> placeholders and one conditional
/// section, <c>{{#key}}...{{/key}}</c>, for an optional key. Nothing else: no loops, no expressions, no helpers, no user HTML.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Escaping.</b> A value in the HTML part goes through <see cref="HtmlEncoder.Default" />. In the text part it is
/// verbatim, with control characters removed and line breaks normalized to <c>\n</c>. In the subject every line break and
/// control character is removed, so a value can never inject a header.</item>
/// <item><b>Strict.</b> A placeholder that is not a key of the kind, a required key that a template never uses, a missing
/// value, a data key the kind does not allow, a missing template, a malformed tag: all throw <see cref="TemplateRenderException" />.
/// A template is checked when it is first loaded, and a unit test loads every one.</item>
/// <item><b>Culture.</b> The notification's culture selects the template (its neutral part: <c>tr-TR</c> is <c>tr</c>); an unknown
/// one falls back to the default culture. The total is formatted with the culture's separators from a fixed table, so the
/// output does not depend on the machine's ICU data.</item>
/// </list>
/// </remarks>
internal sealed class TemplateRenderer : ITemplateRenderer
{
    /// <summary>The cultures the templates ship in.</summary>
    public static readonly IReadOnlyList<string> Cultures = ["en", "tr"];

    /// <summary>The placeholder of the link: security emails only.</summary>
    public const string LinkName = "link";

    private static readonly Assembly TemplateAssembly = typeof(TemplateRenderer).Assembly;

    private static readonly IReadOnlyDictionary<string, NumberFormatInfo> NumberFormats = new Dictionary<string, NumberFormatInfo>(StringComparer.Ordinal)
    {
        ["en"] = new() { NumberDecimalSeparator = ".", NumberGroupSeparator = ",", NumberGroupSizes = [3] },
        ["tr"] = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = ".", NumberGroupSizes = [3] },
    };

    private readonly string _defaultCulture;

    private readonly Func<string, string?> _readResource;

    private readonly ConcurrentDictionary<(string Kind, int Version, string Culture), LoadedTemplate> _cache = new();

    public TemplateRenderer(string defaultCulture)
        : this(defaultCulture, ReadEmbeddedResource)
    {
    }

    /// <summary>For tests: the resources come from <paramref name="readResource" />, keyed <c>Templates/{kind}/v{n}/{culture}.{part}</c>.</summary>
    internal TemplateRenderer(string defaultCulture, Func<string, string?> readResource)
    {
        ArgumentNullException.ThrowIfNull(readResource);
        if (!Cultures.Contains(defaultCulture, StringComparer.Ordinal))
        {
            throw new ArgumentException($"The default culture must be one of {string.Join(", ", Cultures)}.", nameof(defaultCulture));
        }

        _defaultCulture = defaultCulture;
        _readResource = readResource;
    }

    /// <summary>The resource key of one template part.</summary>
    internal static string ResourceKey(string kindKey, int version, string culture, string part) => $"Templates/{kindKey}/v{version}/{culture}.{part}";

    public RenderedEmail Render(NotificationKind kind, int templateVersion, string culture, IReadOnlyDictionary<string, string> data, string? link)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(data);

        var effectiveCulture = ResolveCulture(culture);
        var template = Load(kind, templateVersion, effectiveCulture);

        foreach (var name in data.Keys)
        {
            if (!kind.Keys.Any(spec => string.Equals(spec.Name, name, StringComparison.Ordinal)))
            {
                throw new TemplateRenderException($"The data key '{name}' is not allowed for {kind.Key}.");
            }
        }

        foreach (var spec in kind.Keys)
        {
            if (spec.IsRequired && !(data.TryGetValue(spec.Name, out var value) && value.Length > 0))
            {
                throw new TemplateRenderException($"The required key '{spec.Name}' has no value for {kind.Key}.");
            }
        }

        if (kind.IsSecurityEmail != (link is not null))
        {
            throw new TemplateRenderException(kind.IsSecurityEmail ? $"{kind.Key} needs a link." : $"{kind.Key} takes no link.");
        }

        var values = new Dictionary<string, string>(data, StringComparer.Ordinal);
        if (link is not null)
        {
            values[LinkName] = link.Length > 0 ? link : throw new TemplateRenderException("The link is empty.");
        }

        if (values.TryGetValue(TemplateKeys.Total, out var total))
        {
            values[TemplateKeys.Total] = FormatAmount(total, effectiveCulture);
        }

        var subject = Subject(template.Subject.Render(values, Escaping.Subject));
        var text = template.Text.Render(values, Escaping.Text);
        var html = template.Html.Render(values, Escaping.Html);
        return new RenderedEmail(subject, text, html, templateVersion, effectiveCulture);
    }

    /// <summary>Loads and checks every part of a template. A unit test calls it for every kind and culture.</summary>
    internal LoadedTemplate Load(NotificationKind kind, int version, string culture)
    {
        if (_cache.TryGetValue((kind.Key, version, culture), out var cached))
        {
            return cached;
        }

        var allowed = kind.Keys.Select(spec => spec.Name).ToHashSet(StringComparer.Ordinal);
        if (kind.IsSecurityEmail)
        {
            allowed.Add(LinkName);
        }

        var optional = kind.Keys.Where(spec => !spec.IsRequired).Select(spec => spec.Name).ToHashSet(StringComparer.Ordinal);
        var subject = Compile(kind, version, culture, "subject", allowed, optional);
        var text = Compile(kind, version, culture, "txt", allowed, optional);
        var html = Compile(kind, version, culture, "html", allowed, optional);

        foreach (var spec in kind.Keys.Where(spec => spec.IsRequired))
        {
            if (!text.Names.Contains(spec.Name) || !html.Names.Contains(spec.Name))
            {
                throw new TemplateRenderException($"{kind.Key} v{version} {culture} never uses the required key '{spec.Name}' in both the text and the HTML part.");
            }
        }

        if (kind.IsSecurityEmail && (!text.Names.Contains(LinkName) || !html.Names.Contains(LinkName)))
        {
            throw new TemplateRenderException($"{kind.Key} v{version} {culture} never uses the link in both the text and the HTML part.");
        }

        if (subject.Names.Contains(LinkName))
        {
            throw new TemplateRenderException($"{kind.Key} v{version} {culture}: the subject must not hold the link.");
        }

        return _cache.GetOrAdd((kind.Key, version, culture), new LoadedTemplate(subject, text, html));
    }

    private CompiledPart Compile(NotificationKind kind, int version, string culture, string part, HashSet<string> allowed, HashSet<string> optional)
    {
        var key = ResourceKey(kind.Key, version, culture, part);
        var source = _readResource(key) ?? throw new TemplateRenderException($"The template '{key}' does not exist.");
        return CompiledPart.Parse(key, source, allowed, optional);
    }

    private string ResolveCulture(string? culture)
    {
        if (!string.IsNullOrWhiteSpace(culture))
        {
            var neutral = culture.Split('-', '_')[0].ToLowerInvariant();
            if (Cultures.Contains(neutral, StringComparer.Ordinal))
            {
                return neutral;
            }
        }

        return _defaultCulture;
    }

    private static string FormatAmount(string amount, string culture)
    {
        if (!decimal.TryParse(amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            throw new TemplateRenderException("The total is not a decimal amount.");
        }

        return value.ToString("N2", NumberFormats[culture]);
    }

    private static string Subject(string rendered)
    {
        // Defence in depth: the escaping already removes line breaks from values, and a template file has none inside its subject.
        var builder = new StringBuilder(rendered.Length);
        foreach (var character in rendered)
        {
            builder.Append(char.IsControl(character) ? ' ' : character);
        }

        return builder.ToString().Trim();
    }

    /// <summary>The text of an embedded template resource, or <see langword="null" /> when there is none.</summary>
    internal static string? ReadEmbeddedResource(string key)
    {
        using var stream = TemplateAssembly.GetManifestResourceStream(key) ?? TemplateAssembly.GetManifestResourceStream(key.Replace('/', '\\'));
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>The names of the embedded template resources, normalized to forward slashes. For tests.</summary>
    internal static IEnumerable<string> EmbeddedResourceNames() =>
        TemplateAssembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("Templates/", StringComparison.Ordinal) || name.StartsWith("Templates\\", StringComparison.Ordinal))
            .Select(name => name.Replace('\\', '/'));

    internal enum Escaping
    {
        Text,
        Html,
        Subject,
    }

    internal sealed record LoadedTemplate(CompiledPart Subject, CompiledPart Text, CompiledPart Html);

    /// <summary>One parsed template part: text, value and section nodes.</summary>
    internal sealed class CompiledPart
    {
        private readonly List<Node> _nodes;

        private CompiledPart(string key, List<Node> nodes, HashSet<string> names)
        {
            Key = key;
            _nodes = nodes;
            Names = names;
        }

        public string Key { get; }

        /// <summary>Every placeholder and section name the part uses.</summary>
        public HashSet<string> Names { get; }

        public static CompiledPart Parse(string key, string source, HashSet<string> allowed, HashSet<string> optional)
        {
            var root = new List<Node>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            var stack = new Stack<(string Name, List<Node> Parent, List<Node> Body)>();
            var current = root;
            var position = 0;

            while (position < source.Length)
            {
                var open = source.IndexOf("{{", position, StringComparison.Ordinal);
                var close = source.IndexOf("}}", position, StringComparison.Ordinal);
                if (open < 0)
                {
                    if (close >= 0)
                    {
                        throw new TemplateRenderException($"{key}: a closing '}}}}' has no opening tag.");
                    }

                    current.Add(new TextNode(source[position..]));
                    break;
                }

                if (close >= 0 && close < open)
                {
                    throw new TemplateRenderException($"{key}: a closing '}}}}' has no opening tag.");
                }

                if (open > position)
                {
                    current.Add(new TextNode(source[position..open]));
                }

                var end = source.IndexOf("}}", open + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    throw new TemplateRenderException($"{key}: a tag is not closed.");
                }

                var tag = source[(open + 2)..end];
                position = end + 2;

                if (tag.Length > 0 && tag[0] == '/')
                {
                    var name = tag[1..];
                    if (stack.Count == 0 || stack.Peek().Name != name)
                    {
                        throw new TemplateRenderException($"{key}: the section end '{name}' does not match an open section.");
                    }

                    var (sectionName, parent, body) = stack.Pop();
                    parent.Add(new SectionNode(sectionName, body));
                    current = parent;
                    continue;
                }

                if (tag.Length > 0 && tag[0] == '#')
                {
                    var name = CheckName(key, tag[1..], allowed);
                    if (!optional.Contains(name))
                    {
                        throw new TemplateRenderException($"{key}: the section '{name}' is not an optional key.");
                    }

                    if (stack.Count > 0)
                    {
                        throw new TemplateRenderException($"{key}: sections do not nest.");
                    }

                    names.Add(name);
                    var body = new List<Node>();
                    stack.Push((name, current, body));
                    current = body;
                    continue;
                }

                var valueName = CheckName(key, tag, allowed);
                if (optional.Contains(valueName) && stack.Count == 0)
                {
                    throw new TemplateRenderException($"{key}: the optional key '{valueName}' is used outside a section.");
                }

                names.Add(valueName);
                current.Add(new ValueNode(valueName));
            }

            if (stack.Count > 0)
            {
                throw new TemplateRenderException($"{key}: the section '{stack.Peek().Name}' is not closed.");
            }

            return new CompiledPart(key, root, names);
        }

        public string Render(IReadOnlyDictionary<string, string> values, Escaping escaping)
        {
            var builder = new StringBuilder();
            Append(builder, _nodes, values, escaping);
            return builder.ToString();
        }

        private static string CheckName(string key, string name, HashSet<string> allowed)
        {
            if (name.Length == 0 || !allowed.Contains(name))
            {
                throw new TemplateRenderException($"{key}: '{name}' is not a placeholder of this kind.");
            }

            return name;
        }

        private void Append(StringBuilder builder, List<Node> nodes, IReadOnlyDictionary<string, string> values, Escaping escaping)
        {
            foreach (var node in nodes)
            {
                switch (node)
                {
                    case TextNode text:
                        builder.Append(text.Value);
                        break;

                    case ValueNode value:
                        if (!values.TryGetValue(value.Name, out var raw) || raw.Length == 0)
                        {
                            throw new TemplateRenderException($"{Key}: the placeholder '{value.Name}' has no value.");
                        }

                        builder.Append(Escape(raw, escaping));
                        break;

                    case SectionNode section:
                        if (values.TryGetValue(section.Name, out var present) && present.Length > 0)
                        {
                            Append(builder, section.Body, values, escaping);
                        }

                        break;
                }
            }
        }

        private static string Escape(string value, Escaping escaping) => escaping switch
        {
            Escaping.Html => HtmlEncoder.Default.Encode(value),
            Escaping.Subject => StripControls(value, keepLineFeed: false),
            _ => StripControls(value, keepLineFeed: true),
        };

        /// <summary>Removes control characters; CR, CRLF and LF become one LF, or a space when line feeds are not kept.</summary>
        private static string StripControls(string value, bool keepLineFeed)
        {
            var builder = new StringBuilder(value.Length);
            for (var i = 0; i < value.Length; i++)
            {
                var character = value[i];
                if (character is '\r' or '\n')
                {
                    if (character == '\r' && i + 1 < value.Length && value[i + 1] == '\n')
                    {
                        i++;
                    }

                    builder.Append(keepLineFeed ? '\n' : ' ');
                }
                else if (!char.IsControl(character))
                {
                    builder.Append(character);
                }
            }

            return builder.ToString();
        }

        private abstract record Node;

        private sealed record TextNode(string Value) : Node;

        private sealed record ValueNode(string Name) : Node;

        private sealed record SectionNode(string Name, List<Node> Body) : Node;
    }
}
