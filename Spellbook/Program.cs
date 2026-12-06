using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Spellbook;
using Spellbook.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");
builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddScoped<DeckStore>();
builder.Services.AddScoped(sp => ExternalDeckImportService.CreateDefault(sp.GetRequiredService<HttpClient>()));
builder.Services.AddScoped<IPkceAuthRequestStore, BrowserPkceAuthRequestStore>();
builder.Services.AddScoped<AccountSessionBoundary>();
var ga4MeasurementId = builder.Configuration["Analytics:Ga4MeasurementId"];
var enhancedMeasurementDisabled = bool.TryParse(
    builder.Configuration["Analytics:EnhancedMeasurementDisabledConfirmed"],
    out var confirmed) && confirmed;
builder.Services.AddSingleton(new AnalyticsConfiguration(ga4MeasurementId, enhancedMeasurementDisabled));
builder.Services.AddScoped<AnalyticsConsentService>();
await builder.Build().RunAsync();
