using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TimeReport.Web.Auth;
using TimeReport.Web.Localization;
using TimeReport.Web.Security;
using TimeReport.Web.Services;
using TimeReport.Web.ViewModels;

namespace TimeReport.Web.Pages;

[AllowAnonymous]
public sealed class LoginModel : AppPageModel
{
    private readonly AuthService _auth;
    private readonly AuthCookieService _cookies;
    private readonly SetupTokenService _setup;
    private readonly PasskeyService _passkeys;

    public LoginModel(
        AuthService auth,
        AuthCookieService cookies,
        SetupTokenService setup,
        PasskeyService passkeys)
    {
        _auth = auth;
        _cookies = cookies;
        _setup = setup;
        _passkeys = passkeys;
    }

    public bool PasskeysEnabled => _passkeys.IsCurrentOriginAllowed(HttpContext);

    [BindProperty]
    public string? Username { get; set; }

    [BindProperty]
    public string? Password { get; set; }

    [BindProperty]
    public string? ReturnUrl { get; set; }

    public IActionResult OnGet(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            return Redirect(SafeReturnUrl(returnUrl) ?? "/");
        }

        if (_setup.IsSetupRequired())
        {
            return RedirectToPage("/Setup");
        }

        ReturnUrl = returnUrl;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (_setup.IsSetupRequired())
        {
            return RedirectToPage("/Setup");
        }

        var result = _auth.AuthenticatePassword(Username, Password, ClientIp);
        if (result.Status != PasswordLoginStatus.Success || result.User is null)
        {
            ErrorMessage = result.Status == PasswordLoginStatus.Throttled
                ? WebText.T("Too many sign-in attempts. Wait a few minutes and try again.")
                : WebText.T("Invalid username or password.");
            Password = null;
            return Page();
        }

        if (result.User.TotpConfirmed)
        {
            string token;
            try
            {
                token = _auth.CreatePendingMfa(result.User, ClientIp);
            }
            catch (AuthException)
            {
                ErrorMessage = WebText.T("Too many incorrect codes. Wait a few minutes and try again.");
                Password = null;
                return Page();
            }

            _cookies.SetMfaCookie(HttpContext, token);
            return RedirectToPage("/LoginMfa", new { returnUrl = SafeReturnUrl(ReturnUrl) });
        }

        await _cookies.SignInAsync(HttpContext, result.User);
        return RedirectToPage(
            result.User.MustChangePassword ? "/Account/Password" : "/Account/Totp",
            new { forced = 1 });
    }
}
