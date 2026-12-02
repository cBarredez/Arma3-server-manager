using Microsoft.AspNetCore.Cors.Infrastructure;

namespace Arma3Manager.Api.Security;

/// <summary>
/// Cross-origin access to the API. The bundled web frontend (nginx) serves the panel and proxies /api on the same
/// origin, so by default no other site may call the API with the admin's cookies. The previous default reflected
/// ANY origin with credentials whenever web.frontend_origin was empty.
/// </summary>
public static class CorsSetup
{
    public static void Apply(CorsPolicyBuilder policy, IReadOnlyList<string> allowedOrigins)
    {
        if (allowedOrigins.Count == 0)
        {
            policy.SetIsOriginAllowed(_ => false);
            return;
        }
        policy.WithOrigins([.. allowedOrigins]).AllowAnyHeader().AllowAnyMethod().AllowCredentials();
    }
}
