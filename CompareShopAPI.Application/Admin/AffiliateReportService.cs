namespace CompareShopAPI.Application.Admin;

public sealed class AffiliateReportService(IAffiliateReportRepository repository, IAffiliateNetworkAdapterRegistry adapters,
    IAdminPermissionReader permissions, TimeProvider clock, int maxRangeDays = 732, int syncCooldownSeconds = 60)
{
    private static readonly TimeZoneInfo VietnamTimeZone = ResolveVietnamTimeZone();

    public async Task<AffiliateReportOverview> Overview(string? subject, string code, string granularity, DateOnly from, DateOnly to, CancellationToken ct)
    {
        await Authorize(subject, ct);
        if (from > to || to.DayNumber - from.DayNumber + 1 > maxRangeDays ||
            granularity is not ("day" or "month" or "year"))
            throw new AffiliateNetworkException("affiliate_network.invalid_report_query", 400);

        var network = await repository.FindReportNetwork(code, ct) ?? throw new AffiliateNetworkException("affiliate_network.not_found", 404);
        if (!network.IsEnabled) throw new AffiliateNetworkException("affiliate_network.not_found", 404);
        var adapter = adapters.Get(code);
        if (adapter is not IAffiliateReportAdapter || !adapter.Capabilities.HasFlag(AffiliateNetworkCapabilities.Reports))
            throw new AffiliateNetworkException("affiliate_network.report_unavailable", 503);

        var utcFrom = ToUtc(from, TimeOnly.MinValue);
        var utcTo = ToUtc(to.AddDays(1), TimeOnly.MinValue);
        var previousDays = to.DayNumber - from.DayNumber + 1;
        var previousTo = from.AddDays(-1);
        var previousFrom = previousTo.AddDays(-(previousDays - 1));
        var previousUtcFrom = ToUtc(previousFrom, TimeOnly.MinValue);
        var previousUtcTo = utcFrom;

        var currentData = await repository.ReadOverview(network.Id, from, to, utcFrom, utcTo, ct);
        var previousData = await repository.ReadOverview(network.Id, previousFrom, previousTo, previousUtcFrom, previousUtcTo, ct);
        var series = BuildPeriods(from, to, granularity).Select(period => AggregatePeriod(period, granularity, currentData.Daily)).ToArray();
        var totals = Sum(series);
        var previousPeriods = BuildPeriods(previousFrom, previousTo, granularity).Select(period => AggregatePeriod(period, granularity, previousData.Daily)).ToArray();
        var previousTotals = Sum(previousPeriods);
        var capabilities = new List<string>();
        if (adapter.Capabilities.HasFlag(AffiliateNetworkCapabilities.Reports)) capabilities.Add("reports");
        if (adapter.Capabilities.HasFlag(AffiliateNetworkCapabilities.CreateLink)) capabilities.Add("createLink");
        if (adapter.Capabilities.HasFlag(AffiliateNetworkCapabilities.ListCampaigns)) capabilities.Add("listCampaigns");
        return new(code, granularity, from, to, "VND", capabilities, series, totals,
            new(previousTotals.LinksCreated, previousTotals.Orders, previousTotals.Revenue, previousData.HasReportData));
    }

    public async Task<AffiliateSyncJobResult> Enqueue(string? subject, string code, CancellationToken ct)
    {
        await Authorize(subject, ct);
        var network = await repository.FindReportNetwork(code, ct) ?? throw new AffiliateNetworkException("affiliate_network.not_found", 404);
        if (adapters.Get(code) is not IAffiliateReportAdapter reportAdapter || !reportAdapter.Capabilities.HasFlag(AffiliateNetworkCapabilities.Reports))
            throw new AffiliateNetworkException("affiliate_network.report_unavailable", 503);
        if (!network.IsEnabled) throw new AffiliateNetworkException("affiliate_network.not_found", 404);
        return await repository.EnqueueSync(code, clock.GetUtcNow().UtcDateTime, TimeSpan.FromSeconds(syncCooldownSeconds), ct);
    }

    public async Task<IReadOnlyList<AffiliateReportSyncWorkItem>> EnqueueScheduled(CancellationToken ct) =>
        await repository.EnqueueScheduled(adapters.All.Where(x => x is IAffiliateReportAdapter && x.Capabilities.HasFlag(AffiliateNetworkCapabilities.Reports))
            .Select(x => x.Code).ToHashSet(StringComparer.OrdinalIgnoreCase), clock.GetUtcNow().UtcDateTime, ct);

    private async Task Authorize(string? subject, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(subject)) throw new AffiliateNetworkException("admin.unauthorized", 401);
        if (!await permissions.HasPermission(subject, AdminPermissions.AffiliateNetworksManage, ct))
            throw new AffiliateNetworkException("admin.forbidden", 403);
    }

    private static IReadOnlyList<DateOnly> BuildPeriods(DateOnly from, DateOnly to, string granularity)
    {
        var periods = new List<DateOnly>();
        var current = granularity switch { "month" => new DateOnly(from.Year, from.Month, 1), "year" => new DateOnly(from.Year, 1, 1), _ => from };
        var end = granularity switch { "month" => new DateOnly(to.Year, to.Month, 1), "year" => new DateOnly(to.Year, 1, 1), _ => to };
        while (current <= end)
        {
            periods.Add(current);
            current = granularity switch { "month" => current.AddMonths(1), "year" => current.AddYears(1), _ => current.AddDays(1) };
        }
        return periods;
    }

    private static AffiliateReportPeriod AggregatePeriod(DateOnly period, string granularity,
        IReadOnlyDictionary<DateOnly, (int Links, int Orders, decimal Revenue)> data)
    {
        var end = granularity switch { "month" => period.AddMonths(1), "year" => period.AddYears(1), _ => period.AddDays(1) };
        var values = data.Where(x => x.Key >= period && x.Key < end).Select(x => x.Value);
        return new(granularity switch { "month" => period.ToString("yyyy-MM"), "year" => period.ToString("yyyy"), _ => period.ToString("yyyy-MM-dd") },
            values.Sum(x => x.Links), values.Sum(x => x.Orders), values.Sum(x => x.Revenue));
    }

    private static AffiliateReportTotals Sum(IEnumerable<AffiliateReportPeriod> periods)
    {
        var values = periods.ToArray();
        return new(values.Sum(x => x.LinksCreated), values.Sum(x => x.Orders), values.Sum(x => x.Revenue));
    }

    private static DateTime ToUtc(DateOnly date, TimeOnly time)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(local, VietnamTimeZone);
    }

    private static TimeZoneInfo ResolveVietnamTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time"); }
    }
}
