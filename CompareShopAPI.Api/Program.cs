using CompareShopAPI.Api.Auth;
using CompareShopAPI.Api.Catalog;
using CompareShopAPI.Api.Admin;
using CompareShopAPI.Api.Health;
using CompareShopAPI.Api.Observability;
using CompareShopAPI.Infrastructure.Persistence;
using CompareShopAPI.Infrastructure.Catalog;
using CompareShopAPI.Application.Catalog;
using CompareShopAPI.Api.UserCommerce;
using CompareShopAPI.Application.UserCommerce;
using CompareShopAPI.Infrastructure.UserCommerce;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Scalar.AspNetCore;
using CompareShopAPI.Api.RateLimiting;
using CompareShopAPI.Api.Settings;
using CompareShopAPI.Application.Admin;
using CompareShopAPI.Application.Ingestion;
using CompareShopAPI.Infrastructure.Admin;
using CompareShopAPI.Api.Articles;
using CompareShopAPI.Application.Articles;
using CompareShopAPI.Infrastructure.Articles;
using CompareShopAPI.Infrastructure.Ingestion;
using CompareShopAPI.Api.Files;
using CompareShopAPI.Application.Files;
using CompareShopAPI.Infrastructure.Files;
using CompareShopAPI.Api.HomeShowcase;
using CompareShopAPI.Application.HomeShowcase;
using CompareShopAPI.Infrastructure.HomeShowcase;
using CompareShopAPI.Api.Complaints;
using CompareShopAPI.Application.Complaints;
using CompareShopAPI.Infrastructure.Complaints;

var seedCatalogRequested = CatalogSeedCommand.IsRequested(args);
var matchingFixtureRequested = MatchingFixtureCommand.IsRequested(args);
var migrateOnlyRequested = args.Contains("--migrate-only", StringComparer.Ordinal);
var builder = WebApplication.CreateBuilder(seedCatalogRequested || matchingFixtureRequested || migrateOnlyRequested ? Array.Empty<string>() : args);
builder.Services.AddDbContext<CompareShopDbContext>(options => options.UseSqlServer(
    builder.Configuration.GetConnectionString("CompareShopDb") ?? "", sql => sql.CommandTimeout(5)));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddMemoryCache();
