using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Security;
using Deployify.MultiControlPlane.Applications;
using Deployify.MultiControlPlane.Components;
using Deployify.MultiControlPlane.Components.Shared;
using Deployify.MultiControlPlane.Hubs;
using Deployify.MultiControlPlane.Options;
using Deployify.MultiControlPlane.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<MultiControlPlaneOptions>()
    .Bind(builder.Configuration.GetSection(MultiControlPlaneOptions.Section))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<MultiControlPlaneOptions>, SettingsValidator>();

// A relative WorkingDirectory is relative to the app, not to wherever it was started from.
builder.Services.PostConfigure<MultiControlPlaneOptions>(o =>
{
    foreach (var app in o.Applications.Values.Where(a => !string.IsNullOrWhiteSpace(a.WorkingDirectory)))
    {
        app.WorkingDirectory = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, app.WorkingDirectory));
    }

    o.ApplicationsFile = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, o.ApplicationsFile));
});

var auth = builder.Configuration.GetSection(MultiControlPlaneOptions.Section).Get<MultiControlPlaneOptions>()?.Auth ?? new ControlPlaneAuthOptions();
AddAuthentication(builder, auth);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<HubTokenService>();
builder.Services.AddSingleton<ApplicationAudience>();
builder.Services.AddSingleton<ApplicationRegistry>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ApplicationRegistry>());

// The sign-in handlers shared with the single-application control plane read their settings from its options.
builder.Services.AddSingleton<IOptions<ControlPlaneOptions>>(sp => Options.Create(
    new ControlPlaneOptions { Auth = sp.GetRequiredService<IOptions<MultiControlPlaneOptions>>().Value.Auth }));

builder.Services.AddSignalR()
    .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddScoped<LiveConnection>();
builder.Services.AddCascadingAuthenticationState();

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
app.MapHub<MultiControlPlaneHub>(MultiControlPlaneHub.Path);
app.MapGet("/healthz", () => Results.Text("ok")).AllowAnonymous();
if (auth.Mode == AuthMode.OpenIdConnect)
{
    // Open to anyone signed in, so someone who may not see any application can sign in as someone else.
    app.MapPost(SignOutEndpoint.Path, SignOutEndpoint.HandleAsync).RequireAuthorization(MultiControlPlanePolicies.SignedIn);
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
                "MultiControlPlane:Auth:Mode is Development, which lets anyone in without signing in. " +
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
                "Set MultiControlPlane:Auth:Authority and MultiControlPlane:Auth:ClientId for OpenID Connect sign-in " +
                "(or MultiControlPlane:Auth:Mode to Development, in development only).");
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
                o.Cookie.Name = "deployify-multi-control-plane";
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
                                     "(MultiControlPlane:Auth:UserIdClaimType), so the user can't be identified.");
                        return Task.CompletedTask;
                    }

                    identity.AddClaim(new System.Security.Claims.Claim(Actor.IdClaimType, id));
                    return Task.CompletedTask;
                };
            });
    }

    authentication.AddScheme<AuthenticationSchemeOptions, HubTokenAuthenticationHandler>(HubTokenAuthenticationHandler.SchemeName, null);

    // Every page, and anything else without its own rule, is for people who may see an application.
    var viewers = new AuthorizationPolicyBuilder(browserScheme)
        .RequireAuthenticatedUser()
        .AddRequirements(new AnyApplicationRequirement())
        .Build();
    builder.Services.AddSingleton<IAuthorizationHandler, AnyApplicationHandler>();
    builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, NoApplicationsResultHandler>();
    builder.Services.AddAuthorizationBuilder()
        .SetDefaultPolicy(viewers)
        .SetFallbackPolicy(viewers)
        .AddPolicy(MultiControlPlanePolicies.Hub, p => p
            .AddAuthenticationSchemes(browserScheme, HubTokenAuthenticationHandler.SchemeName)
            .RequireAuthenticatedUser()
            .AddRequirements(new AnyApplicationRequirement()))
        .AddPolicy(MultiControlPlanePolicies.SignedIn, p => p
            .AddAuthenticationSchemes(browserScheme)
            .RequireAuthenticatedUser());
}

/// <summary>Refuses to start with settings that can't be right.</summary>
internal sealed class SettingsValidator : IValidateOptions<MultiControlPlaneOptions>
{
    public ValidateOptionsResult Validate(string? name, MultiControlPlaneOptions options)
        => options.Validate().ToList() is { Count: > 0 } problems
            ? ValidateOptionsResult.Fail(problems)
            : ValidateOptionsResult.Success;
}
