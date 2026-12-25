namespace CompareShopAPI.Domain.Admin;

public sealed class AdminRole { public int Id { get; set; } public required string Name { get; set; } }
public sealed class AdminPermission { public int Id { get; set; } public required string Key { get; set; } }
public sealed class AdminRolePermission { public int RoleId { get; set; } public int PermissionId { get; set; } }
public sealed class AdminUserRole { public int UserId { get; set; } public int RoleId { get; set; } }

public sealed class AdminRoleAssignment
{
    private readonly HashSet<string> currentPermissionKeys;

    public AdminRoleAssignment(string subject, IEnumerable<string> currentPermissionKeys)
    {
        if (string.IsNullOrWhiteSpace(subject)) throw new ArgumentException("A user subject is required.", nameof(subject));
        Subject = subject;
        this.currentPermissionKeys = currentPermissionKeys.ToHashSet(StringComparer.Ordinal);
    }

    public string Subject { get; }

    public bool CanBeReplacedBy(string actorSubject, IEnumerable<string> requestedPermissionKeys)
    {
        if (!StringComparer.Ordinal.Equals(actorSubject, Subject)) return true;
        return requestedPermissionKeys.All(currentPermissionKeys.Contains);
    }
}

public sealed class AdminAuditLog
{
    public long Id { get; set; }
    public required string ActorSubject { get; set; }
    public required string Action { get; set; }
    public required string ResourceType { get; set; }
    public string? ResourceId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string? BeforeJson { get; set; }
    public string? AfterJson { get; set; }
}
public sealed class AdminFeatureFlag
{
    private AdminFeatureFlag() { }

    public AdminFeatureFlag(string key, bool enabled, string? description)
    {
        Key = NormalizeKey(key);
        Enabled = enabled;
        Description = NormalizeDescription(description);
    }

    public int Id { get; private set; }
    public string Key { get; private set; } = string.Empty;
    public bool Enabled { get; private set; }
    public string? Description { get; private set; }

    public void Update(bool enabled, string? description)
    {
        Enabled = enabled;
        Description = NormalizeDescription(description);
    }

    public static string NormalizeKey(string? key)
    {
        key = key?.Trim() ?? string.Empty;
        if (key.Length is < 1 or > 120 || key.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')))
            throw new ArgumentException("Invalid feature flag key.", nameof(key));
        return key;
    }

    public static string? NormalizeDescription(string? description)
    {
        description = description?.Trim();
        if (description?.Length > 500) throw new ArgumentException("Feature flag description exceeds 500 characters.", nameof(description));
        return description;
    }
}

public sealed class AdminSetting
{
    private const string FooterContactEmailKey = "footer_contact_email";
    private const string FooterSocialFacebookKey = "footer_social_facebook";
    private const string FooterSocialInstagramKey = "footer_social_instagram";
    private const string FooterSocialLinkedinKey = "footer_social_linkedin";
    private static readonly HashSet<string> SupportedKeys = ["price_alert_default_threshold", "offers_display_count", FooterContactEmailKey, FooterSocialFacebookKey, FooterSocialInstagramKey, FooterSocialLinkedinKey];

    private AdminSetting() { }

    public AdminSetting(string key, string value)
    {
        Key = key;
        Value = ValidateValue(key, value);
    }

    public int Id { get; private set; }
    public string Key { get; private set; } = string.Empty;
    public string Value { get; private set; } = string.Empty;

    public void UpdateValue(string value) => Value = ValidateValue(Key, value);

    public static IReadOnlyDictionary<string, string> ValidateUpdates(IReadOnlyDictionary<string, string>? updates)
    {
        if (updates is null || updates.Count == 0 || updates.Keys.Any(key => !SupportedKeys.Contains(key)))
            throw new ArgumentException("Only supported settings may be changed.", nameof(updates));
        return updates.ToDictionary(pair => pair.Key, pair => ValidateValue(pair.Key, pair.Value), StringComparer.Ordinal);
    }

