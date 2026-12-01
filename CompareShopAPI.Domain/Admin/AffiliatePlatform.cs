namespace CompareShopAPI.Domain.Admin;

public sealed class AffiliatePlatform
{
    private AffiliatePlatform() { }

    public AffiliatePlatform(string name, string normalizedName, string? homeUrl, string? notes, DateTime nowUtc)
    {
        Id = 0;
        Name = name;
        Code = NormalizeCode(name);
        NormalizedName = normalizedName;
        HomeUrl = homeUrl;
        Notes = notes;
        CreatedAtUtc = nowUtc;
        UpdatedAtUtc = nowUtc;
    }

    public int Id { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string NormalizedName { get; private set; } = string.Empty;
    public string? HomeUrl { get; private set; }
    public string? Notes { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public string Code { get; private set; } = string.Empty;
    public string? AdapterKey { get; private set; }
    public bool IsEnabled { get; private set; } = true;
    public string? CredentialKey { get; private set; }
    public DateTime? LastSyncedAtUtc { get; private set; }

    private static string NormalizeCode(string name)
    {
        var output = new System.Text.StringBuilder(100);
        var separator = false;
        foreach (var character in name.Trim().ToLowerInvariant())
        {
            if (character is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                if (separator && output.Length > 0 && output[^1] != '-') output.Append('-');
                if (output.Length < 100) output.Append(character);
                separator = false;
            }
            else separator = true;
        }
        return output.Length == 0 ? "network" : output.ToString().Trim('-');
    }

    public void ConfigureNetwork(string code, string? adapterKey, bool isEnabled, string? credentialKey)
    {
        code = code?.Trim() ?? string.Empty;
        if (code.Length is < 1 or > 100 || code[0] == '-' || code[^1] == '-' || code.Any(c => !(c is >= 'a' and <= 'z' || char.IsAsciiDigit(c) || c == '-')))
            throw new ArgumentException("Network code must be a lowercase ASCII slug.", nameof(code));
        if (adapterKey?.Length > 100 || credentialKey?.Length > 200) throw new ArgumentException("Network adapter or credential key is too long.");
        Code = code;
        AdapterKey = adapterKey;
        IsEnabled = isEnabled;
        CredentialKey = credentialKey;
    }

    public void SetCode(string code)
    {
        code = code?.Trim() ?? string.Empty;
        if (code.Length is < 1 or > 100 || code[0] == '-' || code[^1] == '-' || code.Any(c => !(c is >= 'a' and <= 'z' || char.IsAsciiDigit(c) || c == '-')))
            throw new ArgumentException("Network code must be a lowercase ASCII slug.", nameof(code));
        Code = code;
    }

    public void SetLastSyncedAt(DateTime? value) => LastSyncedAtUtc = value;

    public void Update(string name, string normalizedName, string? homeUrl, string? notes, DateTime nowUtc)
    {
        Name = name;
        NormalizedName = normalizedName;
        HomeUrl = homeUrl;
        Notes = notes;
        UpdatedAtUtc = nowUtc;
    }
}
