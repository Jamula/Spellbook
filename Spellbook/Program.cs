using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Spellbook;
using Spellbook.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");
builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddScoped<DeckStore>();
builder.Services.AddScoped(sp =>
{
    var httpClient = sp.GetRequiredService<HttpClient>();
    return ExternalDeckImportService.CreateWithPagesProxy(httpClient, httpClient.BaseAddress);
});
builder.Services.AddScoped<IPkceAuthRequestStore, BrowserPkceAuthRequestStore>();
builder.Services.AddScoped<IAccountSessionSignal, BrowserAccountSessionSignal>();
builder.Services.AddScoped<AuthConfigClient>(sp => new AuthConfigClient(sp.GetRequiredService<HttpClient>()));
builder.Services.AddScoped<OidcTokenClient>(sp => new OidcTokenClient(sp.GetRequiredService<HttpClient>()));
builder.Services.AddScoped<AccountSessionBoundary>(sp =>
    new AccountSessionBoundary(
        configuration: null,
        timeProvider: null,
        onPrivateStateCleared: null,
        transactionStore: sp.GetRequiredService<IPkceAuthRequestStore>(),
        tokenClient: sp.GetRequiredService<OidcTokenClient>(),
        sessionSignal: sp.GetRequiredService<IAccountSessionSignal>()));
builder.Services.AddScoped<ILocalDeckBackingStore, DeckStoreLocalBackingStore>();
builder.Services.AddScoped<IPrivateDeckRepository, HttpPrivateDeckRepository>();
builder.Services.AddScoped<PrivateDeckSyncService>(sp =>
{
    var sync = new PrivateDeckSyncService(
        sp.GetRequiredService<IPrivateDeckRepository>(),
        sp.GetRequiredService<ILocalDeckBackingStore>());
    var boundary = sp.GetRequiredService<AccountSessionBoundary>();
    boundary.SessionChanged += () =>
    {
        var session = boundary.GetSession();
        if (session.Status != AccountSessionStatus.Authenticated ||
            session.Identity is null ||
            (sync.ActiveOwner is not null && !string.Equals(sync.ActiveOwner.OwnerId, session.Identity.AccountKey, StringComparison.Ordinal)))
        {
            sync.SignOut();
        }
    };
    return sync;
});
var ga4MeasurementId = builder.Configuration["Analytics:Ga4MeasurementId"];
var enhancedMeasurementDisabled = bool.TryParse(
    builder.Configuration["Analytics:EnhancedMeasurementDisabledConfirmed"],
    out var confirmed) && confirmed;
builder.Services.AddSingleton(new AnalyticsConfiguration(ga4MeasurementId, enhancedMeasurementDisabled));
builder.Services.AddScoped<AnalyticsConsentService>();
await builder.Build().RunAsync();
