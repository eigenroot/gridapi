using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Grid.Api.Common;
using Grid.Api.Data;
using Grid.Api.Features.AppConfig;
using Grid.Api.Features.Auth;
using Grid.Api.Features.BillPayments;
using Grid.Api.Features.Catalogue;
using Grid.Api.Features.Consumers;
using Grid.Api.Features.Kyc;
using Grid.Api.Features.Marketplace;
using Grid.Api.Features.Media;
using Grid.Api.Features.Ops;
using Grid.Api.Features.Properties;
using Grid.Api.Features.ProviderLeads;
using Grid.Api.Features.Providers;
using Grid.Api.Features.QuickBuy;
using Grid.Api.Features.Support;
using Grid.Api.Features.UtilityAccounts;
using Grid.Api.Integrations.Hubtel;
using Grid.Api.Integrations.Sms;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
var services = builder.Services;
var config = builder.Configuration;

// Hubtel callback URLs carry signatures; keep full request URLs out of the logs.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
// The payment worker polls constantly, and the production image has no appsettings.json to quiet this.
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
builder.AddGridTelemetry();

// ---- Options (validated at startup so a bad deploy fails fast) ----
services.AddOptions<OtpOptions>().Bind(config.GetSection(OtpOptions.Section)).ValidateOnStart();
services.AddOptions<JwtOptions>().Bind(config.GetSection(JwtOptions.Section)).ValidateOnStart();
services.AddOptions<SmsOptions>().Bind(config.GetSection(SmsOptions.Section)).ValidateOnStart();
services.AddOptions<KycOptions>().Bind(config.GetSection(KycOptions.Section)).ValidateOnStart();
services.AddOptions<MediaOptions>().Bind(config.GetSection(MediaOptions.Section)).ValidateOnStart();
services.AddOptions<PayoutOptions>().Bind(config.GetSection(PayoutOptions.Section)).ValidateOnStart();
services.AddOptions<BillPaymentOptions>().Bind(config.GetSection(BillPaymentOptions.Section)).ValidateOnStart();
services.AddOptions<QuickBuyOptions>().Bind(config.GetSection(QuickBuyOptions.Section)).ValidateOnStart();
services.AddOptions<MarketplaceOptions>().Bind(config.GetSection(MarketplaceOptions.Section)).ValidateOnStart();
services.AddOptions<AppConfigOptions>().Bind(config.GetSection(AppConfigOptions.Section));
services.AddOptions<OpsOptions>().Bind(config.GetSection(OpsOptions.Section)).ValidateOnStart();
services.AddOptions<LeadOptions>().Bind(config.GetSection(LeadOptions.Section)).ValidateOnStart();
services.AddSingleton<IValidateOptions<LeadOptions>, LeadOptionsValidator>();
services.AddSingleton<IValidateOptions<MarketplaceOptions>, MarketplaceOptionsValidator>();
services.AddSingleton<IValidateOptions<OtpOptions>, OtpOptionsValidator>();
services.AddSingleton<IValidateOptions<OpsOptions>, ReviewNumbersNotOperatorsValidator>();
services.AddSingleton<ReviewAccounts>();
services.AddSingleton<IValidateOptions<JwtOptions>, JwtOptionsValidator>();
services.AddSingleton<IValidateOptions<SmsOptions>, SmsOptionsValidator>();
services.AddSingleton<IValidateOptions<KycOptions>, KycOptionsValidator>();
services.AddSingleton<IValidateOptions<MediaOptions>, MediaOptionsValidator>();
services.AddSingleton<IValidateOptions<PayoutOptions>, PayoutOptionsValidator>();
services.AddSingleton<IValidateOptions<BillPaymentOptions>, BillPaymentOptionsValidator>();
services.AddSingleton<IValidateOptions<QuickBuyOptions>, QuickBuyOptionsValidator>();

if (builder.Environment.IsProduction() && config.GetValue<bool>("Otp:DevelopmentMode"))
    throw new InvalidOperationException("Otp:DevelopmentMode must not be enabled in Production.");
if (builder.Environment.IsProduction()
    && config.GetValue<Grid.Api.Features.ServicePayments.ServicePaymentMode>("Marketplace:PaymentMode") == Grid.Api.Features.ServicePayments.ServicePaymentMode.Simulated)
    throw new InvalidOperationException("Marketplace:PaymentMode must not be Simulated in Production.");

// ---- Infrastructure ----
services.AddSingleton(TimeProvider.System);
services.AddHttpContextAccessor();
services.AddDbContext<GridDbContext>(o => o
    .UseNpgsql(config.GetConnectionString("Grid"))
    .UseSnakeCaseNamingConvention());

