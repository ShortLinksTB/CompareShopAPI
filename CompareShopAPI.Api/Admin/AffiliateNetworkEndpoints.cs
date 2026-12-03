using Microsoft.AspNetCore.Http.HttpResults;
using System.Text;
using CompareShopAPI.Application.Admin;

namespace CompareShopAPI.Api.Admin;

public static class AffiliateNetworkEndpoints
{
    public static RouteGroupBuilder MapAffiliateNetworkEndpoints(this RouteGroupBuilder admin)
    {
        var group = admin.MapGroup("/affiliate-networks");
        group.MapGet("/{code}/overview", async (HttpContext c, string code, string? granularity, DateOnly? from, DateOnly? to,
            AffiliateReportService reports, TimeProvider clock, CancellationToken ct) =>
        {
            var vietnam = GetVietnamTimeZone();
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, vietnam));
            var end = to ?? today;
            var start = from ?? end.AddDays(-29);
            return await Run(c, () => reports.Overview(Subject(c), code, granularity ?? "day", start, end, ct));
        });
        group.MapPost("/{code}/sync", async (HttpContext c, string code, AffiliateReportService reports, CancellationToken ct) =>
        {
            try { return Results.Accepted(value: await reports.Enqueue(Subject(c), code, ct)); }
            catch (AffiliateNetworkException ex) { return Results.Problem(ex.Code, statusCode: ex.StatusCode, extensions: new Dictionary<string, object?> { ["code"] = ex.Code }); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { throw; }
        });
        group.MapGet("/", async (HttpContext c, AffiliateNetworkService service, CancellationToken ct) => await Run(c, async () => new { items = await service.List(Subject(c), ct) }));
        group.MapGet("/{code}/campaigns", async (HttpContext c, string code, int? page, int? pageSize, string? approval, AffiliateNetworkService service, CancellationToken ct) =>
            await Run(c, () => service.Campaigns(Subject(c), code, page ?? 1, pageSize ?? 20, approval, ct)));
        group.MapPost("/{code}/links", async (HttpContext c, string code, CreateNetworkLinkRequest request, AffiliateNetworkService service, CancellationToken ct) =>
            await Run(c, () => service.CreateLinks(Subject(c), code, request, ct)));
        group.MapGet("/{code}/links", async (HttpContext c, string code, DateTime? from, DateTime? to, string? campaignId, string? status, string? q,
            int? page, int? pageSize, string? format, AffiliateNetworkService service, CancellationToken ct) =>
        {
            var csvRequested = string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase);
            if (format is not null && !csvRequested && !string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["format"] = ["Format must be json or csv."] });
            var pageNumber = csvRequested ? 1 : page ?? 1;
            var requestedPageSize = csvRequested ? 100 : pageSize ?? 20;
            var result = await Run(c, () => service.Links(Subject(c), code, new(from, to, campaignId, status, q, pageNumber, requestedPageSize), ct));
            if (result is not Ok<NetworkLinkPage> ok || !csvRequested) return result;
            var data = (NetworkLinkPage)ok.Value!;
            var allRows = data.Items.ToList();
            for (var nextPage = pageNumber + 1; nextPage <= data.TotalPages; nextPage++)
            {
                var next = await service.Links(Subject(c), code, new(from, to, campaignId, status, q, nextPage, 100), ct);
                allRows.AddRange(next.Items);
            }
            var csv = new StringBuilder("id,networkCode,networkName,createdAtUtc,campaignId,campaignName,originalUrl,affiliateUrl,shortUrl,utmSource,utmMedium,utmCampaign,utmContent,sub1,sub2,sub3,sub4,postCode,status,errorCode,createdBy\r\n");
            foreach (var x in allRows) csv.AppendJoin(',', new[] { x.Id.ToString(), x.NetworkCode, x.NetworkName, x.CreatedAtUtc.ToString("O"), x.CampaignExternalId, x.CampaignName,
                x.OriginalUrl, x.AffiliateUrl, x.ShortUrl, x.UtmSource, x.UtmMedium, x.UtmCampaign, x.UtmContent, x.Sub1, x.Sub2, x.Sub3, x.Sub4, x.PostCode,
                x.Status, x.ErrorCode, x.CreatedBy }.Select(Escape)).Append("\r\n");
            return Results.File(new UTF8Encoding(true).GetBytes(csv.ToString()), "text/csv; charset=utf-8", "affiliate-links.csv");
        });
        return admin;
    }

    private static string? Subject(HttpContext context) => context.User.FindFirst("sub")?.Value;
    private static TimeZoneInfo GetVietnamTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time"); }
    }
    private static string Escape(string? value) => "\"" + (value ?? "").Replace("\"", "\"\"") + "\"";
    private static async Task<IResult> Run<T>(HttpContext context, Func<Task<T>> action)
    {
        try { return Results.Ok(await action()); }
        catch (AffiliateNetworkException ex) { return Results.Problem(ex.Code, statusCode: ex.StatusCode, extensions: new Dictionary<string, object?> { ["code"] = ex.Code }); }
        catch (AdminUnauthorizedException) { return Results.Problem("Unauthorized", statusCode: 401); }
        catch (AdminForbiddenException) { return Results.Problem("Forbidden", statusCode: 403); }
        catch (ArgumentException ex) { return Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = [ex.Message] }); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
    }
}
