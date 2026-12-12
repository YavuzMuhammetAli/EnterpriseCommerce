#:property PublishAot=false
// Local development only: creates the private_key_jwt keys of the three BFF deployments and the matching Identity
// client registrations (ADR-016 section 2), and the key of Tenant & Merchant's Identity client svc-tenant-merchant
// (ADR-021: invitation acceptance verifies the invitee's email at Identity). Run from the repository root:
//
//     dotnet run deploy/dev/bff-dev-keys.cs
//
// Keys are written OUTSIDE the repository, to %USERPROFILE%/.enterprisecommerce/bff-dev (or $HOME on Linux/macOS),
// and are never committed. Existing keys are kept, so the command can be repeated safely. The generated scripts set
// the Identity__Clients__* environment variables for `dotnet run` of Identity:
//
//     . $env:USERPROFILE/.enterprisecommerce/bff-dev/identity-clients.ps1     (PowerShell)
//     source ~/.enterprisecommerce/bff-dev/identity-clients.sh                 (bash)
//
// and tenant-merchant-identity.ps1 / .sh set the TenantMerchant__IdentityVerification__* variables (and the
// membership verification allow-list) for `dotnet run` of Tenant & Merchant.
//
// It also creates the key of Catalog's service client svc-catalog (ADR-025: Catalog verifies merchant memberships at
// Tenant & Merchant); catalog-tenant-merchant.ps1 / .sh set the Catalog__MembershipVerification__* variables for
// `dotnet run` of Catalog.
//
// It also creates the key of Inventory's service client svc-inventory (ADR-025, ADR-027: Inventory verifies merchant
// memberships at Tenant & Merchant and variants at Catalog); inventory-services.ps1 / .sh set the Inventory__ServiceClient__*,
// Inventory__MembershipVerification__* and Inventory__CatalogVerification__* variables for `dotnet run` of Inventory, and
// Catalog's variant verification allow-list is in catalog-tenant-merchant.ps1 / .sh.
//
// It also creates the key of Order's service client svc-order (ADR-031, ADR-032: Order reserves stock at Inventory and
// takes the checkout snapshot from Cart); order-services.ps1 / .sh set the Order__ServiceClient__* variables for
// `dotnet run` of Order, cart-checkout.ps1 / .sh set Cart's checkout allow-list for `dotnet run` of Cart, and
// Inventory's reservation allow-list is in inventory-services.ps1 / .sh.
//
// It also creates the key of Fulfillment's service client svc-fulfillment (ADR-037, ADR-038: Fulfillment takes the
// fulfillment snapshot from Order and verifies merchant memberships at Tenant & Merchant); fulfillment-services.ps1 / .sh
// set the Fulfillment__ServiceClient__*, Fulfillment__MembershipVerification__* and Fulfillment__OrderSnapshots__* variables
// for `dotnet run` of Fulfillment, Tenant & Merchant's membership allow-list is in tenant-merchant-identity.ps1 / .sh,
// and Order's snapshot allow-list is in order-services.ps1 / .sh.
//
// It also creates the keys of the Phase 10 Notification pair (ADR-042, ADR-043): Identity's service client svc-identity
// (hands security emails to Notification) and Notification's service client svc-notification (reads the order context,
// the merchant recipients and the account address). notification-services.ps1 / .sh set Notification's
// Notification__ServiceClient__*, the three base addresses and Notification__SecurityEmails__AllowedClientIds for
// `dotnet run` of Notification; Identity's own Identity__Notification__* settings and the allow-list of the account address
// are in identity-clients.ps1 / .sh, Tenant & Merchant's recipients allow-list in tenant-merchant-identity.ps1 / .sh, and
// Order's context allow-list in order-services.ps1 / .sh.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
var directory = Path.Combine(home, ".enterprisecommerce", "bff-dev");
Directory.CreateDirectory(directory);

// Lifetimes per front end (ADR-017 section 6): access token, sliding refresh token, absolute session.
var deployments = new[]
{
    (Name: "storefront", Access: "00:10:00", Refresh: "7.00:00:00", Absolute: "30.00:00:00"),
    (Name: "merchant", Access: "00:10:00", Refresh: "02:00:00", Absolute: "12:00:00"),
    (Name: "admin", Access: "00:05:00", Refresh: "00:30:00", Absolute: "08:00:00"),
};

