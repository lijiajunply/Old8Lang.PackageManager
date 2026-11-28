using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication.Cookies;
using Old8Lang.PackageManager.Server.Configuration;
using Old8Lang.PackageManager.Server.Data;
using Old8Lang.PackageManager.Server.Services;
using Old8Lang.PackageManager.Server.Extensions;
using Old8Lang.PackageManager.Server.Middleware;
using System.Globalization;
using DotNetEnv;
using Scalar.AspNetCore;

// Load .env file if it exists (development mode)
var envPath = Path.Combine(Directory.GetCurrentDirectory(), ".env");
if (File.Exists(envPath))
{
    Env.Load(envPath);
    Console.WriteLine($@"Loaded environment variables from {envPath}");
}

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddEnvironmentVariables();

// 配置选项
builder.Services.Configure<PackageStorageOptions>(builder.Configuration.GetSection("PackageStorage"));
builder.Services.Configure<ApiOptions>(builder.Configuration.GetSection("Api"));
builder.Services.Configure<SecurityOptions>(builder.Configuration.GetSection("Security"));
builder.Services.Configure<OidcConfiguration>(builder.Configuration.GetSection("Authentication:OIDC"));
builder.Services.Configure<AuthenticationConfiguration>(builder.Configuration.GetSection("Authentication"));

// 注册配置类为单例，供需要直接注入的服务使用
builder.Services.AddSingleton(sp =>
{
    var options = new PackageStorageOptions();
    builder.Configuration.GetSection("PackageStorage").Bind(options);
    return options;
});

builder.Services.AddSingleton(sp =>
{
    var options = new ApiOptions();
    builder.Configuration.GetSection("Api").Bind(options);
    return options;
});

builder.Services.AddSingleton(sp =>
{
    var options = new SecurityOptions();
    builder.Configuration.GetSection("Security").Bind(options);
    return options;
});

// 配置数据库
var dbProvider = builder.Configuration.GetValue<string>("DatabaseProvider") ?? "SQLite";
switch (dbProvider.ToUpperInvariant())
{
    case "POSTGRESQL":
        builder.Services.AddDbContext<PackageManagerDbContext>(options =>
            options.UseNpgsql(builder.Configuration.GetConnectionString("PostgresConnection")));
        break;
    case "SQLSERVER":
        builder.Services.AddDbContext<PackageManagerDbContext>(options =>
            options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")));
        break;
    default:
        builder.Services.AddDbContext<PackageManagerDbContext>(options =>
            options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection")));
        break;
}

// 添加用户服务
builder.Services.AddScoped<UserService>();
builder.Services.AddSingleton<OidcAuthenticationService>();

// 配置认证
var authBuilder = builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = "oidc-github"; // 默认使用 GitHub 登录
});

// 配置 OIDC 认证（需要在构建服务提供者之前完成）
var oidcConfig = builder.Configuration.GetSection("Authentication:OIDC").Get<OidcConfiguration>();
if (oidcConfig != null)
{
    var loggerFactory = LoggerFactory.Create(logging => logging.AddConsole());
    var logger = loggerFactory.CreateLogger<OidcAuthenticationService>();
    var oidcService = new OidcAuthenticationService(logger, null!, Microsoft.Extensions.Options.Options.Create(oidcConfig));
    oidcService.ConfigureOidcAuthentication(authBuilder);
}

// 配置授权策略
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("CanUpload", policy =>
    {
        policy.RequireAssertion(context =>
        {
            var apiOpts = builder.Configuration.GetSection("Api").Get<ApiOptions>() ?? new ApiOptions();
            var allowGuestUpload = builder.Configuration.GetValue<bool>("Authentication:AllowGuestUpload");

            if (context.User.Identity?.IsAuthenticated == true)
            {
                // API Key 认证必须具备 package:write 或 admin:all 权限
                if (context.User.HasClaim("auth_type", "api_key"))
                {
                    return context.User.HasClaim("scope", "package:write") ||
                           context.User.HasClaim("scope", "admin:all");
                }

                // 已通过 Cookie / OIDC 登录的用户
                return true;
            }

            // 未登录且未要求 API Key 时，若配置允许访客上传或关闭了强制认证则放行
            return !apiOpts.RequireApiKey && (!apiOpts.RequireAuthentication || allowGuestUpload);
        });
    });
});

