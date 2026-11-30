using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.Extensions.Caching.Distributed;
using TimeReport.Web.Configuration;
using TimeReport.Web.Localization;
using TimeReport.Web.Security;

namespace TimeReport.Web.Auth;

public sealed class PasskeyException : Exception
{
    public PasskeyException(string message) : base(message)
    {
    }
}

public sealed record PasskeyLoginResult(
    AuthUser User,
    PasskeyCredential Credential,
    string? ReturnUrl);

public sealed partial class PasskeyService
{
    private const string ChallengeKindRegister = "register";
    private const string ChallengeKindLogin = "login";
    private const string ChallengeCachePrefix = "timereport-passkey-challenge:";
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TimestampDrift = TimeSpan.FromMinutes(5);

    private readonly AuthDatabase _database;
    private readonly WebOptions _options;
    private readonly IDistributedCache _cache;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PasskeyService> _logger;

    public PasskeyService(
        AuthDatabase database,
        WebOptions options,
        IDistributedCache cache,
        TimeProvider timeProvider,
        ILogger<PasskeyService> logger)
    {
        _database = database;
        _options = options;
        _cache = cache;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public bool IsEnabled => _options.PasskeysEnabled;

    public bool IsCurrentOriginAllowed(HttpContext context)
    {
        if (!_options.PasskeysEnabled)
        {
            return false;
        }

        try
        {
            GetRequestContext(context);
            return true;
        }
        catch (PasskeyException)
        {
            return false;
        }
        catch (Fido2ConfigurationException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public async Task<CredentialCreateOptions> CreateRegistrationOptionsAsync(
        HttpContext context,
        AuthUser user,
        string? label)
    {
        var request = GetRequestContext(context);
        if (_database.CountPasskeys(user.Id) >= _options.PasskeyMaxPerUser)
        {
            throw new PasskeyException(WebText.T(
                "This account already has the maximum number of passkeys."));
        }

        var existing = _database.ListPasskeys(user.Id, request.RpId);

        var cleanedLabel = CleanLabel(label);
        var options = request.Fido2.RequestNewCredential(new RequestNewCredentialParams
        {
            User = new Fido2User
            {
                Id = GetUserHandle(user),
                Name = user.Username,
                DisplayName = user.DisplayName,
            },
            ExcludeCredentials = existing.Select(ToDescriptor).ToList(),
            AuthenticatorSelection = new AuthenticatorSelection
            {
                ResidentKey = ResidentKeyRequirement.Required,
                UserVerification = UserVerificationRequirement.Required,
            },
            AttestationPreference = AttestationConveyancePreference.None,
            Extensions = new AuthenticationExtensionsClientInputs
            {
                CredProps = true,
            },
        });

        await StoreChallengeAsync(
            context,
            new ChallengePayload(
                ChallengeKindRegister,
                request.RpId,
                options.ToJson(),
                user.Id,
                user.SecurityStamp,
                cleanedLabel,
                null,
                _timeProvider.GetUtcNow().Add(ChallengeLifetime)));
        return options;
    }

    public async Task<PasskeyCredential> CompleteRegistrationAsync(
        HttpContext context,
        AuthUser user,
        AuthenticatorAttestationRawResponse response)
    {
        var request = GetRequestContext(context);
        var challenge = await LoadChallengeAsync(context, ChallengeKindRegister, request.RpId);
        if (challenge is null ||
            challenge.UserId != user.Id ||
            !string.Equals(challenge.SecurityStamp, user.SecurityStamp, StringComparison.Ordinal))
        {
            throw new PasskeyException(WebText.T(
                "The passkey setup expired. Start again."));
        }

        var options = CredentialCreateOptions.FromJson(challenge.OptionsJson);
        try
        {
            var result = await request.Fido2.MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = response,
                OriginalOptions = options,
                IsCredentialIdUniqueToUserCallback = (args, _) =>
                    Task.FromResult(_database.GetPasskeyByCredentialId(args.CredentialId) is null),
            });

            if (!result.User.Id.SequenceEqual(GetUserHandle(user)))
            {
                throw new PasskeyException(WebText.T("The passkey belongs to a different account."));
            }

            var now = _timeProvider.GetUtcNow();
            var credential = new PasskeyCredential(
                0,
                user.Id,
                result.Id,
                result.PublicKey,
                request.RpId,
                result.SignCount,
                string.Join(",", (result.Transports ?? []).Select(transport => transport.ToString())),
                result.AaGuid,
                challenge.Label ?? CleanLabel(null),
                result.IsBackupEligible,
                result.IsBackedUp,
                now,
                null);
            _database.AddPasskey(credential);
            return credential;
        }
        catch (Fido2VerificationException exception)
        {
            LogRegistrationFailure(_logger, user.Username, exception);
            throw new PasskeyException(WebText.T(
                "The passkey could not be verified. Try again."));
        }
        catch (AuthDatabaseException exception)
        {
            LogRegistrationFailure(_logger, user.Username, exception);
            throw new PasskeyException(WebText.T(
                "The passkey is already registered or could not be saved."));
        }
    }

    public async Task<AssertionOptions> CreateAssertionOptionsAsync(
        HttpContext context,
        AuthUser? user,
        string? returnUrl)
    {
        var request = GetRequestContext(context);
        IReadOnlyList<PublicKeyCredentialDescriptor> allowed;
        if (user is null)
        {
            allowed = [];
        }
        else
        {
            var existing = _database.ListPasskeys(user.Id, request.RpId);
            if (existing.Count == 0)
            {
                throw new PasskeyException(WebText.T(
                    "No passkey is registered for this account on this domain."));
            }

            allowed = existing.Select(ToDescriptor).ToList();
        }

        var options = request.Fido2.GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = allowed,
            UserVerification = UserVerificationRequirement.Required,
        });

