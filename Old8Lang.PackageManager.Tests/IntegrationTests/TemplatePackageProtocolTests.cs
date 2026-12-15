using System.Net;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Old8Lang.PackageManager.Core.Exceptions;
using Old8Lang.PackageManager.Core.Interfaces;
using Old8Lang.PackageManager.Core.Models;
using Old8Lang.PackageManager.Core.Services;
using Old8Lang.PackageManager.Server.Services;

namespace Old8Lang.PackageManager.Tests.IntegrationTests;

/// <summary>
/// 纯模板包归档、类型隔离、下载前签名获取与发布者信任验证的端到端协议测试
/// </summary>
public class TemplatePackageProtocolTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _dbPath;
    private readonly string _storagePath;
    private readonly WebApplicationFactory<Program> _factory;

    public TemplatePackageProtocolTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"o8pm-tpl-e2e-{Guid.NewGuid():N}");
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
    public async Task PureTemplatePackage_PackSignPublishQueryDownloadAndVerifyTrust_ShouldSucceed()
    {
        var apiKey = await CreateWriteApiKeyAsync();
        var archiveService = new PackageArchiveService();
        var signatureService = new Core.Services.PackageSignatureService();

        // 1. 构造纯模板包目录（仅含 o8templates.json，不含 o8package.json 或任何可执行入口）
        var tplDir = CreateTemplatePackageDirectory("Company.Templates", "1.2.0");
        var (isValid, validMsg) = await archiveService.ValidatePackageStructureAsync(tplDir);
        isValid.Should().BeTrue(validMsg);

        var metadata = await archiveService.ReadPackageMetadataAsync(tplDir);
        metadata.Should().NotBeNull();
        metadata!.Id.Should().Be("Company.Templates");
        metadata.Version.Should().Be("1.2.0");
        metadata.PackageType.Should().Be(PackageTypes.Template);

        // 2. 打包并用自签名证书签名
        var pkgPath = await archiveService.PackAsync(tplDir, Path.Combine(_tempRoot, "Company.Templates.1.2.0.o8pkg"));
        using var cert = signatureService.GenerateSelfSignedCertificate("Company Template Publisher", "tpl@company.test");
        var sig = await signatureService.SignPackageAsync(pkgPath, cert);
        var sigPath = pkgPath + ".sig";
        await signatureService.WriteSignatureAsync(sig, sigPath);

        // 3. 上传发布到服务端（声明 PackageType = template）
        using var client = _factory.CreateClient();
        using var source = new RemotePackageSource(
            "TestServer",
            "http://localhost",
            apiKey: apiKey,
            timeout: 30,
            language: "old8lang",
            httpClient: client);

        var pubResult = await source.PublishPackageAsync(pkgPath, new PackagePublishOptions
        {
            Language = "old8lang",
            PackageType = PackageTypes.Template,
            SignatureFilePath = sigPath
        });
        pubResult.Success.Should().BeTrue(pubResult.Message);
        pubResult.PackageId.Should().Be("Company.Templates");
        pubResult.Version.Should().Be("1.2.0");
        pubResult.PackageType.Should().Be(PackageTypes.Template);

        // 4. 类型隔离查询：template 可查到，library 查不到
        var tplVersions = (await source.GetPackageVersionsAsync("Company.Templates", includePrerelease: false, packageType: PackageTypes.Template)).ToList();
        tplVersions.Should().ContainSingle().Which.Should().Be("1.2.0");

        var libVersions = (await source.GetPackageVersionsAsync("Company.Templates", includePrerelease: false, packageType: PackageTypes.Library)).ToList();
        libVersions.Should().BeEmpty();

        var tplMeta = await source.GetPackageMetadataAsync("Company.Templates", "1.2.0", PackageTypes.Template);
        tplMeta.Should().NotBeNull();
        tplMeta!.PackageType.Should().Be(PackageTypes.Template);
        tplMeta.Checksum.Should().NotBeNullOrEmpty();

        // 5. 下载前获取签名并隔离下载原始字节
        var remoteSig = await source.GetPackageSignatureAsync("Company.Templates", "1.2.0");
        remoteSig.Should().NotBeNull();
        remoteSig!.Signer.CertificateThumbprint.Should().Be(cert.Thumbprint);

        var downloadPath = Path.Combine(_tempRoot, "isolated", "Company.Templates.1.2.0.o8pkg");
        var downloaded = await source.DownloadPackageToFileAsync("Company.Templates", "1.2.0", downloadPath);
        downloaded.HeaderPackageType.Should().Be(PackageTypes.Template);
        downloaded.Sha256Base64.Should().Be(tplMeta.Checksum);

        // 6. 发布者信任核验：空信任列表（仅包自带证书）必须拒绝；配置正确指纹后通过；篡改字节后拒绝
        var untrusted = await signatureService.VerifySignatureWithTrustAsync(downloadPath, remoteSig, trustedThumbprints: []);
        untrusted.IsValid.Should().BeFalse();
        untrusted.IsTrusted.Should().BeFalse();

        var sha256Thumbprint = cert.GetCertHashString(HashAlgorithmName.SHA256);
        var trusted = await signatureService.VerifySignatureWithTrustAsync(downloadPath, remoteSig, trustedThumbprints: [sha256Thumbprint]);
        trusted.IsValid.Should().BeTrue(trusted.Message);
        trusted.IsTrusted.Should().BeTrue();

        // 篡改下载后的文件字节，验证必须失败
        var bytes = await File.ReadAllBytesAsync(downloadPath);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(downloadPath, bytes);
        var tampered = await signatureService.VerifySignatureWithTrustAsync(downloadPath, remoteSig, trustedThumbprints: [sha256Thumbprint]);
        tampered.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task TypeIsolation_ShouldPreventCrossTypePublishAndRegularDependencyInstall()
    {
        var apiKey = await CreateWriteApiKeyAsync();
        var archiveService = new PackageArchiveService();

        // 1. 混合包（同时含 o8templates.json 与 o8package.json）在打包验证阶段即拒绝
        var mixedDir = CreateTemplatePackageDirectory("Mixed.Pkg", "1.0.0");
        await File.WriteAllTextAsync(Path.Combine(mixedDir, "o8package.json"), """{"projectName":"Mixed.Pkg","version":"1.0.0"}""");
        var (mixedValid, _) = await archiveService.ValidatePackageStructureAsync(mixedDir);
        mixedValid.Should().BeFalse();

        // 2. 模板包声明为 library 上传被服务端拒绝
        var tplDir = CreateTemplatePackageDirectory("Team.Templates", "1.0.0");
        var tplPkg = await archiveService.PackAsync(tplDir, Path.Combine(_tempRoot, "Team.Templates.1.0.0.o8pkg"));

        using var client = _factory.CreateClient();
        using var source = new RemotePackageSource(
            "TestServer",
            "http://localhost",
            apiKey: apiKey,
            timeout: 30,
            language: "old8lang",
            httpClient: client);

        var mismatchedPublish = await source.PublishPackageAsync(tplPkg, new PackagePublishOptions
        {
            Language = "old8lang",
            PackageType = PackageTypes.Library
        });
        mismatchedPublish.Success.Should().BeFalse();
        mismatchedPublish.StatusCode.Should().Be(400);

        // 正常以 template 类型发布
        var okPublish = await source.PublishPackageAsync(tplPkg, new PackagePublishOptions
        {
            Language = "old8lang",
            PackageType = PackageTypes.Template
        });
        okPublish.Success.Should().BeTrue(okPublish.Message);

        // 3. 普通项目依赖安装器 DefaultPackageInstaller 拒绝安装模板包
        var sourceManager = new PackageSourceManager();
        sourceManager.AddSource(source);
        var installer = new DefaultPackageInstaller(sourceManager, new DefaultPackageResolver(), archiveService);
        var installDir = Path.Combine(_tempRoot, "project-packages");

        var installResult = await installer.InstallPackageAsync("Team.Templates", "1.0.0", installDir);
        installResult.Success.Should().BeFalse();
        installResult.Message.Should().Contain("template");
        Directory.Exists(Path.Combine(installDir, "Team.Templates@1.0.0")).Should().BeFalse();
    }

    [Fact]
    public async Task RemotePackageSource_ShouldRejectCrossOriginRedirect()
    {
        var handler = new CrossOriginRedirectHandler("https://evil.example.com/stolen");
        using var httpClient = new HttpClient(handler);
        using var source = new RemotePackageSource(
            "TrustedRegistry",
            "https://registry.example.com",
            apiKey: "super-secret-key",
            timeout: 10,
            language: "old8lang",
            httpClient: httpClient);

        var act = async () => await source.DownloadPackageToFileAsync(
            "Company.Templates",
            "1.0.0",
            Path.Combine(_tempRoot, "never.o8pkg"));

        await act.Should().ThrowAsync<PackageSourceNetworkException>()
            .WithMessage("*cross-origin redirect*");
    }

    private async Task<string> CreateWriteApiKeyAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var apiKeyService = scope.ServiceProvider.GetRequiredService<IApiKeyService>();
        var created = await apiKeyService.CreateApiKeyAsync(
            "tpl-e2e-cli",
            "Template E2E publish key",
            "package:read,package:write",
            DateTime.UtcNow.AddDays(1));
        return created.Key;
    }

    private string CreateTemplatePackageDirectory(string packageId, string version)
    {
        var root = Path.Combine(_tempRoot, "src", $"{packageId}-{version}");
        var contentDir = Path.Combine(root, "templates", "demo", "content", "src");
        Directory.CreateDirectory(contentDir);

        File.WriteAllText(Path.Combine(root, "o8templates.json"), $$"""
            {
              "schemaVersion": 1,
              "packageId": "{{packageId}}",
              "version": "{{version}}",
              "author": "Company",
              "description": "Company templates",
              "templates": ["templates/demo"]
            }
            """);

        File.WriteAllText(Path.Combine(root, "templates", "demo", "o8template.json"), """
            {
              "schemaVersion": 1,
              "name": "Demo Template",
              "shortName": "demo-tpl",
              "description": "Demo template",
              "files": [
                { "source": "src/main.old8", "target": "src/main.old8", "mode": "copy" }
              ]
            }
            """);

        File.WriteAllText(Path.Combine(contentDir, "main.old8"), "PrintLine(\"Hello\")\n");
        return root;
    }

    public void Dispose()
    {
        _factory.Dispose();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // ignore
        }
    }

    private sealed class CrossOriginRedirectHandler(string redirectLocation) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri(redirectLocation, UriKind.Absolute);
            return Task.FromResult(response);
        }
    }
}
