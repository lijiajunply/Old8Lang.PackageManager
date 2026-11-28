using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Old8Lang.PackageManager.Core.Interfaces;
using Old8Lang.PackageManager.Core.Services;
using Old8Lang.PackageManager.Server.Services;

namespace Old8Lang.PackageManager.Tests.IntegrationTests;

/// <summary>
/// Core 客户端与 PackageManager.Server 的完整 HTTP 端到端集成测试
/// </summary>
public class EndToEndPackageLifecycleTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _dbPath;
    private readonly string _storagePath;
    private readonly WebApplicationFactory<Program> _factory;

    public EndToEndPackageLifecycleTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"o8pm-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _dbPath = Path.Combine(_tempRoot, "test-packages.db");
        _storagePath = Path.Combine(_tempRoot, "storage");
        Directory.CreateDirectory(_storagePath);

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DatabaseProvider"] = "SQLite",
                    ["ConnectionStrings:DefaultConnection"] = $"Data Source={_dbPath}",
                    ["PackageStorage:StoragePath"] = _storagePath,
                    ["Storage:ProviderType"] = "FileSystem",
                    ["Storage:FileSystem:RootPath"] = _storagePath,
                    ["Api:BaseUrl"] = "http://localhost",
                    ["Api:RequireApiKey"] = "true",
                    ["Api:RequireAuthentication"] = "true",
                    ["Security:EnablePackageSigning"] = "false",
                    ["Redis:Enabled"] = "false"
                });
            });
        });
    }

    [Fact]
    public async Task FullLifecycle_PublishSearchResolveInstallUnpackAndDelete_ShouldSucceed()
    {
        // 1. 在服务端创建具有 package:write 权限的 API Key
        string apiKey;
        using (var scope = _factory.Services.CreateScope())
        {
            var apiKeyService = scope.ServiceProvider.GetRequiredService<IApiKeyService>();
            var created = await apiKeyService.CreateApiKeyAsync(
                "e2e-cli",
                "E2E test publish key",
                "package:read,package:write",
                DateTime.UtcNow.AddDays(1));
            apiKey = created.Key;
        }

        // 2. 准备三个测试包：math-core@1.0.0、math-core@1.2.0、math-ext@1.0.0（依赖 math-core@^1.0.0）
        var archiveService = new PackageArchiveService();
        var mathCore100 = await CreateTestPackageAsync(archiveService, "math-core", "1.0.0",
            "index.old8", "func double_val(x) { return x * 2 }");
        var mathCore120 = await CreateTestPackageAsync(archiveService, "math-core", "1.2.0",
            "index.old8", "func double_val(x) { return x * 2 }\nfunc triple_val(x) { return x * 3 }");
        var mathExt100 = await CreateTestPackageAsync(archiveService, "math-ext", "1.0.0",
            "src/index.old8", "import math-core\nfunc sextuple(x) { return triple_val(double_val(x)) }",
            dependencies: [("math-core", "^1.0.0")]);

        // 3. 验证无 API Key 上传会被拒绝（401）
        using var unauthClient = _factory.CreateClient();
        using var unauthSource = new RemotePackageSource(
            "TestServerUnauth",
            "http://localhost/v3",
            apiKey: null,
            timeout: 30,
            language: "old8lang",
            httpClient: unauthClient);

        (await unauthSource.TestConnectionAsync()).Should().BeTrue();
        var unauthPublish = await unauthSource.PublishPackageAsync(mathCore100);
        unauthPublish.Success.Should().BeFalse();
        unauthPublish.StatusCode.Should().Be(401);

        // 4. 携带 API Key 上传三个包
        using var authClient = _factory.CreateClient();
        using var remoteSource = new RemotePackageSource(
            "TestServer",
            "http://localhost/v3/",
            apiKey: apiKey,
            timeout: 30,
            language: "old8lang",
            httpClient: authClient);

        var pub1 = await remoteSource.PublishPackageAsync(mathCore100, new PackagePublishOptions { License = "MIT" });
        pub1.Success.Should().BeTrue(pub1.Message);
        pub1.PackageId.Should().Be("math-core");
        pub1.Version.Should().Be("1.0.0");

        var pub2 = await remoteSource.PublishPackageAsync(mathCore120, new PackagePublishOptions { License = "MIT" });
        pub2.Success.Should().BeTrue(pub2.Message);
        pub2.Version.Should().Be("1.2.0");

        var pub3 = await remoteSource.PublishPackageAsync(mathExt100, new PackagePublishOptions { License = "MIT" });
        pub3.Success.Should().BeTrue(pub3.Message);
        pub3.PackageId.Should().Be("math-ext");

        // 5. 搜索与版本查询
        var searchResults = (await remoteSource.SearchPackagesAsync("math")).ToList();
        searchResults.Select(p => p.Id).Should().Contain(["math-core", "math-ext"]);

        var coreVersions = (await remoteSource.GetPackageVersionsAsync("math-core")).ToList();
        coreVersions.Should().Contain(["1.0.0", "1.2.0"]);

        var versionManager = new VersionManager();
        versionManager.GetLatestVersionInRange(coreVersions, "^1.0.0").Should().Be("1.2.0");

        // 6. 使用 DefaultPackageInstaller 安装 math-ext@1.0.0，应自动解析并安装解压 math-core@1.2.0
        var installDir = Path.Combine(_tempRoot, "installed-packages");
        var sourceManager = new PackageSourceManager();
        sourceManager.AddSource(remoteSource);
        var resolver = new DefaultPackageResolver();
        var installer = new DefaultPackageInstaller(sourceManager, resolver, archiveService);

        var installResult = await installer.InstallPackageAsync("math-ext", "1.0.0", installDir);
        installResult.Success.Should().BeTrue(installResult.Message);

        // 7. 验证安装目录布局统一为 {installDir}/{packageId}@{version} 且源码已解压
        File.Exists(Path.Combine(installDir, "math-ext@1.0.0", "src", "index.old8")).Should().BeTrue();
        File.Exists(Path.Combine(installDir, "math-ext@1.0.0", "o8package.json")).Should().BeTrue();
        File.Exists(Path.Combine(installDir, "math-core@1.2.0", "index.old8")).Should().BeTrue();
        File.Exists(Path.Combine(installDir, "math-core@1.2.0", "o8package.json")).Should().BeTrue();

        var installedPackages = (await installer.GetInstalledPackagesAsync(installDir)).ToList();
        installedPackages.Should().Contain(p => p.Id == "math-ext" && p.Version == "1.0.0");
        installedPackages.Should().Contain(p => p.Id == "math-core" && p.Version == "1.2.0");

        // 8. 卸载本地包 + 删除远程包
        (await installer.UninstallPackageAsync("math-ext", "1.0.0", installDir)).Should().BeTrue();
        Directory.Exists(Path.Combine(installDir, "math-ext@1.0.0")).Should().BeFalse();

        (await remoteSource.DeletePackageAsync("math-ext", "1.0.0")).Should().BeTrue();
        (await remoteSource.GetPackageMetadataAsync("math-ext", "1.0.0")).Should().BeNull();
    }

    private async Task<string> CreateTestPackageAsync(
        PackageArchiveService archiveService,
        string packageId,
        string version,
        string entryRelativePath,
        string entryCode,
        (string id, string versionRange)[]? dependencies = null)
    {
        var pkgDir = Path.Combine(_tempRoot, "src-pkgs", $"{packageId}@{version}");
        Directory.CreateDirectory(pkgDir);

        var refsJson = dependencies is { Length: > 0 }
            ? string.Join(",", dependencies.Select(d =>
                $$"""{ "packageId": "{{d.id}}", "version": "{{d.versionRange}}", "isDevDependency": false }"""))
            : string.Empty;

        var manifest = $$"""
        {
          "projectName": "{{packageId}}",
          "version": "{{version}}",
          "description": "Test package {{packageId}}",
          "author": "E2E Tester",
          "license": "MIT",
          "main": "{{entryRelativePath}}",
          "references": [{{refsJson}}]
        }
        """;

        await File.WriteAllTextAsync(Path.Combine(pkgDir, "o8package.json"), manifest);

        var entryPath = Path.Combine(pkgDir, entryRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(entryPath)!);
        await File.WriteAllTextAsync(entryPath, entryCode);

        var outputPath = Path.Combine(_tempRoot, "out-pkgs", $"{packageId}.{version}.o8pkg");
        return await archiveService.PackAsync(pkgDir, outputPath);
    }

    public void Dispose()
    {
        _factory.Dispose();
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, true); } catch { /* ignore */ }
        }
    }
}