        await StoreChallengeAsync(
            context,
            new ChallengePayload(
                ChallengeKindLogin,
                request.RpId,
                options.ToJson(),
                user?.Id,
                user?.SecurityStamp,
                null,
                SafeReturnUrl(returnUrl),
                _timeProvider.GetUtcNow().Add(ChallengeLifetime)));
        return options;
    }

    public async Task<PasskeyLoginResult> CompleteAssertionAsync(
        HttpContext context,
        AuthenticatorAssertionRawResponse response)
    {
        var request = GetRequestContext(context);
        var challenge = await LoadChallengeAsync(context, ChallengeKindLogin, request.RpId);
        if (challenge is null)
        {
            throw new PasskeyException(WebText.T(
                "The sign-in attempt expired. Try again."));
        }

        if (response.RawId is not { Length: > 0 })
        {
            throw new PasskeyException(WebText.T("The passkey response was invalid."));
        }

        var passkey = _database.GetPasskeyByCredentialId(response.RawId)
            ?? throw new PasskeyException(WebText.T("The passkey is not registered."));
        if (!string.Equals(passkey.RpId, request.RpId, StringComparison.OrdinalIgnoreCase))
        {
            throw new PasskeyException(WebText.T(
                "The passkey is registered for a different domain."));
        }

        if (challenge.UserId is not null &&
            !string.Equals(challenge.UserId, passkey.UserId, StringComparison.Ordinal))
        {
            throw new PasskeyException(WebText.T("The passkey belongs to a different account."));
        }

        var user = _database.GetUserById(passkey.UserId)
            ?? throw new PasskeyException(WebText.T("The account no longer exists."));
        if (user.Disabled)
        {
            throw new PasskeyException(WebText.T("This account is disabled."));
        }

        if (challenge.UserId is not null &&
            !string.Equals(challenge.SecurityStamp, user.SecurityStamp, StringComparison.Ordinal))
        {
            throw new PasskeyException(WebText.T(
                "The sign-in attempt expired. Try again."));
        }

        var expectedUserHandle = GetUserHandle(user);
        var options = AssertionOptions.FromJson(challenge.OptionsJson);
        try
        {
            var result = await request.Fido2.MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = response,
                OriginalOptions = options,
                StoredPublicKey = passkey.PublicKey,
                StoredSignatureCounter = passkey.SignCount,
                IsUserHandleOwnerOfCredentialIdCallback = (args, _) =>
                    Task.FromResult(
                        args.CredentialId.SequenceEqual(passkey.CredentialId) &&
                        (args.UserHandle is not { Length: > 0 } ||
                         args.UserHandle.SequenceEqual(expectedUserHandle))),
            });

            if (!result.CredentialId.SequenceEqual(passkey.CredentialId))
            {
                throw new PasskeyException(WebText.T("The passkey response was invalid."));
            }

            _database.UpdatePasskeyUsage(
                passkey.Id,
                result.SignCount,
                _timeProvider.GetUtcNow());
            return new PasskeyLoginResult(user, passkey, challenge.ReturnUrl);
        }
        catch (Fido2VerificationException exception)
        {
            LogAssertionFailure(_logger, passkey.UserId, exception);
            throw new PasskeyException(WebText.T(
                "The passkey could not be verified. Try again."));
        }
        catch (AuthDatabaseException exception)
        {
            LogAssertionFailure(_logger, passkey.UserId, exception);
            throw new PasskeyException(WebText.T(
                "The passkey could not be updated. Try again."));
        }
    }

    public PasskeyRequestContext GetRequestContext(HttpContext context)
    {
        if (!_options.PasskeysEnabled)
        {
            throw new PasskeyException(WebText.T("Passkeys are not configured."));
        }

        var allowedOrigins = _options.WebAuthnOrigins;
        var origin = GetRequestOrigin(context);
        if (origin is null ||
            !allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
        {
            // Some proxies rewrite the Origin header. The browser's real origin
            // is still verified against the configured list during the ceremony.
            var fallback = GetFallbackOrigin(context);
            if (fallback is not null &&
                allowedOrigins.Contains(fallback, StringComparer.OrdinalIgnoreCase))
            {
                origin = fallback;
            }
        }

        if (origin is null ||
            !allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
        {
            throw new PasskeyException(WebText.T(
                "This address is not allowed for passkey sign-in."));
        }

        var host = new Uri(origin).Host.ToLowerInvariant();
        var rpId = _options.WebAuthnRpId ?? host;
        if (!HostMatchesRpId(host, rpId))
        {
            throw new PasskeyException(WebText.T(
                "This address is not valid for the configured passkey domain."));
        }

        var origins = _options.WebAuthnOrigins
            .Where(item => HostMatchesRpId(new Uri(item).Host, rpId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fido2 = new Fido2(
            new Fido2Configuration
            {
                RPID = rpId,
                RPName = _options.WebAuthnRpName,
                Origins = origins,
                Timeout = 300_000,
                ChallengeSize = 32,
                TimestampDriftTolerance = (int)TimestampDrift.TotalMilliseconds,
            },
            null);
        return new PasskeyRequestContext(origin, rpId, fido2);
    }

    public static byte[] GetUserHandle(AuthUser user)
    {
        if (user.Id.Length == 32)
        {
            try
            {
                return Convert.FromHexString(user.Id);
            }
            catch (FormatException)
            {
            }
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(user.Id));
    }

    private async Task StoreChallengeAsync(HttpContext context, ChallengePayload payload)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        var options = new DistributedCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = ChallengeLifetime,
        };
        await _cache.SetStringAsync(
            ChallengeCachePrefix + HashToken(token),
            JsonSerializer.Serialize(payload),
            options);
        context.Response.Cookies.Append(
            WebCookieNames.Passkey(_options),
            token,
            ChallengeCookieOptions());
    }

    private async Task<ChallengePayload?> LoadChallengeAsync(
        HttpContext context,
        string expectedKind,
        string expectedRpId)
    {
        var cookieName = WebCookieNames.Passkey(_options);
        var token = context.Request.Cookies[cookieName];
        context.Response.Cookies.Delete(cookieName, ChallengeCookieOptions());
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var key = ChallengeCachePrefix + HashToken(token);
        var json = await _cache.GetStringAsync(key);
        await _cache.RemoveAsync(key);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        ChallengePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<ChallengePayload>(json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (payload is null ||
            payload.ExpiresAtUtc <= _timeProvider.GetUtcNow() ||
            !string.Equals(payload.Kind, expectedKind, StringComparison.Ordinal) ||
            !string.Equals(payload.RpId, expectedRpId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return payload;
    }

    private CookieOptions ChallengeCookieOptions() => new()
    {
        HttpOnly = true,
        Secure = _options.CookieSecure,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        MaxAge = ChallengeLifetime,
        IsEssential = true,
    };

    private static string CleanLabel(string? label)
    {
        var withoutControls = new string(
            (label ?? string.Empty).Where(character => !char.IsControl(character)).ToArray());
        var cleaned = string.Join(
            " ",
            withoutControls.Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries));
        if (cleaned.Length == 0)
        {
            return WebText.T("Passkey");
        }

        if (cleaned.Length > 60)
        {
            throw new PasskeyException(WebText.T(
                "Passkey names must be 60 characters or fewer."));
        }

        return cleaned;
    }

    private static PublicKeyCredentialDescriptor ToDescriptor(PasskeyCredential credential)
    {
        var transports = credential.Transports
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => Enum.TryParse<AuthenticatorTransport>(value, true, out var transport)
                ? transport
                : (AuthenticatorTransport?)null)
            .Where(transport => transport is not null)
            .Select(transport => transport!.Value)
            .ToArray();
        return new PublicKeyCredentialDescriptor(
            PublicKeyCredentialType.PublicKey,
            credential.CredentialId,
            transports);
    }

    private static string? GetRequestOrigin(HttpContext context)
    {
        var origin = NormalizeOrigin(context.Request.Headers.Origin.ToString());
        return origin ?? GetFallbackOrigin(context);
    }

    private static string? GetFallbackOrigin(HttpContext context) =>
        NormalizeOrigin($"{context.Request.Scheme}://{context.Request.Host}");

    private static string? NormalizeOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin) ||
            !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.AbsolutePath is not ("/" or "") ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static string? SafeReturnUrl(string? returnUrl) =>
        !string.IsNullOrWhiteSpace(returnUrl) &&
        returnUrl.Length <= 2048 &&
        returnUrl[0] == '/' &&
        (returnUrl.Length == 1 || returnUrl[1] != '/') &&
        !returnUrl.Contains('\\', StringComparison.Ordinal)
            ? returnUrl
            : null;

    private static bool HostMatchesRpId(string host, string rpId) =>
        host.Equals(rpId, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + rpId, StringComparison.OrdinalIgnoreCase);

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    [LoggerMessage(
        EventId = 20,
        Level = LogLevel.Warning,
        Message = "Passkey registration verification failed for {Username}.")]
    private static partial void LogRegistrationFailure(
        ILogger logger,
        string username,
        Exception exception);

    [LoggerMessage(
        EventId = 21,
        Level = LogLevel.Warning,
        Message = "Passkey assertion verification failed for user {UserId}.")]
    private static partial void LogAssertionFailure(
        ILogger logger,
        string userId,
        Exception exception);

    private sealed record ChallengePayload(
        string Kind,
        string RpId,
        string OptionsJson,
        string? UserId,
        string? SecurityStamp,
        string? Label,
        string? ReturnUrl,
        DateTimeOffset ExpiresAtUtc);
}

public sealed record PasskeyRequestContext(string Origin, string RpId, Fido2 Fido2);
