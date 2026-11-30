using Fido2NetLib;
using Microsoft.AspNetCore.Antiforgery;
using TimeReport.Web.Configuration;
using TimeReport.Web.Demo;
using TimeReport.Web.Localization;
using TimeReport.Web.Security;
using TimeReport.Web.Services;

namespace TimeReport.Web.Auth;

public sealed record PasskeyLoginOptionsRequest(string? Username, string? ReturnUrl);

public sealed record PasskeyRegisterOptionsRequest(string? Label, string? CurrentPassword);

public static class PasskeyEndpoints
{
    public static void MapPasskeyEndpoints(this WebApplication app)
    {
        app.MapPost("/login/passkey/options", CreateLoginOptionsAsync)
            .AllowAnonymous();
        app.MapPost("/login/passkey/complete", CompleteLoginAsync)
            .AllowAnonymous();
        app.MapPost("/account/passkeys/options", CreateRegistrationOptionsAsync)
            .AllowAnonymous();
        app.MapPost("/account/passkeys/complete", CompleteRegistrationAsync)
            .AllowAnonymous();
    }

    private static async Task<IResult> CreateLoginOptionsAsync(
        PasskeyLoginOptionsRequest request,
        HttpContext context,
        PasskeyService passkeys,
        AuthService auth,
        WebOptions options,
        LoginThrottle throttle,
        IAntiforgery antiforgery)
    {
        if (!await ValidateAntiforgeryAsync(context, antiforgery))
        {
            return Results.BadRequest(new { error = WebText.T("The request could not be verified.") });
        }

        var ip = ClientIp(context);
        var window = TimeSpan.FromMinutes(options.LoginWindowMinutes);
        if (throttle.IsBlocked($"passkey-ip:{ip}", options.MaxLoginAttemptsPerIp, window) ||
            throttle.IsBlocked($"passkey-options-ip:{ip}", 60, window))
        {
            return Results.Json(
                new { error = WebText.T("Too many passkey attempts. Wait a few minutes and try again.") },
                statusCode: StatusCodes.Status429TooManyRequests);
        }
        throttle.RecordFailure($"passkey-options-ip:{ip}", window);

        var username = request.Username?.Trim();
        AuthUser? user = null;
        if (username is { Length: > 64 })
        {
            throttle.RecordFailure($"passkey-ip:{ip}", window);
            return Results.BadRequest(new
            {
                error = WebText.T("No passkey is registered for this account on this domain."),
            });
        }

        if (!string.IsNullOrEmpty(username))
        {
            user = auth.GetUserByUsername(username);
            if (user is null || user.Disabled)
            {
                throttle.RecordFailure($"passkey-ip:{ip}", window);
                return Results.BadRequest(new
                {
                    error = WebText.T("No passkey is registered for this account on this domain."),
                });
            }
        }

        try
        {
            var assertionOptions = await passkeys.CreateAssertionOptionsAsync(
                context,
                user,
                request.ReturnUrl);
            return Results.Content(assertionOptions.ToJson(), "application/json");
        }
        catch (PasskeyException exception)
        {
            throttle.RecordFailure($"passkey-ip:{ip}", window);
            return Results.BadRequest(new { error = exception.Message });
        }
    }

