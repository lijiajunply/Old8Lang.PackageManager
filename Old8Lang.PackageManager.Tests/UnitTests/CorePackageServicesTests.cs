using FluentAssertions;
using Old8Lang.PackageManager.Core.Services;

namespace Old8Lang.PackageManager.Tests.UnitTests;

public class CorePackageServicesTests
{
    [Theory]
    [InlineData("^1.2.0", "1.2.0", true)]
    [InlineData("^1.2.0", "1.9.5", true)]
    [InlineData("^1.2.0", "2.0.0", false)]
    [InlineData("^0.2.3", "0.2.9", true)]
    [InlineData("^0.2.3", "0.3.0", false)]
    [InlineData("~1.2.3", "1.2.9", true)]
    [InlineData("~1.2.3", "1.3.0", false)]
    [InlineData(">=1.5.0", "1.5.0", true)]
    [InlineData(">=1.5.0", "2.0.0", true)]
    [InlineData(">=1.5.0", "1.4.9", false)]
    [InlineData("1.2.*", "1.2.0", true)]
    [InlineData("1.2.*", "1.2.99", true)]
    [InlineData("1.2.*", "1.3.0", false)]
    [InlineData("1.0.0-2.0.0", "1.5.0", true)]
    [InlineData("1.0.0-2.0.0", "2.0.1", false)]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha.1", true)]
    [InlineData("*", "2.3.4", true)]
    [InlineData("*", "2.3.4-beta.1", false)]
    public void VersionManager_IsVersionInRange_ShouldMatchSemVerSemantics(
        string range,
        string version,
        bool expected)
    {
        var vm = new VersionManager();
        vm.IsVersionInRange(version, range).Should().Be(expected);
    }

    [Fact]
    public void VersionManager_GetLatestVersionInRange_ShouldPickHighestMatchingVersion()
    {
        var vm = new VersionManager();
        var versions = new[] { "1.0.0", "1.2.0", "1.5.3", "2.0.0", "2.1.0-beta.1" };

        vm.GetLatestVersionInRange(versions, "^1.0.0").Should().Be("1.5.3");
        vm.GetLatestVersionInRange(versions, "~1.2.0").Should().Be("1.2.0");
        vm.GetLatestVersionInRange(versions, "*").Should().Be("2.0.0");
        vm.GetLatestVersionInRange(versions, "*", includePrerelease: true).Should().Be("2.1.0-beta.1");
    }

    [Theory]
    [InlineData("https://package.old8lang.site", "https://package.old8lang.site")]
    [InlineData("https://package.old8lang.site/", "https://package.old8lang.site")]
    [InlineData("https://package.old8lang.site/v3", "https://package.old8lang.site")]
    [InlineData("https://package.old8lang.site/v3/", "https://package.old8lang.site")]
    [InlineData("http://localhost:5000/v3", "http://localhost:5000")]
    public void RemotePackageSource_NormalizeBaseUrl_ShouldStripTrailingSlashAndV3(string input, string expected)
    {
        RemotePackageSource.NormalizeBaseUrl(input).Should().Be(expected);
    }

    [Fact]
    public async Task PackageArchiveService_ShouldPackAndReadOld8ProjectConfigMetadataAndExcludeDist()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"o8pkg-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var manifest = """
            {
              "projectName": "demo-utils",
              "version": "1.2.3",
              "description": "Demo utility library",
              "author": "Old8Lang Dev",
              "license": "MIT",
              "main": "src/index.old8",
              "references": [
                { "packageId": "core-lib", "version": "^1.0.0", "isDevDependency": false },
                { "packageId": "test-runner", "version": "^1.0.0", "isDevDependency": true }
              ]
            }
            """;

            await File.WriteAllTextAsync(Path.Combine(tempRoot, "o8package.json"), manifest);
            Directory.CreateDirectory(Path.Combine(tempRoot, "src"));
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "src", "index.old8"), "func add(a, b) { return a + b }");

            // 构造应该被打包排除的 dist/packages 目录
            Directory.CreateDirectory(Path.Combine(tempRoot, "dist"));
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "dist", "old.o8pkg"), "should-be-excluded");
            Directory.CreateDirectory(Path.Combine(tempRoot, "packages", "cached"));
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "packages", "cached", "ignored.old8"), "ignored");

            var archiveService = new PackageArchiveService();
            var (isValid, message) = await archiveService.ValidatePackageStructureAsync(tempRoot);
            isValid.Should().BeTrue(message);

            var outputPath = Path.Combine(tempRoot, "dist", "demo-utils.1.2.3.o8pkg");
            var packedFile = await archiveService.PackAsync(tempRoot, outputPath);
            File.Exists(packedFile).Should().BeTrue();

            await using var stream = File.OpenRead(packedFile);
            var parsed = await archiveService.ReadPackageMetadataFromArchiveAsync(stream);
            parsed.Should().NotBeNull();
            parsed!.Id.Should().Be("demo-utils");
            parsed.Version.Should().Be("1.2.3");
            parsed.Author.Should().Be("Old8Lang Dev");
            parsed.Description.Should().Be("Demo utility library");
            parsed.Dependencies.Should().HaveCount(1);
            parsed.Dependencies[0].PackageId.Should().Be("core-lib");
            parsed.Dependencies[0].VersionRange.Should().Be("^1.0.0");

            var unpackedDir = Path.Combine(tempRoot, "_unpacked");
            await archiveService.UnpackAsync(packedFile, unpackedDir);
            File.Exists(Path.Combine(unpackedDir, "src", "index.old8")).Should().BeTrue();
            Directory.Exists(Path.Combine(unpackedDir, "dist")).Should().BeFalse();
            Directory.Exists(Path.Combine(unpackedDir, "packages")).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, true);
        }
    }
}