services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);

if (config.GetValue<bool>("ReverseProxy:TrustForwardedHeaders"))
{
    // Behind Caddy on the same host: take the client IP from X-Forwarded-For.
    services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.KnownIPNetworks.Clear();
        o.KnownProxies.Clear();
    });
}

// ---- SMS: every provider is registered; Sms:Provider / Sms:FallbackProvider choose between them ----
services.AddSingleton<ISmsSender, LogSmsSender>();
services.AddHttpClient<ArkeselSmsSender>(c => c.Timeout = TimeSpan.FromSeconds(15));
services.AddHttpClient<HubtelSmsSender>(c => c.Timeout = TimeSpan.FromSeconds(15));
services.AddTransient<ISmsSender>(sp => sp.GetRequiredService<ArkeselSmsSender>());
services.AddTransient<ISmsSender>(sp => sp.GetRequiredService<HubtelSmsSender>());
services.AddScoped<SmsRouter>();

// ---- KYC: optional; with Kyc:Provider=None nothing calls out ----
if (config.GetValue<KycProviderKind>("Kyc:Provider") == KycProviderKind.Hubtel)
{
    services.AddHttpClient<HubtelIdentityLookup>();
    services.AddTransient<IIdentityLookup>(sp => sp.GetRequiredService<HubtelIdentityLookup>());
}
else
{
    services.AddSingleton<IIdentityLookup, NoIdentityLookup>();
}
services.AddScoped<KycProcessor>();
services.AddHostedService<KycWorker>();

// ---- Bill payments through Hubtel; Payments:Enabled opens them to customers ----
services.AddHttpClient<HubtelPayments>()
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10) })
    .RemoveAllLoggers();
services.AddSingleton<CallbackUrls>();
services.AddScoped<OrderTransitions>();
services.AddMemoryCache();
services.AddScoped<OrderService>();
services.AddScoped<HubtelCallbackHandler>();
services.AddScoped<FinanceService>();
services.AddScoped<FulfilmentTexts>();
services.AddScoped<BillPaymentProcessor>();
services.AddHostedService<BillPaymentWorker>();

// ---- Quick Buy: typed airtime and data requests on a standing approval; QuickBuy:Enabled opens it ----
services.AddScoped<MandateService>();
services.AddScoped<QuickBuyService>();
services.AddHttpClient<IPurchaseParser, OpenAiPurchaseParser>().RemoveAllLoggers();

// ---- Auth ----
services.AddScoped<OtpService>();
services.AddScoped<AccountDeletion>();
services.AddScoped<TokenService>();
services.AddScoped<CurrentConsumer>();

// ---- Provider onboarding and media ----
services.AddScoped<CurrentProvider>();
services.AddSingleton<PayoutProtector>();
if (config.GetValue<MediaProvider>("Media:Provider") == MediaProvider.R2)
{
    services.AddHttpClient<R2MediaStore>(c => c.Timeout = TimeSpan.FromSeconds(30)).RemoveAllLoggers();
    services.AddTransient<IMediaStore>(sp => sp.GetRequiredService<R2MediaStore>());
}
else
{
    services.AddSingleton<IMediaStore, LocalMediaStore>();
}

// ---- Marketplace: bookings, offers, jobs, earnings; Marketplace:Enabled opens booking to customers ----
services.AddScoped<Grid.Api.Features.ServicePayments.ServicePaymentService>();
services.AddScoped<Dispatcher>();
services.AddScoped<JobService>();
services.AddScoped<MarketplaceProcessor>();
services.AddHostedService<MarketplaceWorker>();
services.AddScoped<OpsAccess>();
services.AddScoped<ProviderLeadLinker>();

services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<IOptions<JwtOptions>, TimeProvider>((o, jwt, time) =>
    {
        var skew = TimeSpan.FromSeconds(30);
        o.MapInboundClaims = false;
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = jwt.Value.Issuer,
            ValidAudience = jwt.Value.Audience,
            IssuerSigningKey = TokenService.SigningKey(jwt.Value),
            // Judge expiry by the same clock that issued the token.
            LifetimeValidator = (notBefore, expires, _, _) =>
            {
                var now = time.GetUtcNow().UtcDateTime;
                return (notBefore is null || notBefore <= now + skew) && expires is { } exp && exp > now - skew;
            },
        };
        o.Events = new JwtBearerEvents
        {
            // Keep 401/403 in the standard envelope. 401 is what tells the apps to refresh.
            OnChallenge = async ctx =>
            {
                ctx.HandleResponse();
                await Envelope.WriteErrorAsync(ctx.HttpContext, StatusCodes.Status401Unauthorized,
                    "auth.unauthenticated", "Sign in to continue.");
            },
            OnForbidden = ctx => Envelope.WriteErrorAsync(ctx.HttpContext, StatusCodes.Status403Forbidden,
                "auth.forbidden", "You don't have access to this."),
        };
    });
