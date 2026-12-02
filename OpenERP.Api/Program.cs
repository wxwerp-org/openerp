using OpenERP.Api;
using OpenERP.Api.About;
using OpenERP.Api.Authentication;
using OpenERP.Api.Deployment;
using OpenERP.Api.Erp;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Printing;
using OpenERP.Api.Orders.Sources;
using OpenERP.Api.Persistence;

if (args is ["reset-admin-password", ..])
    return await ResetAdminPassword.RunAsync(args);
if (args is ["initialize-compose-credentials", ..])
    return ComposeCredentials.Run(args);

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddApplicationDatabase();
builder.AddApplicationCache();
builder.AddFileStorage();
builder.AddAccountAuthentication();
builder.Services.AddScoped<OrderListQuery>();
builder.Services.AddScoped<OrderReportQuery>();
builder.Services.AddScoped<IPlatformShops, PlatformShopDirectory>();
builder.Services.AddHttpClient<PlatformAgentApiClient>(client => client.Timeout = TimeSpan.FromSeconds(60))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    .RedactLoggedHeaders(["AccessToken"]);
builder.Services.AddTransient<IPlatformAgentApiClient>(services => services.GetRequiredService<PlatformAgentApiClient>());
builder.Services.AddTransient<AliExpressOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<AliExpressOrderSource>());
builder.Services.AddTransient<TikTokOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<TikTokOrderSource>());
builder.Services.AddTransient<OzonOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<OzonOrderSource>());
builder.Services.AddTransient<TemuPopOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<TemuPopOrderSource>());
builder.Services.AddTransient<TemuOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<TemuOrderSource>());
builder.Services.AddTransient<TemuLocalOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<TemuLocalOrderSource>());
builder.Services.AddTransient<WishOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<WishOrderSource>());
builder.Services.AddTransient<EtsyOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<EtsyOrderSource>());
builder.Services.AddTransient<ShopeeOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<ShopeeOrderSource>());
builder.Services.AddTransient<LazadaOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<LazadaOrderSource>());
builder.Services.AddTransient<DarazOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<DarazOrderSource>());
builder.Services.AddTransient<MomoOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<MomoOrderSource>());
builder.Services.AddTransient<VoghionOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<VoghionOrderSource>());
builder.Services.AddTransient<AeRuOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<AeRuOrderSource>());
builder.Services.AddTransient<SugumartOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<SugumartOrderSource>());
builder.Services.AddTransient<NoonOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<NoonOrderSource>());
builder.Services.AddTransient<TakealotOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<TakealotOrderSource>());
builder.Services.AddTransient<YandexOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<YandexOrderSource>());
builder.Services.AddTransient<YahooOrderSource>();
builder.Services.AddTransient<IPlatformOrderSource>(services => services.GetRequiredService<YahooOrderSource>());
builder.Services.AddTransient<PlatformOrderSources>();
builder.Services.AddTransient<AliExpressOrderLabelPrinter>();
builder.Services.AddTransient<IOrderLabelPrinter>(services => services.GetRequiredService<AliExpressOrderLabelPrinter>());
builder.Services.AddTransient<OrderLabelPrinters>();
builder.Services.AddScoped<IErpTokenStore, ErpTokenStore>();
builder.Services.AddHttpClient<WxwErpClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    })
    .RedactLoggedHeaders(["AccessToken"]);
builder.Services.AddTransient<IErpClient>(services => services.GetRequiredService<WxwErpClient>());
builder.Services.AddHttpClient<PlatformAbilityClient>(client => client.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddTransient<IPlatformAbilityClient>(services => services.GetRequiredService<PlatformAbilityClient>());
builder.Services.AddSignalR();
builder.Services.AddSingleton<IShopSyncNotifier, ShopSyncNotifier>();
builder.Services.AddSingleton<ShopSyncJob>();
builder.Services.AddSingleton<IShopSyncJob>(services => services.GetRequiredService<ShopSyncJob>());
builder.Services.AddOptions<ShopSyncOptions>()
    .Bind(builder.Configuration.GetSection("ShopSync"))
    .Validate(options => options.IntervalMinutes is
        >= ShopSyncOptions.MinIntervalMinutes and <= ShopSyncOptions.MaxIntervalMinutes,
        "ShopSync:IntervalMinutes 必须在 1 到 1440 之间。")
    .ValidateOnStart();
if (builder.Environment.IsDevelopment() || builder.Environment.IsProduction())
{
    builder.Services.AddScoped<OrderStore>();
    builder.Services.AddSingleton<OrderSyncJobs>();
    builder.Services.AddHostedService(services => services.GetRequiredService<OrderSyncJobs>());
    builder.Services.AddScoped<OrderSyncSettingsStore>();
    builder.Services.AddScoped<IOrderSyncSettingsStore>(services => services.GetRequiredService<OrderSyncSettingsStore>());
    builder.Services.AddOptions<OrderSyncSchedulerOptions>()
        .Bind(builder.Configuration.GetSection("OrderSync"))
        .Validate(options => options.SchedulerIntervalMinutes is
            >= OrderSyncSchedulerOptions.MinIntervalMinutes and <= OrderSyncSchedulerOptions.MaxIntervalMinutes,
            "OrderSync:SchedulerIntervalMinutes 必须在 1 到 1440 之间。")
        .ValidateOnStart();
    builder.Services.AddSingleton<OrderSyncScheduler>();
    builder.Services.AddHostedService(services => services.GetRequiredService<OrderSyncScheduler>());
    builder.Services.AddHostedService<ShopSyncScheduler>();
}

await using var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var stopping = app.Lifetime.ApplicationStopping;
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    if (app.Environment.IsDevelopment())
        await db.MigrateDevelopmentDatabaseAsync(stopping);
    await scope.ServiceProvider.GetRequiredService<AccountStore>().SeedAsync(stopping);
    await ReadModelBackfill.RunAsync(db, stopping);
}

app.UseAccountAuthentication();
app.MapDefaultEndpoints();
app.MapAccounts();
app.MapUserManagement();
app.MapAbout();
if (app.Environment.IsDevelopment() || app.Environment.IsProduction())
{
    await app.Services.InitializeFileStorageAsync(app.Lifetime.ApplicationStopping);
    app.MapFiles();
}
app.UseWebSockets();
app.MapErp();
app.MapHub<ErpHub>("/api/hubs/erp", options => options.CloseOnAuthenticationExpiration = true);
app.MapOrderList();
app.MapOrderDetail();
app.MapOrderDelete();
app.MapOrderLabels();
app.MapOrderReport();
app.MapPlatformShops();
if (app.Environment.IsDevelopment() || app.Environment.IsProduction())
    app.MapOrderSync();

await app.RunAsync();
return 0;