    private static string ValidateValue(string key, string? value)
    {
        if (key is FooterSocialFacebookKey or FooterSocialInstagramKey or FooterSocialLinkedinKey)
        {
            if (value is null || value.Length > 2048 || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                throw new ArgumentException($"Invalid value for {key}.", nameof(value));
            if (value.Length == 0) return value;
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
                throw new ArgumentException($"Invalid value for {key}.", nameof(value));
            var host = uri.IdnHost;
            var isAllowedHost = key switch
            {
                FooterSocialFacebookKey => IsHostOrSubdomain(host, "facebook.com") || IsHostOrSubdomain(host, "fb.com") || IsHostOrSubdomain(host, "fb.me"),
                FooterSocialInstagramKey => IsHostOrSubdomain(host, "instagram.com"),
                _ => IsHostOrSubdomain(host, "linkedin.com") || IsHostOrSubdomain(host, "lnkd.in")
            };
            if (!isAllowedHost) throw new ArgumentException($"Invalid value for {key}.", nameof(value));
            return value;
        }

        if (key == FooterContactEmailKey)
        {
            if (value is null || value.Length > 254 || value.Any(char.IsWhiteSpace) || value.Any(char.IsControl)
                || (value.Length > 0 && !IsSingleEmailAddress(value)))
                throw new ArgumentException("Invalid value for footer_contact_email.", nameof(value));
            return value;
        }

        if (!SupportedKeys.Contains(key) || !int.TryParse(value, out var number)
            || (key == "price_alert_default_threshold" ? number <= 0 : number is < 1 or > 50))
            throw new ArgumentException($"Invalid value for {key}.", nameof(value));
        return number.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool IsHostOrSubdomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    private static bool IsSingleEmailAddress(string value)
    {
        var at = value.IndexOf('@');
        if (at <= 0 || at != value.LastIndexOf('@') || at == value.Length - 1) return false;
        var local = value[..at];
        var domain = value[(at + 1)..];
        if (local.Length > 64 || local[0] == '.' || local[^1] == '.' || local.Contains("..", StringComparison.Ordinal)) return false;
        if (local.Any(c => !(char.IsAsciiLetterOrDigit(c) || ".!#$%&'*+/=?^_`{|}~-".Contains(c, StringComparison.Ordinal)))) return false;
        var labels = domain.Split('.');
        return labels.Length >= 2 && labels.All(label => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-'
            && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }
}

public sealed class ProductMatching
{
    private ProductMatching() { }

    public ProductMatching(string name, string? brand, DateTime createdAtUtc)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 300) throw new ArgumentException("A matching name up to 300 characters is required.", nameof(name));
        Name = name;
        Brand = brand;
        CreatedAtUtc = DateTime.SpecifyKind(createdAtUtc, DateTimeKind.Utc);
    }

    public static ProductMatching ForSourceItem(string name, string? brand, DateTime createdAtUtc, int dataSourceId, string externalSku)
    {
        var item = new ProductMatching(name, brand, createdAtUtc) { DataSourceId = dataSourceId, ExternalSku = externalSku };
        return item;
    }

    public int Id { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string? Brand { get; private set; }
    public int? ProductId { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public bool IsApproved { get; private set; }
    public string Status { get; private set; } = "pending";
    public string? SkipReason { get; private set; }
    public string? SkipNote { get; private set; }
    public string? DecisionActor { get; private set; }
    public DateTime? DecisionAtUtc { get; private set; }
    public int? DataSourceId { get; private set; }
    public string? ExternalSku { get; private set; }

    public bool TryApprove(int productId)
    {
        if (productId <= 0) throw new ArgumentOutOfRangeException(nameof(productId), "Product ID must be positive.");
        if (ProductId is not null || IsApproved || Status != "pending") return false;
        ProductId = productId;
        IsApproved = true;
        Status = "approved";
        return true;
    }

    public void UnlinkFromProduct() => ProductId = null;
    public void Skip(string reason, string? note, string actor, DateTime atUtc)
    {
        if (ProductId is not null || IsApproved || string.IsNullOrWhiteSpace(reason) || reason.Length > 80 || note?.Length > 1000 || string.IsNullOrWhiteSpace(actor)) throw new InvalidOperationException("Matching cannot be skipped.");
        Status = "skipped"; SkipReason = reason.Trim(); SkipNote = note?.Trim(); DecisionActor = actor; DecisionAtUtc = DateTime.SpecifyKind(atUtc, DateTimeKind.Utc);
    }
    public void Restore()
    {
        if (Status != "skipped") throw new InvalidOperationException("Only skipped matching can be restored.");
        Status = "pending"; SkipReason = null; SkipNote = null; DecisionActor = null; DecisionAtUtc = null;
    }
}

public sealed class MatchingDecision
{
    public long Id { get; set; }
    public int MatchingId { get; set; }
    public string Decision { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public string? Note { get; set; }
    public string ActorSubject { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