services.AddAuthorization();

services.AddRateLimiter(o =>
{
    // Per-IP backstop for the OTP endpoints; per-phone limits are enforced by OtpService.
    o.AddPolicy(AuthEndpoints.OtpRateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = config.GetValue("RateLimits:OtpPerIpPerHour", 30),
            Window = TimeSpan.FromHours(1),
        }));
    // Each order prompts a wallet; this keeps a stuck client from spamming the customer.
    o.AddPolicy(BillPaymentEndpoints.RateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst("sub")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = config.GetValue("RateLimits:PaymentsPerUserPerMinute", 30),
            Window = TimeSpan.FromMinutes(1),
        }));
    // Website applications. Keyed on the visitor's IP the website reports, once its key checks out.
    o.AddPolicy(ProviderLeadEndpoints.RateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        ProviderLeadEndpoints.RateLimitKey(http),
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = config.GetValue("Leads:PerIpPerHour", 20),
            Window = TimeSpan.FromHours(1),
        }));
    o.OnRejected = async (ctx, _) =>
    {
        var retryAfter = ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var r) ? (int)r.TotalSeconds : 3600;
        var policy = ctx.HttpContext.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute>()?.PolicyName;
        await Envelope.WriteErrorAsync(ctx.HttpContext, StatusCodes.Status429TooManyRequests,
            policy switch
            {
                BillPaymentEndpoints.RateLimitPolicy => "payments.rate_limited",
                ProviderLeadEndpoints.RateLimitPolicy => "leads.rate_limited",
                _ => "auth.otp_rate_limited",
            },
            "Too many requests. Try again later.", new { retryAfterSeconds = retryAfter });
    };
});

services.AddOpenApi();

var app = builder.Build();

// A deployment can apply migrations once and exit before starting HTTP or workers.
if (config.GetValue<bool>("Database:MigrateOnly"))
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<GridDbContext>();
    await db.Database.MigrateAsync();
    Console.WriteLine("Database migrations completed.");
    return;
}

// ---- Pipeline ----
if (config.GetValue<bool>("ReverseProxy:TrustForwardedHeaders")) app.UseForwardedHeaders();
app.UseMiddleware<ErrorHandlingMiddleware>();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

if (config.GetValue("Docs:Enabled", !app.Environment.IsProduction()))
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.MapGet("/health", async (GridDbContext db, CancellationToken ct) =>
    await db.Database.CanConnectAsync(ct)
        ? Results.Ok(new { status = "ok" })
        : Results.Json(new { status = "database_unreachable" }, statusCode: 503))
    .ExcludeFromDescription();

var api = app.MapGroup("/api/v1");
api.MapAuthEndpoints();
api.MapConsumerEndpoints();
api.MapPropertyEndpoints();
api.MapUtilityAccountEndpoints();
api.MapCatalogueEndpoints();
api.MapAppConfigEndpoints();
api.MapMediaEndpoints();
api.MapProviderAccountEndpoints();
api.MapProviderApplicationEndpoints();
api.MapProviderSetupEndpoints();
api.MapProviderEvidenceEndpoints();
api.MapPayoutMethodEndpoints();
api.MapProviderProfileEndpoints();
api.MapProviderWorkEndpoints();
api.MapServiceRequestEndpoints();
api.MapSupportEndpoints();
api.MapProviderLeadEndpoints();
api.MapOpsEndpoints();
api.MapBillPaymentEndpoints();
api.MapQuickBuyEndpoints();

// Unknown routes get the envelope too.
app.MapFallback((HttpContext http) =>
    Envelope.WriteErrorAsync(http, StatusCodes.Status404NotFound, "route.not_found", "No such endpoint."));

if (config.GetValue("Database:MigrateOnStartup", app.Environment.IsDevelopment()))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<GridDbContext>();
    await db.Database.MigrateAsync();
    if (app.Environment.IsDevelopment())
        await DevelopmentSeed.RunAsync(db, scope.ServiceProvider.GetRequiredService<PayoutProtector>());
}

app.Run();

public partial class Program;
