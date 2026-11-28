using System.Security.Claims;
using Old8Lang.PackageManager.Server.Configuration;
using Old8Lang.PackageManager.Server.Services;

namespace Old8Lang.PackageManager.Server.Middleware;

/// <summary>
/// API 密钥认证中间件
/// </summary>
public class ApiKeyAuthenticationMiddleware(RequestDelegate next, ApiOptions apiOptions)
{
    public async Task InvokeAsync(HttpContext context, IApiKeyService apiKeyService)
    {
        // 无论 RequireApiKey 是否开启，只要请求携带了 API Key，就尝试验证并建立用户身份，
        // 让后续的 [Authorize(Policy = "CanUpload")] 能识别 API Key 权限。
        var apiKey = GetApiKeyFromRequest(context);
        if (!string.IsNullOrEmpty(apiKey))
        {
            var keyEntity = await apiKeyService.ValidateApiKeyAsync(apiKey);
            if (keyEntity == null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new
                {
                    success = false,
                    message = "无效的 API 密钥",
                    errorCode = "INVALID_API_KEY",
                    timestamp = DateTime.UtcNow
                });
                return;
            }

            if (apiOptions.RequireApiKey && !HasRequiredPermission(context, keyEntity.Scopes))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    success = false,
                    message = "权限不足",
                    errorCode = "INSUFFICIENT_PERMISSIONS",
                    timestamp = DateTime.UtcNow
                });
                return;
            }

            context.Items["ApiKey"] = keyEntity;
            context.User = CreateClaimsPrincipal(keyEntity);
            await next(context);
            return;
        }

        // 如果不强制要求 API 密钥验证，直接继续
        if (!apiOptions.RequireApiKey)
        {
            await next(context);
            return;
        }

        // 跳过不需要认证的路径
        var path = context.Request.Path.Value?.ToLowerInvariant();
        var skipAuthPaths = new[] { "/health", "/swagger", "/v3/index.json", "/api/v1/apikeys/validate" };

        if (skipAuthPaths.Any(p => path?.Contains(p) == true))
        {
            await next(context);
            return;
        }

        // GET 请求允许匿名读取
        if (context.Request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new
        {
            success = false,
            message = "需要 API 密钥",
            errorCode = "API_KEY_REQUIRED",
            timestamp = DateTime.UtcNow
        });
    }

    private static ClaimsPrincipal CreateClaimsPrincipal(Models.ApiKeyEntity keyEntity)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, keyEntity.Name),
            new("auth_type", "api_key"),
            new("api_key_id", keyEntity.Id.ToString())
        };

        var scopes = keyEntity.Scopes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var scope in scopes)
        {
            claims.Add(new Claim("scope", scope));
            if (scope.Equals("admin:all", StringComparison.OrdinalIgnoreCase))
            {
                claims.Add(new Claim(ClaimTypes.Role, "Admin"));
            }
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey"));
    }

    private static string? GetApiKeyFromRequest(HttpContext context)
    {
        var authHeader = context.Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrEmpty(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return authHeader["Bearer ".Length..].Trim();
        }

        if (context.Request.Query.TryGetValue("api_key", out var apiKey))
        {
            return apiKey.FirstOrDefault();
        }

        if (context.Request.Headers.TryGetValue("X-API-Key", out var headerKey))
        {
            return headerKey.FirstOrDefault();
        }

        return null;
    }

    private static bool HasRequiredPermission(HttpContext context, string scopes)
    {
        var requiredScope = GetRequiredScope(context);
        if (string.IsNullOrEmpty(requiredScope))
        {
            return true;
        }

        var availableScopes = scopes.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return availableScopes.Contains("admin:all") || availableScopes.Contains(requiredScope);
    }

    private static string? GetRequiredScope(HttpContext context)
    {
        var path = context.Request.Path.Value?.ToLowerInvariant();
        var method = context.Request.Method.ToUpperInvariant();

        return path switch
        {
            var p when p?.Contains("/v3/package") == true && method != "GET" => "package:write",
            var p when p?.Contains("/api/v1/apikeys") == true && method != "GET" => "admin:all",
            _ => "package:read"
        };
    }
}