// 添加存储服务（支持多种存储后端）
builder.Services.AddStorageServices(builder.Configuration);

// 添加服务
// 注意：可以选择使用 AbstractPackageStorageService 替代 PackageStorageService
// builder.Services.AddScoped<IPackageStorageService, Storage.AbstractPackageStorageService>();
builder.Services.AddScoped<IPackageStorageService, PackageStorageService>();
builder.Services.AddScoped<IPackageManagementService, PackageManagementService>();
builder.Services.AddScoped<IApiKeyService, ApiKeyService>();
builder.Services.AddScoped<IPackageSearchService, PackageSearchService>();
builder.Services.AddScoped<IPythonPackageParser, PythonPackageParser>();
builder.Services.AddScoped<IJavaScriptPackageParser, JavaScriptPackageParser>();
builder.Services.AddScoped<IPackageSignatureService, PackageSignatureService>();
builder.Services.AddScoped<IPackageIntegrityService, PackageIntegrityService>();
builder.Services.AddScoped<ICertificateStore, FileSystemCertificateStore>();
builder.Services.AddScoped<ICertificateManagementService, CertificateManagementService>();
builder.Services.AddScoped<IPackageQualityService, PackageQualityService>();
builder.Services.AddScoped<IPackageDependencyService, PackageDependencyService>();
builder.Services.AddScoped<UserService>();
builder.Services.AddScoped<ILocalizationService, LocalizationService>();
builder.Services.AddSingleton<OidcAuthenticationService>();

// 添加本地化支持
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    var supportedCultures = new[]
    {
        new CultureInfo("en"),
        new CultureInfo("zh-CN")
    };

    options.DefaultRequestCulture = new Microsoft.AspNetCore.Localization.RequestCulture("en");
    options.SupportedCultures = supportedCultures;
    options.SupportedUICultures = supportedCultures;
});

// 添加控制器
builder.Services.AddControllers();

// 添加 API 文档
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// 添加 CORS
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin()
            .AllowAnyMethod()
            .AllowAnyHeader();
    });
});

// 暂时移除速率限制功能
// builder.Services.AddRateLimiter(options =>
// {
//     options.AddPolicy("ApiPolicy", context =>
//         Microsoft.AspNetCore.RateLimiting.RateLimitPartition.GetSlidingWindowLimiter(
//             partitionKey: context.Connection.RemoteIpAddress?.ToString(),
//             factory: _ => new Microsoft.AspNetCore.RateLimiting.SlidingWindowRateLimiterOptions
//             {
//                 PermitLimit = 100,
//                 Window = TimeSpan.FromMinutes(1),
//                 SegmentsPerWindow = 6
//             }));
// });

var app = builder.Build();

// 确保数据库已创建
using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<PackageManagerDbContext>();
    if (context.Database.IsRelational())
    {
        await context.Database.MigrateAsync();
    }
    else
    {
        await context.Database.EnsureCreatedAsync();
    }
}

// 配置 HTTP 请求管道
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();

    // 添加 Scalar API 文档
    app.MapScalarApiReference();
}

app.UseHttpsRedirection();

app.UseCors();

// 启用语言中间件
app.UseLanguageMiddleware();

// 启用认证与授权（先 Cookie 认证，再 API Key 中间件，最后授权评估）
app.UseAuthentication();
app.UseMiddleware<ApiKeyAuthenticationMiddleware>();
app.UseAuthorization();

// app.UseRateLimiter();

// 启用中间件
app.Use(async (context, next) =>
{
    // 添加自定义响应头
    context.Response.Headers["X-Powered-By"] = "Old8Lang Package Manager";
    context.Response.Headers["X-API-Version"] = "3.0.0";

    await next();
});

// 配置路由
app.MapControllers();

// 健康检查
app.MapGet("/health", () => Results.Ok(new
{
    status = "healthy",
    timestamp = DateTime.UtcNow,
    version = "1.0.0"
})).WithName("HealthCheck");

app.Run();

/// <summary>
/// 供集成测试 WebApplicationFactory 引用
/// </summary>
public partial class Program;