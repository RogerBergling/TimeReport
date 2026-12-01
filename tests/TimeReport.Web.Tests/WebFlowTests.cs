using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TimeReport.Web.Demo;

namespace TimeReport.Web.Tests;

public sealed partial class WebFlowTests
{
    private const string AdminPassword = "correct-horse-battery-staple";
    private const string UserPassword = "user-correct-horse-battery";

    [Fact]
    public async Task HealthAndSecurityHeadersArePresent()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClientWithoutRedirects();

        var response = await client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Content-Security-Policy", out var csp));
        Assert.Contains("default-src 'self'", string.Join(" ", csp));
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
    }

    [Fact]
    public async Task ExternalHttpsSchemeAllowsSecureAntiforgeryBehindTlsProxy()
    {
        using var factory = new TestWebApplicationFactory(
            environmentOverrides: new Dictionary<string, string>
            {
                ["TIMEREPORT_COOKIE_SECURE"] = "true",
                ["TIMEREPORT_EXTERNAL_SCHEME"] = "https",
            });
        using var client = factory.CreateClientWithoutRedirects();

        var response = await client.GetAsync("/setup");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.Contains("Strict-Transport-Security"));
        Assert.Contains(
            response.Headers.GetValues("Set-Cookie"),
            cookie => cookie.Contains("secure", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            "__RequestVerificationToken",
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PasskeysCanBeConfiguredListedAndUsedForLoginOptions()
    {
        using var factory = new TestWebApplicationFactory(
            environmentOverrides: new Dictionary<string, string>
            {
                ["TIMEREPORT_WEBAUTHN_ORIGINS"] = "http://localhost",
            });
        using var client = factory.CreateClientWithoutRedirects();
        await CompleteSetupAsync(client);

        var passkeysPage = await client.GetStringAsync("/account/passkeys");
        Assert.Contains("Add a passkey", passkeysPage);
        Assert.Contains("localhost", passkeysPage);

        var registrationResponse = await PostJsonAsync(
            client,
            "/account/passkeys/options",
            TestHtml.AntiforgeryToken(passkeysPage),
            """{"label":"Test key","currentPassword":"correct-horse-battery-staple"}""");
        Assert.Equal(HttpStatusCode.OK, registrationResponse.StatusCode);
        var registrationJson = await registrationResponse.Content.ReadAsStringAsync();
        Assert.Contains("\"challenge\"", registrationJson);
        Assert.Contains("\"rp\"", registrationJson);

        var bogusCompletion = await PostJsonAsync(
            client,
            "/account/passkeys/complete",
            TestHtml.AntiforgeryToken(passkeysPage),
            """
            {
              "id": "AQIDBA",
              "rawId": "AQIDBA",
              "type": "public-key",
              "response": {
                "clientDataJSON": "AQID",
                "attestationObject": "AQID",
                "transports": []
              }
            }
            """);
        Assert.Equal(HttpStatusCode.BadRequest, bogusCompletion.StatusCode);
        var bogusError = await bogusCompletion.Content.ReadAsStringAsync();
        Assert.Contains("could not be verified", bogusError, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expired", bogusError, StringComparison.OrdinalIgnoreCase);

        var database = factory.Services.GetRequiredService<TimeReport.Web.Auth.AuthDatabase>();
        var user = database.GetUserByUsername("admin")
            ?? throw new InvalidOperationException("The test administrator was not found.");
        database.AddPasskey(new TimeReport.Web.Auth.PasskeyCredential(
            0,
            user.Id,
            [1, 2, 3, 4],
            [9, 9, 9],
            "localhost",
            0,
            "Internal",
            Guid.NewGuid(),
            "Test key",
            false,
            false,
            DateTimeOffset.UtcNow.AddMinutes(-1),
            null));

        var updatedPasskeysPage = await client.GetStringAsync("/account/passkeys");
        Assert.Contains("Test key", updatedPasskeysPage);
        Assert.Contains("localhost", updatedPasskeysPage);

        using var anonymous = factory.CreateClientWithoutRedirects();
        var loginPage = await anonymous.GetStringAsync("/login");
        Assert.Contains("Sign in with a passkey", loginPage);
        var loginResponse = await PostJsonAsync(
            anonymous,
            "/login/passkey/options",
            TestHtml.AntiforgeryToken(loginPage),
            """{"username":"admin","returnUrl":"/projects"}""");
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        var loginJson = await loginResponse.Content.ReadAsStringAsync();
        Assert.Contains("\"allowCredentials\"", loginJson);
        Assert.Contains("AQIDBA", loginJson);
        Assert.Contains("\"rpId\":\"localhost\"", loginJson);

        var bogusLogin = await PostJsonAsync(
            anonymous,
            "/login/passkey/complete",
            TestHtml.AntiforgeryToken(loginPage),
            """
            {
              "id": "AQIDBA",
              "rawId": "AQIDBA",
              "type": "public-key",
              "response": {
                "clientDataJSON": "AQID",
                "authenticatorData": "AQID",
                "signature": "AQID"
              }
            }
            """);
        Assert.Equal(HttpStatusCode.Unauthorized, bogusLogin.StatusCode);
    }

    [Fact]
    public async Task PasskeysAreHiddenWhenNotConfigured()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClientWithoutRedirects();
        await CompleteSetupAsync(client);

        using var anonymous = factory.CreateClientWithoutRedirects();
        var loginPage = await anonymous.GetStringAsync("/login");
        Assert.DoesNotContain("Sign in with a passkey", loginPage);
    }

    [Fact]
    public async Task DemoModeSeedsGuestDataShowsTotpAndProtectsGuestCredentials()
    {
        using var factory = new TestWebApplicationFactory(demoMode: true);
        using var client = factory.CreateClientWithoutRedirects();

        var loginPage = await client.GetStringAsync("/login");
        Assert.Contains("Guest access", loginPage);
        Assert.Contains(DemoInfo.GuestUsernameValue, loginPage);
        Assert.Contains(DemoInfo.GuestTotpSecret, loginPage);
        Assert.Contains(DemoInfo.GuestRecoveryCodeValue, loginPage);
        Assert.Contains("data-demo-otp", loginPage);

        var otp = await client.GetAsync("/demo/otp");
        Assert.Equal(HttpStatusCode.OK, otp.StatusCode);
        Assert.Contains("\"code\"", await otp.Content.ReadAsStringAsync());

        var login = await PostFormAsync(
            client,
            "/login",
            TestHtml.AntiforgeryToken(loginPage),
            new()
            {
                ["Username"] = DemoInfo.GuestUsernameValue,
                ["Password"] = DemoInfo.GuestPasswordValue,
            });
        AssertRedirect(login, "/login/mfa");

        var mfaPage = await client.GetStringAsync("/login/mfa");
        Assert.Contains("Guest access", mfaPage);
        var mfa = await PostFormAsync(
            client,
            "/login/mfa",
            TestHtml.AntiforgeryToken(mfaPage),
            new() { ["Code"] = TotpTestHelper.Code(DemoInfo.GuestTotpSecret) });
        AssertRedirect(mfa, "/");

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
        var projects = await client.GetStringAsync("/projects");
        Assert.Contains("Customer Portal", projects);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin/users")).StatusCode);

        var passwordPage = await client.GetStringAsync("/account/password");
        Assert.Contains("Demo guest credentials are fixed", passwordPage);
        var blocked = await PostFormAsync(
            client,
            "/account/password",
            TestHtml.AntiforgeryToken(passwordPage),
            new()
            {
                ["CurrentPassword"] = DemoInfo.GuestPasswordValue,
                ["NewPassword"] = "new-demo-password-123",
                ["ConfirmPassword"] = "new-demo-password-123",
            });
        Assert.Equal(HttpStatusCode.OK, blocked.StatusCode);
        Assert.Contains("fixed credentials", await blocked.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task StateChangingPostWithoutAntiforgeryTokenIsRejected()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClientWithoutRedirects();

        var response = await client.PostAsync(
            "/setup",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["SetupToken"] = TestWebApplicationFactory.SetupToken,
                ["Username"] = "admin",
                ["Password"] = AdminPassword,
                ["ConfirmPassword"] = AdminPassword,
            }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task FirstRunSetupTotpRecoveryAndTimesheetFlow()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClientWithoutRedirects();

        var setupPage = await client.GetStringAsync("/setup");
        Assert.Contains("Create the first administrator", setupPage);

        var wrong = await PostFormAsync(
            client,
            "/setup",
            TestHtml.AntiforgeryToken(setupPage),
            new()
            {
                ["SetupToken"] = "wrong-token-1234567890",
                ["Username"] = "admin",
                ["DisplayName"] = "Admin",
                ["Password"] = AdminPassword,
                ["ConfirmPassword"] = AdminPassword,
            });
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);

        var (secret, recoveryCodes) = await CompleteSetupAsync(client);
        Assert.Equal(10, recoveryCodes.Count);
        Assert.Equal(32, secret.Length);

        var home = await client.GetStringAsync("/");
        Assert.Contains("Your week", home);

        var entryDate = DateOnly.FromDateTime(DateTime.UtcNow);
        var entryDateText = entryDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        await CreateProjectAsync(client, "Test project");
        await CreateEntryAsync(client, entryDateText);
        home = await client.GetStringAsync($"/?week={entryDateText}");
        Assert.Contains("Test project", home);

        var totals = await client.GetStringAsync($"/totals?period=week&anchor={entryDateText}");
        Assert.Contains("Worked", totals);

        var exportStart = entryDate.AddDays(-10).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var exportEnd = entryDate.AddDays(10).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var export = await client.GetAsync($"/export/download?start={exportStart}&end={exportEnd}");
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.Equal(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            export.Content.Headers.ContentType?.MediaType);
        var bytes = await export.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 1000);
        Assert.Equal((byte)'P', bytes[0]);
        Assert.Equal((byte)'K', bytes[1]);
    }

    [Fact]
    public async Task PasswordLoginRequiresTotpAndSupportsRecoveryCodes()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClientWithoutRedirects();
        var (secret, recoveryCodes) = await CompleteSetupAsync(client);

        await LogoutAsync(client);

        var loginPage = await client.GetStringAsync("/login");
        var login = await PostFormAsync(
            client,
            "/login",
            TestHtml.AntiforgeryToken(loginPage),
            new()
            {
                ["Username"] = "admin",
                ["Password"] = AdminPassword,
            });
        AssertRedirect(login, "/login/mfa");

        var mfaPage = await client.GetStringAsync("/login/mfa");
        var wrongMfa = await PostFormAsync(
            client,
            "/login/mfa",
            TestHtml.AntiforgeryToken(mfaPage),
            new() { ["Code"] = "000000" });
        Assert.Equal(HttpStatusCode.OK, wrongMfa.StatusCode);

        mfaPage = await client.GetStringAsync("/login/mfa");
        var correctMfa = await PostFormAsync(
            client,
            "/login/mfa",
            TestHtml.AntiforgeryToken(mfaPage),
            // The setup flow consumed the current TOTP step. Use the next
            // step so the replay protection is exercised without waiting 30s.
            new() { ["Code"] = TotpTestHelper.Code(secret, DateTimeOffset.UtcNow.AddSeconds(30)) });
        AssertRedirect(correctMfa, "/");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);

        await LogoutAsync(client);
        loginPage = await client.GetStringAsync("/login");
        await PostFormAsync(
            client,
            "/login",
            TestHtml.AntiforgeryToken(loginPage),
            new()
            {
                ["Username"] = "admin",
                ["Password"] = AdminPassword,
            });
        var recoveryPage = await client.GetStringAsync("/login/recovery");
        var recovery = await PostFormAsync(
            client,
            "/login/recovery",
            TestHtml.AntiforgeryToken(recoveryPage),
            new() { ["Code"] = recoveryCodes[0] });
        AssertRedirect(recovery, "/");
    }

    [Fact]
    public async Task SwedishUiSwitchPersistsAndKeepsMondayFirst24HourWeeks()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClientWithoutRedirects();

        var switchResponse = await client.GetAsync("/language?code=sv&returnUrl=%2Flogin");
        AssertRedirect(switchResponse, "/login");

        var setupPage = await client.GetStringAsync("/setup");
        var setupHtml = System.Net.WebUtility.HtmlDecode(setupPage);
        Assert.Contains("lang=\"sv\"", setupHtml);
        Assert.Contains("Skapa den första administratören", setupHtml);
        Assert.Contains("Installationstoken", setupHtml);

        await CompleteSetupAsync(client);

        var home = System.Net.WebUtility.HtmlDecode(
            await client.GetStringAsync("/?week=2024-01-03"));
        Assert.Contains("lang=\"sv\"", home);
        Assert.Contains("Din vecka", home);
        Assert.Contains("Veckan börjar på måndag", home);
        Assert.Contains("24-timmarsklocka", home);

        var monday = home.IndexOf("måndag 1 januari 2024", StringComparison.Ordinal);
        var sunday = home.IndexOf("söndag 7 januari 2024", StringComparison.Ordinal);
        Assert.True(monday >= 0, "The Monday of the selected week should be shown first.");
        Assert.True(sunday > monday, "The week should run Monday through Sunday.");

        await CreateProjectAsync(client, "Svenskt projekt");
        await CreateEntryAsync(client, "2024-01-03");
        home = System.Net.WebUtility.HtmlDecode(
            await client.GetStringAsync("/?week=2024-01-03"));
        Assert.Contains("Svenskt projekt", home);
        Assert.Contains("13:00", home);
        Assert.Contains("17:00", home);
        Assert.DoesNotContain("1:00 PM", home);

        var settings = System.Net.WebUtility.HtmlDecode(
            await client.GetStringAsync("/account/settings"));
        Assert.Contains("Språk", settings);
        var changeLanguage = await PostFormAsync(
            client,
            "/account/settings",
            TestHtml.AntiforgeryToken(settings),
            new()
            {
                ["DisplayName"] = "Admin",
                ["Language"] = "en",
                ["OvertimeDailyHours"] = "0",
                ["OvertimeWeeklyHours"] = "0",
                ["BackupRetentionCount"] = "20",
            });
        AssertRedirect(changeLanguage, "/account/settings");

        settings = await client.GetStringAsync("/account/settings");
        Assert.Contains("lang=\"en\"", settings);
        Assert.Contains("Language", settings);
        Assert.Contains("Save settings", settings);
    }

    [Fact]
    public async Task AnonymousLanguageFallsBackToAcceptLanguageHeader()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClientWithoutRedirects();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/setup");
        request.Headers.AcceptLanguage.ParseAdd("sv-SE,sv;q=0.9,en;q=0.5");
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var html = System.Net.WebUtility.HtmlDecode(
            await response.Content.ReadAsStringAsync());
        Assert.Contains("lang=\"sv\"", html);
        Assert.Contains("Skapa den första administratören", html);
    }

    [Fact]
    public async Task MultiuserDataIsIsolatedAndAdminPagesAreProtected()
    {
        using var factory = new TestWebApplicationFactory();
        using var admin = factory.CreateClientWithoutRedirects();
        await CompleteSetupAsync(admin);
        await CreateProjectAsync(admin, "Admin project");

        var usersPage = await admin.GetStringAsync("/admin/users");
        var create = await PostFormAsync(
            admin,
            "/admin/users?handler=Create",
            TestHtml.AntiforgeryToken(usersPage),
            new()
            {
                ["NewUsername"] = "alice",
                ["NewDisplayName"] = "Alice",
                ["NewPassword"] = string.Empty,
                ["NewIsAdmin"] = "false",
            });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var createHtml = await create.Content.ReadAsStringAsync();
        var temporaryPassword = TemporaryPasswordPattern().Match(createHtml).Groups[1].Value;
        Assert.False(string.IsNullOrWhiteSpace(temporaryPassword));

        using var alice = factory.CreateClientWithoutRedirects();
        var loginPage = await alice.GetStringAsync("/login");
        var login = await PostFormAsync(
            alice,
            "/login",
            TestHtml.AntiforgeryToken(loginPage),
            new()
            {
                ["Username"] = "alice",
                ["Password"] = temporaryPassword,
            });
        AssertRedirect(login, "/account/password");

        var passwordPage = await alice.GetStringAsync("/account/password");
        var password = await PostFormAsync(
            alice,
            "/account/password",
            TestHtml.AntiforgeryToken(passwordPage),
            new()
            {
                ["CurrentPassword"] = temporaryPassword,
                ["NewPassword"] = UserPassword,
                ["ConfirmPassword"] = UserPassword,
            });
        AssertRedirect(password, "/account/totp");

        var totpPage = await alice.GetStringAsync("/account/totp");
        var secret = TestHtml.TotpSecret(totpPage);
        var totp = await PostFormAsync(
            alice,
            "/account/totp",
            TestHtml.AntiforgeryToken(totpPage),
            new()
            {
                ["CurrentPassword"] = UserPassword,
                ["Code"] = TotpTestHelper.Code(secret),
            });
        AssertRedirect(totp, "/account/recovery-codes");

        var recoveryPage = await alice.GetStringAsync("/account/recovery-codes");
        var recovery = await PostFormAsync(
            alice,
            "/account/recovery-codes",
            TestHtml.AntiforgeryToken(recoveryPage),
            new() { ["CurrentPassword"] = UserPassword });
        Assert.Equal(HttpStatusCode.OK, recovery.StatusCode);

        var aliceEntryDate = DateOnly.FromDateTime(DateTime.UtcNow)
            .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        await CreateProjectAsync(alice, "Alice private");
        await CreateEntryAsync(alice, aliceEntryDate);

        var adminHome = await admin.GetStringAsync("/");
        var aliceHome = await alice.GetStringAsync($"/?week={aliceEntryDate}");
        Assert.DoesNotContain("Alice private", adminHome);
        Assert.DoesNotContain("Admin project", aliceHome);
        Assert.Contains("Alice private", aliceHome);

        var denied = await alice.GetAsync("/admin/users");
        AssertRedirect(denied, "/denied");
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/admin/users")).StatusCode);
    }

    [Fact]
    public async Task MfaFailuresBlockNewPasswordLoginsAcrossSessions()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClientWithoutRedirects();
        await CompleteSetupAsync(client);
        await LogoutAsync(client);

        for (var attempt = 0; attempt < 5; attempt += 1)
        {
            var loginPage = await client.GetStringAsync("/login");
            var login = await PostFormAsync(
                client,
                "/login",
                TestHtml.AntiforgeryToken(loginPage),
                new()
                {
                    ["Username"] = "admin",
                    ["Password"] = AdminPassword,
                });
            AssertRedirect(login, "/login/mfa");

            var mfaPage = await client.GetStringAsync("/login/mfa");
            var wrongMfa = await PostFormAsync(
                client,
                "/login/mfa",
                TestHtml.AntiforgeryToken(mfaPage),
                new() { ["Code"] = "not-a-code" });
            Assert.Equal(HttpStatusCode.OK, wrongMfa.StatusCode);
        }

        var blockedPage = await client.GetStringAsync("/login");
        var blocked = await PostFormAsync(
            client,
            "/login",
            TestHtml.AntiforgeryToken(blockedPage),
            new()
            {
                ["Username"] = "admin",
                ["Password"] = AdminPassword,
            });
        Assert.Equal(HttpStatusCode.OK, blocked.StatusCode);
        Assert.Contains(
            "Too many incorrect codes",
            await blocked.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task RecoveryAndIpFailuresUseThePersistentMfaThrottle()
    {
        using var factory = new TestWebApplicationFactory(
            environmentOverrides: new Dictionary<string, string>
            {
                ["TIMEREPORT_MAX_MFA_ATTEMPTS"] = "20",
                ["TIMEREPORT_MAX_LOGIN_ATTEMPTS_PER_IP"] = "3",
            });
        using var client = factory.CreateClientWithoutRedirects();
        await CompleteSetupAsync(client);

        using var scope = factory.Services.CreateScope();
        var auth = scope.ServiceProvider.GetRequiredService<TimeReport.Web.Auth.AuthService>();
        var user = auth.GetUserByUsername("admin")
            ?? throw new InvalidOperationException("The test administrator was not found.");

        for (var attempt = 0; attempt < 3; attempt += 1)
        {
            Assert.False(auth.VerifyRecoveryCode(user, "bad-code", "198.51.100.20"));
        }

        Assert.True(auth.IsMfaThrottled(user, "198.51.100.20"));
        Assert.False(auth.IsMfaThrottled(user, "198.51.100.21"));

        for (var attempt = 0; attempt < 20; attempt += 1)
        {
            Assert.False(auth.VerifyMfa(user, "not-a-code", "198.51.100.21"));
        }

        Assert.True(auth.IsMfaThrottled(user, "198.51.100.21"));
    }

    private static async Task<(string Secret, IReadOnlyList<string> RecoveryCodes)> CompleteSetupAsync(
        HttpClient client)
    {
        var setupPage = await client.GetStringAsync("/setup");
        var setup = await PostFormAsync(
            client,
            "/setup",
            TestHtml.AntiforgeryToken(setupPage),
            new()
            {
                ["SetupToken"] = "test-setup-token-1234567890",
                ["Username"] = "admin",
                ["DisplayName"] = "Admin",
                ["Password"] = AdminPassword,
                ["ConfirmPassword"] = AdminPassword,
            });
        AssertRedirect(setup, "/account/totp");

        var totpPage = await client.GetStringAsync("/account/totp");
        var secret = TestHtml.TotpSecret(totpPage);
        var totp = await PostFormAsync(
            client,
            "/account/totp",
            TestHtml.AntiforgeryToken(totpPage),
            new()
            {
                ["CurrentPassword"] = AdminPassword,
                ["Code"] = TotpTestHelper.Code(secret),
            });
        AssertRedirect(totp, "/account/recovery-codes");

        var recoveryPage = await client.GetStringAsync("/account/recovery-codes");
        var recovery = await PostFormAsync(
            client,
            "/account/recovery-codes",
            TestHtml.AntiforgeryToken(recoveryPage),
            new() { ["CurrentPassword"] = AdminPassword });
        Assert.Equal(HttpStatusCode.OK, recovery.StatusCode);
        var html = await recovery.Content.ReadAsStringAsync();
        var codes = RecoveryCodePattern().Matches(html)
            .Select(match => match.Groups[1].Value)
            .ToList();
        return (secret, codes);
    }

    private static async Task CreateProjectAsync(HttpClient client, string name)
    {
        var pageResponse = await client.GetAsync("/projects");
        var page = await pageResponse.Content.ReadAsStringAsync();
        Assert.True(pageResponse.IsSuccessStatusCode, page);
        var response = await PostFormAsync(
            client,
            "/projects?handler=Create",
            TestHtml.AntiforgeryToken(page),
            new() { ["name"] = name });
        AssertRedirect(response, "/projects");
    }

    private static async Task CreateEntryAsync(HttpClient client, string date)
    {
        var page = await client.GetStringAsync($"/entries/edit?date={date}");
        var typeId = Regex.Match(page, "<option value=\"(\\d+)\" data-category=\"work\"").Groups[1].Value;
        var projectId = Regex.Match(
            page,
            "<select[^>]*id=\"ProjectId\"[^>]*>.*?<option value=\"(\\d+)\"",
            RegexOptions.Singleline).Groups[1].Value;
        var timeZone = Regex.Match(
            page,
            "<select[^>]*id=\"TimeZoneId\"[^>]*>.*?<option value=\"([^\"]+)\"",
            RegexOptions.Singleline).Groups[1].Value;

        var response = await PostFormAsync(
            client,
            "/entries/edit",
            TestHtml.AntiforgeryToken(page),
            new()
            {
                ["Date"] = date,
                ["TypeId"] = typeId,
                ["ProjectId"] = projectId,
                ["AwayReason"] = string.Empty,
                ["Start"] = "13:00",
                ["End"] = "17:00",
                ["TimeZoneId"] = timeZone,
            });
        AssertRedirect(response, "/");
    }

    private static async Task LogoutAsync(HttpClient client)
    {
        var page = await client.GetStringAsync("/");
        var response = await PostFormAsync(
            client,
            "/logout",
            TestHtml.AntiforgeryToken(page),
            new());
        AssertRedirect(response, "/login");
    }

    private static async Task<HttpResponseMessage> PostFormAsync(
        HttpClient client,
        string url,
        string antiforgeryToken,
        Dictionary<string, string> values)
    {
        values["__RequestVerificationToken"] = antiforgeryToken;
        return await client.PostAsync(url, new FormUrlEncodedContent(values));
    }

    private static async Task<HttpResponseMessage> PostJsonAsync(
        HttpClient client,
        string url,
        string antiforgeryToken,
        string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-CSRF-TOKEN", antiforgeryToken);
        return await client.SendAsync(request);
    }

    private static void AssertRedirect(HttpResponseMessage response, string pathPrefix)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.NotNull(response.Headers.Location);
        var location = response.Headers.Location!;
        var path = location.IsAbsoluteUri ? location.AbsolutePath : location.ToString();
        Assert.StartsWith(pathPrefix, path);
    }

    [GeneratedRegex("id=\"temporary-password\">([^<]+)</span>")]
    private static partial Regex TemporaryPasswordPattern();

    [GeneratedRegex("class=\"recovery-code\">([^<]+)</span>")]
    private static partial Regex RecoveryCodePattern();
}
