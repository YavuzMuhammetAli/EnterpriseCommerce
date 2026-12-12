using System.Collections.ObjectModel;

namespace EnterpriseCommerce.Notification.Domain.Notifications;

/// <summary>
/// The bounded, kind-validated facts a template may show (ADR-040 section 2). Only the keys the kind allows, each within
/// its length and format. No address, link, name or free text beyond the carrier name.
/// </summary>
public sealed class TemplateData
{
    /// <summary>The most keys any data may hold.</summary>
    public const int MaxKeys = 8;

    /// <summary>The longest key name.</summary>
    public const int MaxKeyLength = 32;

    /// <summary>The longest value of any key.</summary>
    public const int MaxValueLength = 100;

    private TemplateData(IReadOnlyDictionary<string, string> values) => Values = values;

    /// <summary>Data with no key, for the security kinds.</summary>
    public static TemplateData Empty { get; } = new(new ReadOnlyDictionary<string, string>(new Dictionary<string, string>()));

    public IReadOnlyDictionary<string, string> Values { get; }

    /// <summary>The order number, when the data holds one. It is the notification's <c>Reference</c>.</summary>
    public string? OrderNumber => Values.TryGetValue(TemplateKeys.OrderNumber, out var value) ? value : null;

    /// <summary>Validates the values against the kind. Returns the error code of the first violation, or <see langword="null" />.</summary>
    public static string? Validate(NotificationKind kind, IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(values);

        if (values.Count > MaxKeys)
        {
            return "template-data-too-many-keys";
        }

        foreach (var (name, value) in values)
        {
            if (name is null || name.Length is 0 or > MaxKeyLength)
            {
                return "template-data-key-invalid";
            }

            var spec = kind.Keys.FirstOrDefault(key => string.Equals(key.Name, name, StringComparison.Ordinal));
            if (spec is null)
            {
                return "template-data-key-not-allowed";
            }

            if (value is null)
            {
                // A null optional value is the same as an absent one; a required key cannot be null.
                if (spec.IsRequired)
                {
                    return "template-data-value-invalid";
                }

                continue;
            }

            if (value.Length == 0 || value.Length > Math.Min(spec.MaxLength, MaxValueLength) || !MatchesFormat(spec.Format, value))
            {
                return "template-data-value-invalid";
            }
        }

        foreach (var spec in kind.Keys)
        {
            if (spec.IsRequired && !values.ContainsKey(spec.Name))
            {
                return "template-data-key-missing";
            }
        }

        return null;
    }

    /// <summary>Whether this data is valid for the kind (the aggregate checks it again, so a mismatched pair cannot be stored).</summary>
    public string? ValidateFor(NotificationKind kind) =>
        Validate(kind, Values.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal));

    /// <summary>Creates the data, or reports the error code. Null optional values are dropped.</summary>
    public static bool TryCreate(NotificationKind kind, IReadOnlyDictionary<string, string?> values, out TemplateData data, out string? error)
    {
        error = Validate(kind, values);
        if (error is not null)
        {
            data = Empty;
            return false;
        }

        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in values)
        {
            if (value is not null)
            {
                copy[name] = value;
            }
        }

        data = copy.Count == 0 ? Empty : new TemplateData(new ReadOnlyDictionary<string, string>(copy));
        return true;
    }

    /// <summary>Restores data that was validated when it was written (used by persistence).</summary>
    public static TemplateData Restore(IReadOnlyDictionary<string, string> values) =>
        values.Count == 0 ? Empty : new TemplateData(new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(values, StringComparer.Ordinal)));

    private static bool MatchesFormat(TemplateValueFormat format, string value) => format switch
    {
        TemplateValueFormat.OrderNumber => value.Length == 13 && value.StartsWith("EC-", StringComparison.Ordinal) && value.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0,
        TemplateValueFormat.Amount => IsAmount(value),
        TemplateValueFormat.CurrencyCode => value.Length == 3 && value.AsSpan().IndexOfAnyExceptInRange('A', 'Z') < 0,
        TemplateValueFormat.Reference => value.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'),
        TemplateValueFormat.CarrierName => !string.IsNullOrWhiteSpace(value) && value == value.Trim() && !value.Any(char.IsControl) && !value.Contains('<') && !value.Contains('>'),
        _ => false,
    };

    private static bool IsAmount(string value)
    {
        var dot = value.IndexOf('.', StringComparison.Ordinal);
        var whole = dot < 0 ? value : value[..dot];
        var fraction = dot < 0 ? string.Empty : value[(dot + 1)..];
        return whole.Length is >= 1 and <= 12
            && whole.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0
            && (dot < 0 || (fraction.Length is >= 1 and <= 2 && fraction.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0));
    }
}
