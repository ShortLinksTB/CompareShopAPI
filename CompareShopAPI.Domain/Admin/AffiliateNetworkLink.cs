namespace CompareShopAPI.Domain.Admin;

public sealed class AffiliateNetworkLink
{
    private AffiliateNetworkLink() { }

    public AffiliateNetworkLink(int networkId, string campaignExternalId, string? campaignName, string originalUrl,
        string? affiliateUrl, string? shortUrl, string? utmSource, string? utmMedium, string? utmCampaign,
        string? utmContent, string? sub1, string? sub2, string? sub3, string? sub4, string? postCode,
        string status, string? errorCode, string createdBy, DateTime createdAtUtc)
    {
        NetworkId = networkId; CampaignExternalId = campaignExternalId; CampaignName = campaignName;
        OriginalUrl = originalUrl; AffiliateUrl = affiliateUrl; ShortUrl = shortUrl;
        UtmSource = utmSource; UtmMedium = utmMedium; UtmCampaign = utmCampaign; UtmContent = utmContent;
        Sub1 = sub1; Sub2 = sub2; Sub3 = sub3; Sub4 = sub4; PostCode = postCode;
        Status = status; ErrorCode = errorCode; CreatedBy = createdBy; CreatedAtUtc = createdAtUtc;
    }
    public long Id { get; private set; }
    public AffiliatePlatform Network { get; private set; } = null!;
    public int NetworkId { get; private set; }
    public string CampaignExternalId { get; private set; } = "";
    public string? CampaignName { get; private set; }
    public string OriginalUrl { get; private set; } = "";
    public string? AffiliateUrl { get; private set; }
    public string? ShortUrl { get; private set; }
    public string? UtmSource { get; private set; }
    public string? UtmMedium { get; private set; }
    public string? UtmCampaign { get; private set; }
    public string? UtmContent { get; private set; }
    public string? Sub1 { get; private set; }
    public string? Sub2 { get; private set; }
    public string? Sub3 { get; private set; }
    public string? Sub4 { get; private set; }
    public string? PostCode { get; private set; }
    public string Status { get; private set; } = "";
    public string? ErrorCode { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTime CreatedAtUtc { get; private set; }
}
