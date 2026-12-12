using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;

namespace Deployify.ControlPlane.Security;

/// <summary>
/// <c>POST /signout</c>: ends the control plane's session and the identity provider's. A POST with
/// an anti-forgery token, so another site can't sign people out with a link or an image.
/// </summary>
public static class SignOutEndpoint
{
    public const string Path = "/signout";

    public static async Task<IResult> HandleAsync(HttpContext http, IAntiforgery antiforgery)
    {
        if (!await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest("The sign-out form has expired. Reload the page and sign out again.");
        }

        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

        // Redirects to the identity provider's end-session endpoint, which returns to the start page.
        await http.SignOutAsync(OpenIdConnectDefaults.AuthenticationScheme, new AuthenticationProperties { RedirectUri = "/" });
        return Results.Empty;
    }
}
