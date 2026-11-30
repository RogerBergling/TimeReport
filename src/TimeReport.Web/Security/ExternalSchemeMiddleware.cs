using TimeReport.Web.Configuration;

namespace TimeReport.Web.Security;

/// <summary>
/// Applies the externally visible request scheme for deployments where the
/// TLS-terminating proxy cannot send X-Forwarded-Proto. Without this, secure
/// cookies and antiforgery tokens fail because the app believes the request is
/// plain HTTP.
/// </summary>
public sealed class ExternalSchemeMiddleware
{
    private readonly RequestDelegate _next;
    private readonly string? _scheme;

    public ExternalSchemeMiddleware(RequestDelegate next, WebOptions options)
    {
        _next = next;
        _scheme = options.ExternalScheme;
    }

    public Task InvokeAsync(HttpContext context)
    {
        if (_scheme is not null)
        {
            context.Request.Scheme = _scheme;
        }

        return _next(context);
    }
}
