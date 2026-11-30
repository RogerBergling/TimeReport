using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TimeReport.Web.Auth;
using TimeReport.Web.Configuration;
using TimeReport.Web.Demo;
using TimeReport.Web.Localization;
using TimeReport.Web.ViewModels;

namespace TimeReport.Web.Pages.Account;

[Authorize]
public sealed class PasskeysModel : AppPageModel
{
    private readonly AuthService _auth;
    private readonly AuthDatabase _database;
    private readonly PasskeyService _passkeys;
    private readonly WebOptions _options;
    private readonly DemoInfo _demo;

    public PasskeysModel(
        AuthService auth,
        AuthDatabase database,
        PasskeyService passkeys,
        WebOptions options,
        DemoInfo demo)
    {
        _auth = auth;
        _database = database;
        _passkeys = passkeys;
        _options = options;
        _demo = demo;
    }

    [BindProperty]
    public string? Label { get; set; }

    [BindProperty]
    public string? CurrentPassword { get; set; }

    public IReadOnlyList<PasskeyCredential> Passkeys { get; private set; } = [];

    public bool Enabled => _passkeys.IsEnabled;

    public bool CurrentOriginAllowed => _passkeys.IsCurrentOriginAllowed(HttpContext);

    public bool IsDemoGuest => _demo.Enabled && _demo.IsGuest(CurrentUser);

    public string CurrentDomain => HttpContext.Request.Host.Host;

    public int MaximumPasskeys => _options.PasskeyMaxPerUser;

    public void OnGet()
    {
        Passkeys = _database.ListPasskeys(CurrentUser.Id);
    }

    public IActionResult OnPost()
    {
        ErrorMessage = WebText.T("JavaScript is required to add a passkey.");
        Passkeys = _database.ListPasskeys(CurrentUser.Id);
        return Page();
    }

    public IActionResult OnPostDelete(long id, string? currentPassword)
    {
        if (!_auth.VerifyCurrentPassword(CurrentUser, currentPassword, "passkey-delete", ClientIp))
        {
            ErrorMessage = WebText.T("The current password is not correct.");
            return RedirectToPage();
        }

        try
        {
            _auth.DeletePasskey(CurrentUser, id, ClientIp);
            SetStatus(WebText.T("The passkey was removed."));
        }
        catch (AuthException exception)
        {
            ErrorMessage = exception.Message;
        }

        return RedirectToPage();
    }
}