builder.Services.AddScoped<IHomeShowcaseStore, EfHomeShowcaseStore>();
builder.Services.AddScoped<IHomeShowcaseAudit, EfHomeShowcaseAudit>();
builder.Services.AddScoped<HomeShowcaseService>();
builder.Services.AddScoped<IComplaintRepository, EfComplaintRepository>();
var complaintHolidayDates = (builder.Configuration.GetSection("Complaints:HolidayDates").Get<string[]>() ?? [])
    .Select(value => DateOnly.ParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
    .ToHashSet();
builder.Services.AddScoped(services => new ComplaintService(
    services.GetRequiredService<IComplaintRepository>(), services.GetRequiredService<IAdminPermissionReader>(),
    services.GetRequiredService<TimeProvider>(), complaintHolidayDates));
builder.Services.AddOptions<ComplaintRateLimitOptions>()
    .Bind(builder.Configuration.GetSection("RateLimiting:Complaints"))
    .Validate(options => options.IsValid, "Complaint rate limit settings must be positive.")
    .ValidateOnStart();
builder.Services.AddSingleton<IComplaintRateLimiter, ComplaintRateLimiter>();
builder.Services.AddScoped<ICatalogQueries, EfCatalogQueries>();
builder.Services.AddScoped<EfCountryData>();
builder.Services.AddScoped<ICountryCatalog>(services => services.GetRequiredService<EfCountryData>());
builder.Services.AddScoped<ICountryAdminData>(services => services.GetRequiredService<EfCountryData>());
builder.Services.AddScoped<CountrySelectionService>();
builder.Services.AddScoped<CountryAdminService>();
builder.Services.AddScoped<IPriceHistoryStore, EfPriceHistoryStore>();
builder.Services.AddScoped<CatalogService>();
builder.Services.AddScoped<IAffiliateRedirectRepository, EfAffiliateRedirectRepository>();
builder.Services.AddScoped<AffiliateRedirectService>();
builder.Services.AddSingleton<IClientIpHasher, HmacClientIpHasher>();
builder.Services.Configure<AffiliateRedirectRateLimitOptions>(builder.Configuration.GetSection(AffiliateRedirectRateLimitOptions.SectionName));
builder.Services.AddSingleton<IClientIpResolver, ClientIpResolver>();
builder.Services.AddSingleton<IAffiliateRedirectRateLimiter>(services => new RedisAffiliateRedirectRateLimiter(
    builder.Configuration["Redis:ConnectionString"],
    builder.Configuration["Redis:KeyPrefix"],
    services.GetRequiredService<Microsoft.Extensions.Options.IOptions<AffiliateRedirectRateLimitOptions>>(),
    services.GetRequiredService<ILogger<RedisAffiliateRedirectRateLimiter>>()));
builder.Services.AddScoped<IUserProvisioning, EfUserProvisioning>();
builder.Services.AddScoped<AdminIdentityProvisioningService>();
builder.Services.AddScoped<IUserCommerceRepository, EfUserCommerceRepository>();
builder.Services.AddScoped<WishlistService>();
builder.Services.AddScoped<PriceAlertService>();
builder.Services.AddScoped<PriceHistoryService>();
builder.Services.AddScoped<IAdminData>(services => new EfAdminData(
    services.GetRequiredService<CompareShopDbContext>(), services.GetRequiredService<TimeProvider>(),
    services.GetRequiredService<IConfiguration>().GetSection("Admin:ReadOnlyRoles").Get<string[]>()
        ?.Where(role => !string.IsNullOrWhiteSpace(role)).Select(role => role.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase)
        ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
builder.Services.AddScoped<IProductImageFileCatalog>(services => services.GetRequiredService<IAdminData>() as IProductImageFileCatalog
    ?? throw new InvalidOperationException("Product image Files catalog is unavailable."));
builder.Services.AddScoped<IBannedItemData, EfBannedItemData>();
builder.Services.AddScoped<BannedItemService>();
builder.Services.AddScoped<IArticleRepository, EfArticleRepository>();
builder.Services.AddScoped<IBlogArticleRepository, EfArticleRepository>();
builder.Services.AddScoped<IArticlePermissionGate, AdminArticlePermissionGate>();
builder.Services.AddScoped<IArticleProductLookup, UserCommerceArticleProductLookup>();
builder.Services.AddScoped<ArticleService>();
builder.Services.AddHostedService<ArticlePublishingWorker>();
builder.Services.AddScoped<BlogArticleService>();
builder.Services.AddScoped<EfSyncJobStore>();
builder.Services.AddScoped<ISyncJobStore>(services => services.GetRequiredService<EfSyncJobStore>());
builder.Services.AddScoped<ISyncJobLogWriter, EfSyncJobLogWriter>();
builder.Services.AddScoped<IDataSourceStore, EfDataSourceStore>();
builder.Services.AddScoped<IPriceHistoryRecorder, EfPriceHistoryRecorder>();
builder.Services.AddScoped<IAdminPermissionReader>(services => services.GetRequiredService<IAdminData>() as IAdminPermissionReader
    ?? throw new InvalidOperationException("Admin permission reader is unavailable."));
builder.Services.AddScoped<IngestionAdminService>();
builder.Services.AddScoped<DataSourceAdminService>();
builder.Services.AddScoped<AdminService>(services => new AdminService(
    services.GetRequiredService<IAdminData>(),
    services.GetRequiredService<IConfiguration>().GetSection("Admin:BootstrapSuperAdminSubjects").GetChildren()
        .Select(section => section.Value).Where(subject => !string.IsNullOrWhiteSpace(subject)).Cast<string>().ToHashSet(StringComparer.Ordinal),
    fileService: services.GetRequiredService<IFileDerivatives>(),
    fileCatalog: services.GetRequiredService<IProductImageFileCatalog>()));
builder.Services.AddScoped<CategoryImportService>();
builder.Services.AddScoped<IAffiliatePlatformStore, EfAffiliatePlatformStore>();
builder.Services.AddScoped<AffiliatePlatformService>();
builder.Services.AddScoped<EfAffiliateNetworkRepository>();
builder.Services.AddScoped<IAffiliateNetworkRepository>(services => services.GetRequiredService<EfAffiliateNetworkRepository>());
builder.Services.AddScoped<IAffiliateReportRepository>(services => services.GetRequiredService<EfAffiliateNetworkRepository>());
builder.Services.AddSingleton<IAffiliateCredentialProvider, ConfigurationAffiliateCredentialProvider>();
builder.Services.AddHttpClient<AccessTradeAdapter>(client => { client.BaseAddress = new Uri("https://api.accesstrade.vn"); client.Timeout = TimeSpan.FromSeconds(15); });
builder.Services.AddScoped<IAffiliateNetworkAdapter>(services => services.GetRequiredService<AccessTradeAdapter>());
builder.Services.AddScoped<IAffiliateNetworkAdapterRegistry, AffiliateNetworkAdapterRegistry>();
builder.Services.AddSingleton(services => new AffiliateNetworkRateLimiter(
    services.GetRequiredService<TimeProvider>(),
    builder.Configuration.GetValue<int?>("AffiliateNetworks:CreateLinkRateLimit:PermitLimit") ?? 10,
    builder.Configuration.GetValue<int?>("AffiliateNetworks:CreateLinkRateLimit:WindowSeconds") ?? 60));
builder.Services.AddScoped<AffiliateNetworkService>(services => new AffiliateNetworkService(
    services.GetRequiredService<IAffiliateNetworkRepository>(), services.GetRequiredService<IAffiliateNetworkAdapterRegistry>(),
    services.GetRequiredService<IAdminPermissionReader>(), services.GetRequiredService<TimeProvider>(),
    services.GetRequiredService<ILogger<AffiliateNetworkService>>(), services.GetRequiredService<AffiliateNetworkRateLimiter>()));
builder.Services.AddScoped(services => new AffiliateReportService(services.GetRequiredService<IAffiliateReportRepository>(),
    services.GetRequiredService<IAffiliateNetworkAdapterRegistry>(), services.GetRequiredService<IAdminPermissionReader>(),
    services.GetRequiredService<TimeProvider>(), builder.Configuration.GetValue<int?>("AffiliateNetworks:ReportSync:MaxRangeDays") ?? 732,
    builder.Configuration.GetValue<int?>("AffiliateNetworks:ReportSync:ManualCooldownSeconds") ?? 60));
builder.Services.AddScoped<IFileRepository, EfFileRepository>();
builder.Services.AddScoped<IFileObjectStorage, MinioFileObjectStorage>();
builder.Services.AddSingleton<IImageDerivativeProcessor, SkiaImageDerivativeProcessor>();
builder.Services.AddScoped<IFilePermissionGate, AdminFilePermissionGate>();
builder.Services.AddScoped<FileService>();
builder.Services.AddHostedService<FileDeletionReconciler>();
builder.Services.AddScoped<IFileDerivatives, DeferredFileDerivatives>();
builder.Services.AddSingleton<MigrationState>();
builder.Services.AddHealthChecks().AddCheck<DatabaseHealth>("database", tags: ["ready"]);
builder.Services.AddCors(options => options.AddPolicy("UiClients", policy =>
{
    var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
    if (origins.Length > 0) policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod();
}));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    var authority = builder.Configuration["Keycloak:Authority"];
    var audience = builder.Configuration["Keycloak:Audience"];
    options.MapInboundClaims = false;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ValidateIssuerSigningKey = true
    };
    if (!string.IsNullOrWhiteSpace(authority) && !string.IsNullOrWhiteSpace(audience))
    {
        options.Authority = authority;
        options.Audience = audience;
    }
    // With no issuer/audience/signing keys configured all bearer tokens fail closed.
}).AddJwtBearer(AuthApiAuthenticationDefaults.Scheme, options =>
{
});
builder.Services.AddHttpClient(AuthApiJwksOptionsPostConfigure.HttpClientName);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IPostConfigureOptions<JwtBearerOptions>, AuthApiJwksOptionsPostConfigure>();
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Admin", policy => policy.RequireAuthenticatedUser().AddRequirements(new AdminClientRoleRequirement()));
    options.AddPolicy("AuthenticatedUser", policy => policy.AddAuthenticationSchemes(AuthApiAuthenticationDefaults.Scheme)
        .RequireAuthenticatedUser()
        .RequireAssertion(context => !string.IsNullOrWhiteSpace(context.User.FindFirst("sub")?.Value)
            && string.Equals(context.User.FindFirst("email_verified")?.Value, "true", StringComparison.OrdinalIgnoreCase)));
});
builder.Services.AddSingleton<IAuthorizationHandler, AdminClientRoleHandler>();
builder.Services.AddOpenApi(options => options.AddSchemaTransformer((schema, context, _) =>
{
    if (context.JsonTypeInfo.Type == typeof(OptionalNullableInt))
    {
        schema.Type = JsonSchemaType.Integer | JsonSchemaType.Null;
        schema.Format = null;
        schema.Properties = new Dictionary<string, IOpenApiSchema>();
    }

    return Task.CompletedTask;
}));
builder.Services.AddCompareShopTelemetry(builder.Configuration);
var app = builder.Build();
if (migrateOnlyRequested)
{
    try
    {
        await app.ApplyMigrationsOnlyAsync();
        return;
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "One-off database migration failed.");
        Environment.ExitCode = 1;
        return;
    }
}
if (await CatalogSeedCommand.TryRunAsync(args, app.Environment, app.Configuration, app.Services, app.Logger)) return;
if (await MatchingFixtureCommand.TryRunAsync(args, app.Environment, app.Configuration, app.Services)) return;
app.UseMiddleware<AdminHeadRequestMiddleware>();
app.UseRouting();
app.UseCors("UiClients");
app.UseAuthentication();
app.UseMiddleware<AdminIdentityProvisioningMiddleware>();
app.UseAuthorization();
app.UseMiddleware<AdminReadOnlyRoleMiddleware>();
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous();
app.MapGroup("/admin").RequireAuthorization("Admin").MapAdminEndpoints();
app.MapGroup("/admin").RequireAuthorization("Admin").MapAdminComplaintEndpoints();
app.MapGroup("/admin").RequireAuthorization("Admin").MapHomeShowcaseEndpoints();
app.MapGroup("/api/v1").MapCatalogEndpoints();
app.MapGroup("/api/v1").MapPublicHomeShowcaseEndpoints();
app.MapGroup("/api/v1/public").MapPublicComplaintEndpoints();
app.MapGroup("/api/v1").MapPublicSiteConfigEndpoints();
app.MapGroup("/api/v1").MapUserCommerceEndpoints();
app.MapGroup("/api/v1").MapArticleBlogEndpoints();
app.MapGroup("/admin").RequireAuthorization("Admin").MapAdminArticleBlogEndpoints();
app.MapGroup("/admin").RequireAuthorization("Admin").MapAdminFileEndpoints();
app.MapGroup("/files").AllowAnonymous().MapPublicFileEndpoints();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference("/docs");
}
await app.ApplyMigrationsAsync();
app.Run();
public partial class Program;
