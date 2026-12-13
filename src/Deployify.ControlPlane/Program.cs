using System;
using System.Linq;
using System.Text.Json.Serialization;
using Deployify.ControlPlane.Cli;
using Deployify.ControlPlane.Components;
using Deployify.ControlPlane.Hubs;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.Security;
using Deployify.ControlPlane.State;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<ControlPlaneOptions>()
    .Bind(builder.Configuration.GetSection(ControlPlaneOptions.Section))
    .Validate(o => !string.IsNullOrWhiteSpace(o.WorkingDirectory),
        "ControlPlane:WorkingDirectory must name the AppHost directory that holds deployify-state.json.")
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<ControlPlaneOptions>, AccessRulesValidator>();

// A relative WorkingDirectory is relative to the app, not to wherever it was started from.
builder.Services.PostConfigure<ControlPlaneOptions>(o =>
{
    if (!string.IsNullOrWhiteSpace(o.WorkingDirectory) && !System.IO.Path.IsPathRooted(o.WorkingDirectory))
    {
        o.WorkingDirectory = System.IO.Path.GetFullPath(System.IO.Path.Combine(builder.Environment.ContentRootPath, o.WorkingDirectory));
    }
});

var auth = builder.Configuration.GetSection(ControlPlaneOptions.Section).Get<ControlPlaneOptions>()?.Auth ?? new ControlPlaneAuthOptions();
AddAuthentication(builder, auth);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<HubTokenService>();
builder.Services.AddSingleton<EnvironmentDirectory>();
builder.Services.AddSingleton<IDeployifyCli, DeployifyCli>();
builder.Services.AddSingleton<EnvironmentCatalog>();
builder.Services.AddSingleton<DriftReports>();
builder.Services.AddSingleton<SnapshotReader>();
builder.Services.AddSingleton<SnapshotStore>();
builder.Services.AddSingleton<StateRefresher>();
builder.Services.AddSingleton<HubNotifier>();
builder.Services.AddSingleton<LockService>();
builder.Services.AddSingleton<RequestService>();

// Requests load before the first poll, so the first snapshot already shows the open ones.
builder.Services.AddHostedService(sp => sp.GetRequiredService<RequestService>());
builder.Services.AddHostedService<StatePoller>();
builder.Services.AddHostedService<DriftChecker>();

builder.Services.AddSignalR()
    .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddHttpContextAccessor();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapHub<ControlPlaneHub>(ControlPlaneHub.Path);
app.MapGet("/healthz", () => Results.Text("ok")).AllowAnonymous();
if (auth.Mode == AuthMode.OpenIdConnect)
{
    // Open to anyone signed in, so someone who isn't a viewer can sign out and in as someone else.
    app.MapPost(SignOutEndpoint.Path, SignOutEndpoint.HandleAsync).RequireAuthorization(ControlPlanePolicies.SignedIn);
}

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .RequireAuthorization();

app.Run();

static void AddAuthentication(WebApplicationBuilder builder, ControlPlaneAuthOptions auth)
{
    string browserScheme;
    AuthenticationBuilder authentication;
    if (auth.Mode == AuthMode.Development)
    {
        if (!builder.Environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "ControlPlane:Auth:Mode is Development, which lets anyone in without signing in. " +
                "It only works when ASPNETCORE_ENVIRONMENT is Development; configure OpenIdConnect instead.");
        }

        browserScheme = DevelopmentAuthenticationHandler.SchemeName;
        authentication = builder.Services.AddAuthentication(browserScheme)
            .AddScheme<AuthenticationSchemeOptions, DevelopmentAuthenticationHandler>(browserScheme, null);
    }
    else
    {
        if (string.IsNullOrWhiteSpace(auth.Authority) || string.IsNullOrWhiteSpace(auth.ClientId))
        {
            throw new InvalidOperationException(
                "Set ControlPlane:Auth:Authority and ControlPlane:Auth:ClientId for OpenID Connect sign-in " +
                "(or ControlPlane:Auth:Mode to Development, in development only).");
        }

        browserScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        authentication = builder.Services
            .AddAuthentication(o =>
            {
                o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                o.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddCookie(o =>
            {
                o.Cookie.Name = "deployify-control-plane";
                o.Cookie.HttpOnly = true;
                o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.SlidingExpiration = true;
                o.ExpireTimeSpan = TimeSpan.FromHours(8);
            })
            .AddOpenIdConnect(o =>
            {
                o.Authority = auth.Authority;
                o.ClientId = auth.ClientId;
                o.ClientSecret = auth.ClientSecret;
                o.ResponseType = "code";
                o.UsePkce = true;
                o.SaveTokens = false;
                o.MapInboundClaims = false;
                o.GetClaimsFromUserInfoEndpoint = true;
                o.Scope.Clear();
                foreach (var scope in auth.Scopes)
                {
                    o.Scope.Add(scope);
                }

                o.TokenValidationParameters.NameClaimType = auth.NameClaimType;
                o.TokenValidationParameters.RoleClaimType = auth.RoleClaimType;

                // Access is decided on the user's ID, never on a name the user may be able to change.
                o.Events.OnTokenValidated = context =>
                {
                    var identity = context.Principal?.Identity as System.Security.Claims.ClaimsIdentity;
                    if (identity?.FindFirst(auth.UserIdClaimType)?.Value is not { Length: > 0 } id)
                    {
                        context.Fail($"The identity provider sent no '{auth.UserIdClaimType}' claim " +
                                     "(ControlPlane:Auth:UserIdClaimType), so the user can't be identified.");
                        return System.Threading.Tasks.Task.CompletedTask;
                    }

                    identity.AddClaim(new System.Security.Claims.Claim(Actor.IdClaimType, id));
                    return System.Threading.Tasks.Task.CompletedTask;
                };
            });
    }

    authentication.AddScheme<AuthenticationSchemeOptions, HubTokenAuthenticationHandler>(HubTokenAuthenticationHandler.SchemeName, null);

    // Every page, and anything else without its own rule, is for viewers (ControlPlane:Viewers).
    var viewers = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder(browserScheme)
        .RequireAuthenticatedUser()
        .AddRequirements(new ViewerRequirement())
        .Build();
    builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, ViewerAuthorizationHandler>();
    builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, ViewerDeniedResultHandler>();
    builder.Services.AddAuthorizationBuilder()
        .SetDefaultPolicy(viewers)
        .SetFallbackPolicy(viewers)
        .AddPolicy(ControlPlanePolicies.Hub, p => p
            .AddAuthenticationSchemes(HubTokenAuthenticationHandler.SchemeName, browserScheme)
            .RequireAuthenticatedUser()
            .AddRequirements(new ViewerRequirement()))
        .AddPolicy(ControlPlanePolicies.SignedIn, p => p
            .AddAuthenticationSchemes(browserScheme)
            .RequireAuthenticatedUser());
}

/// <summary>Refuses to start with access rules that would let the wrong people in or let no request ever run.</summary>
internal sealed class AccessRulesValidator : IValidateOptions<ControlPlaneOptions>
{
    public ValidateOptionsResult Validate(string? name, ControlPlaneOptions options)
        => options.Validate().ToList() is { Count: > 0 } problems
            ? ValidateOptionsResult.Fail(problems)
            : ValidateOptionsResult.Success;
}
