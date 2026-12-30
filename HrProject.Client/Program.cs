using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Authentication.WebAssembly.Msal.Models;
using HrProject.Client;
using HrProject.Client.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

var apiOrigin = builder.Configuration["Api:BaseUrl"] ?? "http://localhost:5025";
var apiScope = builder.Configuration["Api:Scope"]
    ?? "api://da6648e6-17b3-408b-8fc0-bf570f846ae7/users.read";

// HttpClientFactory creates message handlers in its own DI scope. LoadingState
// must be shared with MainLayout so request activity reaches the visible UI.
builder.Services.AddSingleton<LoadingState>();
builder.Services.AddTransient<LoadingHttpMessageHandler>();
builder.Services.AddSingleton<NavPendingRefreshState>();
builder.Services.AddSingleton<MasterDataLookupService>();
builder.Services.AddTransient<NavPendingRefreshHttpMessageHandler>();
// HttpClientFactory constructs handlers in independent DI scopes. The local
// session must be shared or foreground/background clients can race while
// rotating the same refresh token and intermittently send requests without a
// bearer token.
builder.Services.AddSingleton<LocalAuthSession>();
builder.Services.AddTransient<LocalOrMicrosoftAuthorizationMessageHandler>();

builder.Services.AddHttpClient("HrApiAnonymous", client =>
{
    client.BaseAddress = new Uri($"{apiOrigin.TrimEnd('/')}/");
});

builder.Services.AddHttpClient("HrApi", client =>
{
    client.BaseAddress = new Uri($"{apiOrigin.TrimEnd('/')}/");
})
.AddHttpMessageHandler<LocalOrMicrosoftAuthorizationMessageHandler>()
.AddHttpMessageHandler<NavPendingRefreshHttpMessageHandler>()
.AddHttpMessageHandler<LoadingHttpMessageHandler>();

// Background navigation counters must not open the full-page loading overlay.
builder.Services.AddHttpClient("HrApiBackground", client =>
{
    client.BaseAddress = new Uri($"{apiOrigin.TrimEnd('/')}/");
})
.AddHttpMessageHandler<LocalOrMicrosoftAuthorizationMessageHandler>();

builder.Services.AddScoped(provider =>
    provider.GetRequiredService<IHttpClientFactory>().CreateClient("HrApi"));
builder.Services.AddScoped<PageAvailabilityState>();
builder.Services.AddScoped<ListReturnState>();

builder.Services.AddMsalAuthentication(options =>
{
    builder.Configuration.Bind("AzureAd", options.ProviderOptions.Authentication);
    options.ProviderOptions.LoginMode = "redirect";
    // Keep the Microsoft session available to links opened in another tab of
    // the same browser (for example links from email or Outlook Calendar).
    options.ProviderOptions.Cache.CacheLocation = "localStorage";
    options.ProviderOptions.DefaultAccessTokenScopes.Add(apiScope);
    options.ProviderOptions.Authentication.PostLogoutRedirectUri =
        builder.HostEnvironment.BaseAddress.TrimEnd('/') +
        "/authentication/logout-callback";
});

// Keep Microsoft authentication available while allowing a local session to
// become the active Blazor authentication state for /local-login users.
builder.Services.AddScoped<RemoteAuthenticationService<RemoteAuthenticationState, RemoteUserAccount, MsalProviderOptions>>();
builder.Services.AddScoped<IAccessTokenProvider>(provider =>
    provider.GetRequiredService<RemoteAuthenticationService<RemoteAuthenticationState, RemoteUserAccount, MsalProviderOptions>>());
builder.Services.AddScoped<IRemoteAuthenticationService<RemoteAuthenticationState>>(provider =>
    provider.GetRequiredService<RemoteAuthenticationService<RemoteAuthenticationState, RemoteUserAccount, MsalProviderOptions>>());
builder.Services.AddScoped<AuthenticationStateProvider, CompositeAuthenticationStateProvider>();

await builder.Build().RunAsync();
