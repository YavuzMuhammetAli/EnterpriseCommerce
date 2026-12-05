namespace EnterpriseCommerce.Fulfillment.Api.Common;

/// <summary>
/// RFC 9457 problem responses of the Fulfillment API (FULFILLMENT_API_CONTRACT.md section 8). The <c>type</c> URIs follow the
/// placeholder scheme of IDENTITY_API_CONTRACT.md section 1.4.
/// </summary>
internal static class Problems
{
    public const string TypeBase = "https://errors.enterprisecommerce.example/fulfillment/";

    public static IResult Validation(IDictionary<string, string[]> errors) =>
        Results.ValidationProblem(errors, title: "One or more validation errors occurred.", type: TypeBase + "validation-failed");

    public static IResult Problem(int status, string code, string title, params (string Name, object? Value)[] extensions) =>
        Results.Problem(
            statusCode: status,
            title: title,
            type: TypeBase + code,
            extensions: extensions.Length == 0 ? null : extensions.ToDictionary(extension => extension.Name, extension => extension.Value, StringComparer.Ordinal));
}