var variables = new List<(string Name, string Value)>();
for (var index = 0; index < deployments.Length; index++)
{
    var deployment = deployments[index];
    var keyPath = Path.Combine(directory, deployment.Name + ".pem");
    using var rsa = RSA.Create(3072);
    if (File.Exists(keyPath))
    {
        rsa.ImportFromPem(File.ReadAllText(keyPath));
    }
    else
    {
        File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    var parameters = rsa.ExportParameters(includePrivateParameters: false);
    var jwks = JsonSerializer.Serialize(new
    {
        keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = "dev-" + deployment.Name, n = Base64Url(parameters.Modulus!), e = Base64Url(parameters.Exponent!) } },
    });

    var prefix = $"Identity__Clients__{index}__";
    var origin = $"https://{deployment.Name}.localhost:7000";
    variables.Add((prefix + "ClientId", "bff-" + deployment.Name));
    variables.Add((prefix + "Kind", "Browser"));
    variables.Add((prefix + "Audience", "ec-" + deployment.Name));
    variables.Add((prefix + "RedirectUris__0", origin + "/bff/callback"));
    variables.Add((prefix + "PostLogoutRedirectUris__0", origin + "/bff/signed-out"));
    variables.Add((prefix + "JsonWebKeySet", jwks));
    variables.Add((prefix + "AccessTokenLifetime", deployment.Access));
    variables.Add((prefix + "RefreshTokenLifetime", deployment.Refresh));
    variables.Add((prefix + "AbsoluteSessionLifetime", deployment.Absolute));
}

variables.Add(("Identity__AdminConsoleClientId", "bff-admin"));