    private static async Task<IResult> CompleteLoginAsync(
        AuthenticatorAssertionRawResponse response,
        HttpContext context,
        PasskeyService passkeys,
        AuthService auth,
        AuthCookieService cookies,
        WebOptions options,
        LoginThrottle throttle,
        IAntiforgery antiforgery)
    {
        if (!await ValidateAntiforgeryAsync(context, antiforgery))
        {
            return Results.BadRequest(new { error = WebText.T("The request could not be verified.") });
        }

        var ip = ClientIp(context);
        var window = TimeSpan.FromMinutes(options.LoginWindowMinutes);
        if (throttle.IsBlocked($"passkey-ip:{ip}", options.MaxLoginAttemptsPerIp, window))
        {
            return Results.Json(
                new { error = WebText.T("Too many passkey attempts. Wait a few minutes and try again.") },
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        PasskeyLoginResult result;
        try
        {
            result = await passkeys.CompleteAssertionAsync(context, response);
        }
        catch (PasskeyException exception)
        {
            throttle.RecordFailure($"passkey-ip:{ip}", window);
            auth.Audit(null, "login.passkey_failed", exception.Message, ip);
            return Results.Json(
                new { error = WebText.T("Passkey sign-in failed. Try again.") },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        throttle.Reset($"passkey-ip:{ip}");
        throttle.Reset($"passkey-options-ip:{ip}");
        if (options.PasskeyRequireTotp && result.User.TotpConfirmed)
        {
            var token = auth.CreatePendingMfa(result.User);
            cookies.SetMfaCookie(context, token);
            var mfaRedirect = string.IsNullOrEmpty(result.ReturnUrl)
                ? "/login/mfa"
                : "/login/mfa?returnUrl=" + Uri.EscapeDataString(result.ReturnUrl);
            return Results.Json(new { redirect = mfaRedirect });
        }

        cookies.DeleteMfaCookie(context);
        await cookies.SignInAsync(context, result.User);
        auth.Audit(
            result.User.Username,
            "login.passkey_ok",
            $"{result.Credential.Label} ({result.Credential.RpId})",
            ip);
        return Results.Json(new { redirect = result.ReturnUrl ?? "/" });
    }

    private static async Task<IResult> CreateRegistrationOptionsAsync(
        PasskeyRegisterOptionsRequest request,
        HttpContext context,
        PasskeyService passkeys,
        AuthService auth,
        DemoInfo demo,
        IAntiforgery antiforgery)
    {
        if (!await ValidateAntiforgeryAsync(context, antiforgery))
        {
            return Results.BadRequest(new { error = WebText.T("The request could not be verified.") });
        }

        var user = context.GetAuthUser();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (demo.Enabled && demo.IsGuest(user))
        {
            return Results.BadRequest(new
            {
                error = WebText.T("The demo guest has fixed credentials."),
            });
        }

        if (!auth.VerifyCurrentPassword(
                user,
                request.CurrentPassword,
                "passkey-register",
                ClientIp(context)))
        {
            return Results.BadRequest(new
            {
                error = WebText.T("The current password is not correct."),
            });
        }

        try
        {
            var createOptions = await passkeys.CreateRegistrationOptionsAsync(
                context,
                user,
                request.Label);
            return Results.Content(createOptions.ToJson(), "application/json");
        }
        catch (PasskeyException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
    }

    private static async Task<IResult> CompleteRegistrationAsync(
        AuthenticatorAttestationRawResponse response,
        HttpContext context,
        PasskeyService passkeys,
        AuthService auth,
        DemoInfo demo,
        IAntiforgery antiforgery)
    {
        if (!await ValidateAntiforgeryAsync(context, antiforgery))
        {
            return Results.BadRequest(new { error = WebText.T("The request could not be verified.") });
        }

        var user = context.GetAuthUser();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (demo.Enabled && demo.IsGuest(user))
        {
            return Results.BadRequest(new
            {
                error = WebText.T("The demo guest has fixed credentials."),
            });
        }

        try
        {
            var credential = await passkeys.CompleteRegistrationAsync(context, user, response);
            auth.Audit(
                user.Username,
                "passkey.registered",
                $"{credential.Label} ({credential.RpId})",
                ClientIp(context));
            return Results.Json(new { ok = true });
        }
        catch (PasskeyException exception)
        {
            auth.Audit(
                user.Username,
                "passkey.registration_failed",
                exception.Message,
                ClientIp(context));
            return Results.BadRequest(new { error = exception.Message });
        }
    }

    private static async Task<bool> ValidateAntiforgeryAsync(
        HttpContext context,
        IAntiforgery antiforgery)
    {
        try
        {
            await antiforgery.ValidateRequestAsync(context);
            return true;
        }
        catch (AntiforgeryValidationException)
        {
            return false;
        }
    }

    private static string ClientIp(HttpContext context) =>
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