// Tenant & Merchant's service client for Identity's internal email verification API (ADR-021).
var serviceKeyPath = Path.Combine(directory, "svc-tenant-merchant.pem");
using (var rsa = RSA.Create(3072))
{
    if (File.Exists(serviceKeyPath))
    {
        rsa.ImportFromPem(File.ReadAllText(serviceKeyPath));
    }
    else
    {
        File.WriteAllText(serviceKeyPath, rsa.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(serviceKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    var parameters = rsa.ExportParameters(includePrivateParameters: false);
    var jwks = JsonSerializer.Serialize(new
    {
        keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = "dev-svc-tenant-merchant", n = Base64Url(parameters.Modulus!), e = Base64Url(parameters.Exponent!) } },
    });

    var prefix = $"Identity__Clients__{deployments.Length}__";
    variables.Add((prefix + "ClientId", "svc-tenant-merchant"));
    variables.Add((prefix + "Kind", "Service"));
    variables.Add((prefix + "JsonWebKeySet", jwks));
    variables.Add((prefix + "ServiceScopes__0__Scope", "svc.identity.account-verification"));
    variables.Add((prefix + "ServiceScopes__0__Audience", "identity-api"));
    variables.Add(("Identity__AccountVerification__AllowedClientIds__0", "svc-tenant-merchant"));
}

// Catalog's service client for Tenant & Merchant's internal membership verification API (ADR-025).
var catalogKeyPath = Path.Combine(directory, "svc-catalog.pem");
using (var rsa = RSA.Create(3072))
{
    if (File.Exists(catalogKeyPath))
    {
        rsa.ImportFromPem(File.ReadAllText(catalogKeyPath));
    }
    else
    {
        File.WriteAllText(catalogKeyPath, rsa.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(catalogKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    var parameters = rsa.ExportParameters(includePrivateParameters: false);
    var jwks = JsonSerializer.Serialize(new
    {
        keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = "dev-svc-catalog", n = Base64Url(parameters.Modulus!), e = Base64Url(parameters.Exponent!) } },
    });

    var prefix = $"Identity__Clients__{deployments.Length + 1}__";
    variables.Add((prefix + "ClientId", "svc-catalog"));
    variables.Add((prefix + "Kind", "Service"));
    variables.Add((prefix + "JsonWebKeySet", jwks));
    variables.Add((prefix + "ServiceScopes__0__Scope", "svc.tenant-merchant.membership-verification"));
    variables.Add((prefix + "ServiceScopes__0__Audience", "tenant-merchant-api"));
}

// Inventory's service client: one key, one token per scope (ADR-025 for Tenant & Merchant, ADR-027 for Catalog).
var inventoryKeyPath = Path.Combine(directory, "svc-inventory.pem");
using (var rsa = RSA.Create(3072))
{
    if (File.Exists(inventoryKeyPath))
    {
        rsa.ImportFromPem(File.ReadAllText(inventoryKeyPath));
    }
    else
    {
        File.WriteAllText(inventoryKeyPath, rsa.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(inventoryKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    var parameters = rsa.ExportParameters(includePrivateParameters: false);
    var jwks = JsonSerializer.Serialize(new
    {
        keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = "dev-svc-inventory", n = Base64Url(parameters.Modulus!), e = Base64Url(parameters.Exponent!) } },
    });

    var prefix = $"Identity__Clients__{deployments.Length + 2}__";
    variables.Add((prefix + "ClientId", "svc-inventory"));
    variables.Add((prefix + "Kind", "Service"));
    variables.Add((prefix + "JsonWebKeySet", jwks));
    variables.Add((prefix + "ServiceScopes__0__Scope", "svc.tenant-merchant.membership-verification"));
    variables.Add((prefix + "ServiceScopes__0__Audience", "tenant-merchant-api"));
    variables.Add((prefix + "ServiceScopes__1__Scope", "svc.catalog.variant-verification"));
    variables.Add((prefix + "ServiceScopes__1__Audience", "catalog-api"));
}

// Order's service client: one key, one token per scope (ADR-031 for Inventory's reservations, ADR-032 for Cart's
// checkout hand-off). Catalog's product read is public, so Order needs no Catalog scope.
var orderKeyPath = Path.Combine(directory, "svc-order.pem");
using (var rsa = RSA.Create(3072))
{
    if (File.Exists(orderKeyPath))
    {
        rsa.ImportFromPem(File.ReadAllText(orderKeyPath));
    }
    else
    {
        File.WriteAllText(orderKeyPath, rsa.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(orderKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    var parameters = rsa.ExportParameters(includePrivateParameters: false);
    var jwks = JsonSerializer.Serialize(new
    {
        keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = "dev-svc-order", n = Base64Url(parameters.Modulus!), e = Base64Url(parameters.Exponent!) } },
    });

    var prefix = $"Identity__Clients__{deployments.Length + 3}__";
    variables.Add((prefix + "ClientId", "svc-order"));
    variables.Add((prefix + "Kind", "Service"));
    variables.Add((prefix + "JsonWebKeySet", jwks));
    variables.Add((prefix + "ServiceScopes__0__Scope", "svc.inventory.reservations"));
    variables.Add((prefix + "ServiceScopes__0__Audience", "inventory-api"));
    variables.Add((prefix + "ServiceScopes__1__Scope", "svc.cart.checkout"));
    variables.Add((prefix + "ServiceScopes__1__Audience", "cart-api"));
    variables.Add((prefix + "ServiceScopes__2__Scope", "svc.payment.payments"));
    variables.Add((prefix + "ServiceScopes__2__Audience", "payment-api"));
}

// Fulfillment's service client: one key, one token per scope (ADR-038 for Order's snapshot, ADR-025 for Tenant & Merchant).
var fulfillmentKeyPath = Path.Combine(directory, "svc-fulfillment.pem");
using (var rsa = RSA.Create(3072))
{
    if (File.Exists(fulfillmentKeyPath))
    {
        rsa.ImportFromPem(File.ReadAllText(fulfillmentKeyPath));
    }
    else
    {
        File.WriteAllText(fulfillmentKeyPath, rsa.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(fulfillmentKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    var parameters = rsa.ExportParameters(includePrivateParameters: false);
    var jwks = JsonSerializer.Serialize(new
    {
        keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = "dev-svc-fulfillment", n = Base64Url(parameters.Modulus!), e = Base64Url(parameters.Exponent!) } },
    });

    var prefix = $"Identity__Clients__{deployments.Length + 4}__";
    variables.Add((prefix + "ClientId", "svc-fulfillment"));
    variables.Add((prefix + "Kind", "Service"));
    variables.Add((prefix + "JsonWebKeySet", jwks));
    variables.Add((prefix + "ServiceScopes__0__Scope", "svc.tenant-merchant.membership-verification"));
    variables.Add((prefix + "ServiceScopes__0__Audience", "tenant-merchant-api"));
    variables.Add((prefix + "ServiceScopes__1__Scope", "svc.order.fulfillment-snapshots"));
    variables.Add((prefix + "ServiceScopes__1__Audience", "order-api"));
}

// The Phase 10 service clients: svc-identity (the security-email handover to Notification) and svc-notification (the three
// recipient-resolution reads). Each has its own key outside the repository.
string NotificationPairKey(string name, string keyId, int slot, params (string Scope, string Audience)[] scopes)
{
    var keyPath = Path.Combine(directory, name + ".pem");
    using var rsa = RSA.Create(3072);
    if (File.Exists(keyPath))
    {
        rsa.ImportFromPem(File.ReadAllText(keyPath));
    }
    else
    {
        File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    var parameters = rsa.ExportParameters(includePrivateParameters: false);
    var jwks = JsonSerializer.Serialize(new
    {
        keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = keyId, n = Base64Url(parameters.Modulus!), e = Base64Url(parameters.Exponent!) } },
    });

    var prefix = $"Identity__Clients__{slot}__";
    variables.Add((prefix + "ClientId", name));
    variables.Add((prefix + "Kind", "Service"));
    variables.Add((prefix + "JsonWebKeySet", jwks));
    for (var i = 0; i < scopes.Length; i++)
    {
        variables.Add((prefix + $"ServiceScopes__{i}__Scope", scopes[i].Scope));
        variables.Add((prefix + $"ServiceScopes__{i}__Audience", scopes[i].Audience));
    }

    return keyPath;
}

var identityKeyPath = NotificationPairKey("svc-identity", "dev-svc-identity", deployments.Length + 5, ("svc.notification.security-email", "notification-api"));
var notificationKeyPath = NotificationPairKey(
    "svc-notification",
    "dev-svc-notification",
    deployments.Length + 6,
    ("svc.identity.notification-recipients", "identity-api"),
    ("svc.order.notification-context", "order-api"),
    ("svc.tenant-merchant.notification-recipients", "tenant-merchant-api"));

// Identity's own side: the handover client (ADR-042) and the allow-list of the account address read (ADR-043 section 2).
variables.Add(("Identity__Notification__BaseAddress", "https://localhost:7109/"));
variables.Add(("Identity__Notification__TokenEndpoint", "https://localhost:7101/connect/token"));
variables.Add(("Identity__Notification__Issuer", "https://localhost:7101/"));
variables.Add(("Identity__Notification__ClientId", "svc-identity"));
variables.Add(("Identity__Notification__PrivateKeyPath", identityKeyPath));
variables.Add(("Identity__NotificationRecipients__AllowedClientIds__0", "svc-notification"));

// Notification's own settings: its service client, the three services it reads, and the one caller of the security-email intake.
var notification = new List<(string Name, string Value)>
{
    ("Notification__ServiceClient__TokenEndpoint", "https://localhost:7101/connect/token"),
    ("Notification__ServiceClient__PrivateKeyPath", notificationKeyPath),
    ("Notification__ServiceClient__KeyId", "dev-svc-notification"),
    ("Notification__OrderContexts__BaseAddress", "https://localhost:7106/"),
    ("Notification__MerchantRecipients__BaseAddress", "https://localhost:7102/"),
    ("Notification__RecipientAddresses__BaseAddress", "https://localhost:7101/"),
    ("Notification__SecurityEmails__AllowedClientIds__0", "svc-identity"),
};

var tenantMerchant = new List<(string Name, string Value)>
{
    ("TenantMerchant__NotificationRecipients__AllowedClientIds__0", "svc-notification"),
    ("TenantMerchant__IdentityVerification__BaseAddress", "https://localhost:7101/"),
    ("TenantMerchant__IdentityVerification__PrivateKeyPath", serviceKeyPath),
    ("TenantMerchant__IdentityVerification__KeyId", "dev-svc-tenant-merchant"),
    ("TenantMerchant__MembershipVerification__AllowedClientIds__0", "svc-catalog"),
    ("TenantMerchant__MembershipVerification__AllowedClientIds__1", "svc-inventory"),
    ("TenantMerchant__MembershipVerification__AllowedClientIds__2", "svc-fulfillment"),
};

var catalog = new List<(string Name, string Value)>
{
    ("Catalog__MembershipVerification__BaseAddress", "https://localhost:7102/"),
    ("Catalog__MembershipVerification__TokenEndpoint", "https://localhost:7101/connect/token"),
    ("Catalog__MembershipVerification__PrivateKeyPath", catalogKeyPath),
    ("Catalog__MembershipVerification__KeyId", "dev-svc-catalog"),
    ("Catalog__VariantVerification__AllowedClientIds__0", "svc-inventory"),
};

var inventory = new List<(string Name, string Value)>
{
    ("Inventory__ServiceClient__TokenEndpoint", "https://localhost:7101/connect/token"),
    ("Inventory__ServiceClient__PrivateKeyPath", inventoryKeyPath),
    ("Inventory__ServiceClient__KeyId", "dev-svc-inventory"),
    ("Inventory__MembershipVerification__BaseAddress", "https://localhost:7102/"),
    ("Inventory__CatalogVerification__BaseAddress", "https://localhost:7103/"),
    ("Inventory__Reservations__AllowedClientIds__0", "svc-order"),
};

// Order's own settings: its service client. The Development defaults already name Cart, Catalog and Inventory.
var order = new List<(string Name, string Value)>
{
    ("Order__ServiceClient__TokenEndpoint", "https://localhost:7101/connect/token"),
    ("Order__ServiceClient__PrivateKeyPath", orderKeyPath),
    ("Order__ServiceClient__KeyId", "dev-svc-order"),

    // The internal fulfillment snapshot (ADR-038 section 1): only svc-fulfillment, and only in these generated local scripts.
    ("Order__FulfillmentSnapshots__AllowedClientIds__0", "svc-fulfillment"),

    // The internal notification context (ADR-043 section 1): only svc-notification, and only in these generated local scripts.
    ("Order__NotificationContexts__AllowedClientIds__0", "svc-notification"),
};

// Fulfillment's own settings: its service client. Development defaults already name Order and Tenant & Merchant.
var fulfillment = new List<(string Name, string Value)>
{
    ("Fulfillment__ServiceClient__TokenEndpoint", "https://localhost:7101/connect/token"),
    ("Fulfillment__ServiceClient__PrivateKeyPath", fulfillmentKeyPath),
    ("Fulfillment__ServiceClient__KeyId", "dev-svc-fulfillment"),
    ("Fulfillment__MembershipVerification__BaseAddress", "https://localhost:7102/"),
    ("Fulfillment__OrderSnapshots__BaseAddress", "https://localhost:7106/"),
};

// Cart's checkout hand-off allow-list (ADR-032): only svc-order, and only in these generated local scripts.
var cart = new List<(string Name, string Value)>
{
    ("Cart__Checkout__AllowedClientIds__0", "svc-order"),
};

// Payment's internal payment API allow-list (ADR-034 section 2): only svc-order, and only in these generated local scripts.
var payment = new List<(string Name, string Value)>
{
    ("Payment__Payments__AllowedClientIds__0", "svc-order"),
};

var powershell = new StringBuilder("# Generated by deploy/dev/bff-dev-keys.cs. Local development only. Public keys only.\n");
var bash = new StringBuilder("# Generated by deploy/dev/bff-dev-keys.cs. Local development only. Public keys only.\n");
foreach (var (name, value) in variables)
{
    powershell.Append("$env:").Append(name).Append(" = '").Append(value.Replace("'", "''", StringComparison.Ordinal)).Append("'\n");
    bash.Append("export ").Append(name).Append("='").Append(value.Replace("'", "'\\''", StringComparison.Ordinal)).Append("'\n");
}

File.WriteAllText(Path.Combine(directory, "identity-clients.ps1"), powershell.ToString());
File.WriteAllText(Path.Combine(directory, "identity-clients.sh"), bash.ToString());

var tenantMerchantPowershell = new StringBuilder("# Generated by deploy/dev/bff-dev-keys.cs. Local development only. A key path, no key.\n");
var tenantMerchantBash = new StringBuilder("# Generated by deploy/dev/bff-dev-keys.cs. Local development only. A key path, no key.\n");
foreach (var (name, value) in tenantMerchant)
{
    tenantMerchantPowershell.Append("$env:").Append(name).Append(" = '").Append(value.Replace("'", "''", StringComparison.Ordinal)).Append("'\n");
    tenantMerchantBash.Append("export ").Append(name).Append("='").Append(value.Replace("'", "'\\''", StringComparison.Ordinal)).Append("'\n");
}

File.WriteAllText(Path.Combine(directory, "tenant-merchant-identity.ps1"), tenantMerchantPowershell.ToString());
File.WriteAllText(Path.Combine(directory, "tenant-merchant-identity.sh"), tenantMerchantBash.ToString());

var catalogPowershell = new StringBuilder("# Generated by deploy/dev/bff-dev-keys.cs. Local development only. A key path, no key.\n");
var catalogBash = new StringBuilder("# Generated by deploy/dev/bff-dev-keys.cs. Local development only. A key path, no key.\n");
foreach (var (name, value) in catalog)
{
    catalogPowershell.Append("$env:").Append(name).Append(" = '").Append(value.Replace("'", "''", StringComparison.Ordinal)).Append("'\n");
    catalogBash.Append("export ").Append(name).Append("='").Append(value.Replace("'", "'\\''", StringComparison.Ordinal)).Append("'\n");
}

File.WriteAllText(Path.Combine(directory, "catalog-tenant-merchant.ps1"), catalogPowershell.ToString());
File.WriteAllText(Path.Combine(directory, "catalog-tenant-merchant.sh"), catalogBash.ToString());

var inventoryPowershell = new StringBuilder("# Generated by deploy/dev/bff-dev-keys.cs. Local development only. A key path, no key.\n");
var inventoryBash = new StringBuilder("# Generated by deploy/dev/bff-dev-keys.cs. Local development only. A key path, no key.\n");
foreach (var (name, value) in inventory)
{
    inventoryPowershell.Append("$env:").Append(name).Append(" = '").Append(value.Replace("'", "''", StringComparison.Ordinal)).Append("'\n");
    inventoryBash.Append("export ").Append(name).Append("='").Append(value.Replace("'", "'\\''", StringComparison.Ordinal)).Append("'\n");
}

File.WriteAllText(Path.Combine(directory, "inventory-services.ps1"), inventoryPowershell.ToString());
File.WriteAllText(Path.Combine(directory, "inventory-services.sh"), inventoryBash.ToString());

foreach (var (file, settings) in new[] { ("order-services", order), ("cart-checkout", cart), ("payment-services", payment), ("fulfillment-services", fulfillment), ("notification-services", notification) })
{
    var scriptPowershell = new StringBuilder("# Generated by deploy/dev/bff-dev-keys.cs. Local development only. A key path, no key.\n");
    var scriptBash = new StringBuilder("# Generated by deploy/dev/bff-dev-keys.cs. Local development only. A key path, no key.\n");
    foreach (var (name, value) in settings)
    {
        scriptPowershell.Append("$env:").Append(name).Append(" = '").Append(value.Replace("'", "''", StringComparison.Ordinal)).Append("'\n");
        scriptBash.Append("export ").Append(name).Append("='").Append(value.Replace("'", "'\\''", StringComparison.Ordinal)).Append("'\n");
    }

    File.WriteAllText(Path.Combine(directory, file + ".ps1"), scriptPowershell.ToString());
    File.WriteAllText(Path.Combine(directory, file + ".sh"), scriptBash.ToString());
}

Console.WriteLine($"BFF, svc-tenant-merchant, svc-catalog, svc-inventory, svc-order, svc-fulfillment, svc-identity and svc-notification development keys and the client settings (with Payment's allow-list) are in {directory}");

static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
