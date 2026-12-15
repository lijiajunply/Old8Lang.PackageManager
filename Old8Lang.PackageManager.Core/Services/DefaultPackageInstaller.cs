using Old8Lang.PackageManager.Core.Interfaces;
using Old8Lang.PackageManager.Core.Models;
using System.Text.Json;

namespace Old8Lang.PackageManager.Core.Services;

/// <summary>
/// 默认包安装器实现（下载并自动解压到 {installPath}/{packageId}@{version}）
/// </summary>
public class DefaultPackageInstaller : IPackageInstaller
{
    private readonly PackageSourceManager _sourceManager;
    private readonly IPackageResolver _resolver;
    private readonly IPackageArchiveService _archiveService;

    /// <summary>
    /// 构造函数
    /// </summary>
    public DefaultPackageInstaller(PackageSourceManager sourceManager, IPackageResolver resolver)
        : this(sourceManager, resolver, new PackageArchiveService())
    {
    }

    /// <summary>
    /// 构造函数（可自定义归档服务）
    /// </summary>
    public DefaultPackageInstaller(
        PackageSourceManager sourceManager,
        IPackageResolver resolver,
        IPackageArchiveService archiveService)
    {
        _sourceManager = sourceManager;
        _resolver = resolver;
        _archiveService = archiveService;
    }

    /// <summary>
    /// 下载包、解压并安装依赖
    /// </summary>
    public async Task<InstallResult> InstallPackageAsync(string packageId, string version, string installPath)
    {
        var result = new InstallResult();

        try
        {
            if (await IsPackageInstalledAsync(packageId, version, installPath))
            {
                result.Success = false;
                result.Message = $"Package {packageId} version {version} is already installed.";
                return result;
            }

            var resolveResult =
                await _resolver.ResolveDependenciesAsync(packageId, version, _sourceManager.GetEnabledSources());
            if (!resolveResult.Success)
            {
                result.Success = false;
                result.Message = $"Failed to resolve dependencies: {resolveResult.Message}";
                return result;
            }

            Directory.CreateDirectory(installPath);
            var packageDir = GetVersionedPackageDirectory(installPath, packageId, version);
            var enabledSources = _sourceManager.GetEnabledSources();
            Package? package = null;

            foreach (var source in enabledSources)
            {
                string? tempArchivePath = null;
                try
                {
                    package = await source.GetPackageMetadataAsync(packageId, version);
                    if (package == null)
                    {
                        continue;
                    }

                    if (string.Equals(PackageTypes.Normalize(package.PackageType), PackageTypes.Template,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        result.Success = false;
                        result.Message =
                            $"Package '{packageId}@{version}' is a project template package (packageType=template) and cannot be installed as a project dependency. Use 'old8lang new install {packageId}@{version}' instead.";
                        return result;
                    }

                    await using var packageStream = await source.DownloadPackageAsync(packageId, version);

                    // 先下载到临时 .o8pkg 文件，避免半下载/半解压污染安装目录
                    tempArchivePath = Path.Combine(Path.GetTempPath(), $"{packageId}.{version}.{Guid.NewGuid():N}.o8pkg");
                    await using (var tempFileStream = File.Create(tempArchivePath))
                    {
                        await packageStream.CopyToAsync(tempFileStream);
                    }

                    // 解包前复核归档内真实类型，防止模板包混入普通依赖恢复流程
                    await using (var inspectStream = File.OpenRead(tempArchivePath))
                    {
                        var archiveMetadata = await _archiveService.ReadPackageMetadataFromArchiveAsync(inspectStream);
                        if (archiveMetadata != null &&
                            string.Equals(PackageTypes.Normalize(archiveMetadata.PackageType), PackageTypes.Template,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            result.Success = false;
                            result.Message =
                                $"Package '{packageId}@{version}' archive contains a template manifest (o8templates.json) and cannot be installed as a project dependency. Use 'old8lang new install {packageId}@{version}' instead.";
                            return result;
                        }
                    }

                    // 解压包内容到 {installPath}/{packageId}@{version}
                    await _archiveService.UnpackAsync(tempArchivePath, packageDir);

                    // 保留原始 .o8pkg 文件和元数据，兼容 LocalPackageSource 与校验查询
                    var packageFilePath = Path.Combine(packageDir, $"{packageId}.{version}.o8pkg");
                    File.Copy(tempArchivePath, packageFilePath, overwrite: true);

                    package.FilePath = packageFilePath;
                    var metadataPath = Path.Combine(packageDir, $"{packageId}.{version}.metadata.json");
                    var json = JsonSerializer.Serialize(package, new JsonSerializerOptions { WriteIndented = true });
                    await File.WriteAllTextAsync(metadataPath, json);

                    break;
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"Failed to download from source '{source.Name}': {ex.Message}");
                    package = null;
                }
                finally
                {
                    if (tempArchivePath != null && File.Exists(tempArchivePath))
                    {
                        try { File.Delete(tempArchivePath); } catch { /* ignore */ }
                    }
                }
            }

            if (package == null)
            {
                if (Directory.Exists(packageDir))
                {
                    try { Directory.Delete(packageDir, true); } catch { /* ignore */ }
                }

                result.Success = false;
                result.Message = $"Package {packageId} version {version} not found in any source.";
                return result;
            }

            // 安装依赖包（已安装的共享依赖直接跳过）
            foreach (var dependency in resolveResult.ResolvedDependencies)
            {
                if (await IsPackageInstalledAsync(dependency.PackageId, dependency.VersionRange, installPath))
                {
                    continue;
                }

                var depInstallResult =
                    await InstallPackageAsync(dependency.PackageId, dependency.VersionRange, installPath);
                if (!depInstallResult.Success && dependency.IsRequired)
                {
                    result.Success = false;
                    result.Message =
                        $"Failed to install required dependency {dependency.PackageId}: {depInstallResult.Message}";
                    return result;
                }

                result.Warnings.AddRange(depInstallResult.Warnings);
            }

            result.Success = true;
            result.Message = $"Package {packageId} version {version} installed successfully.";
            result.InstalledPackage = package;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Message = $"Installation failed: {ex.Message}";
        }

        return result;
    }

    /// <summary>
    /// 卸载包（支持 {packageId}@{version} 及兼容旧的 {packageId}/{version} 目录）
    /// </summary>
    public Task<bool> UninstallPackageAsync(string packageId, string version, string installPath)
    {
        try
        {
            var removed = false;

            var versionedDir = GetVersionedPackageDirectory(installPath, packageId, version);
            if (Directory.Exists(versionedDir))
            {
                Directory.Delete(versionedDir, true);
                removed = true;
            }

            var legacyDir = GetLegacyPackageDirectory(installPath, packageId, version);
            if (Directory.Exists(legacyDir))
            {
                Directory.Delete(legacyDir, true);
                var parentDir = Path.Combine(installPath, packageId);
                if (Directory.Exists(parentDir) && !Directory.GetFileSystemEntries(parentDir).Any())
                {
                    Directory.Delete(parentDir);
                }
                removed = true;
            }

            return Task.FromResult(removed);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error uninstalling package {packageId} version {version}: {ex.Message}");
            return Task.FromResult(false);
        }
    }

    /// <summary>
    /// 检查包是否已安装
    /// </summary>
    public async Task<bool> IsPackageInstalledAsync(string packageId, string version, string installPath)
    {
        return await Task.Run(() =>
        {
            var versionedDir = GetVersionedPackageDirectory(installPath, packageId, version);
            if (IsPackageDirectoryValid(versionedDir, packageId, version))
            {
                return true;
            }

            var legacyDir = GetLegacyPackageDirectory(installPath, packageId, version);
            return IsPackageDirectoryValid(legacyDir, packageId, version);
        });
    }

    /// <summary>
    /// 获取已安装的包（兼容扫描 {packageId}@{version} 与旧 {packageId}/{version} 布局）
    /// </summary>
    public async Task<IEnumerable<Package>> GetInstalledPackagesAsync(string installPath)
    {
        var packages = new List<Package>();

        if (!Directory.Exists(installPath))
            return packages;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entryDir in Directory.GetDirectories(installPath))
        {
            var dirName = Path.GetFileName(entryDir);

            // 新统一布局: {packageId}@{version}
            var atIndex = dirName.LastIndexOf('@');
            if (atIndex > 0 && atIndex < dirName.Length - 1)
            {
                var packageId = dirName[..atIndex];
                var version = dirName[(atIndex + 1)..];
                var pkg = await ReadInstalledPackageAsync(entryDir, packageId, version);
                if (pkg != null && seen.Add($"{pkg.Id}@{pkg.Version}"))
                {
                    packages.Add(pkg);
                }

                continue;
            }

            // 兼容旧布局: {packageId}/{version}
            var versionDirs = Directory.GetDirectories(entryDir);
            var foundNested = false;
            foreach (var versionDir in versionDirs)
            {
                var version = Path.GetFileName(versionDir);
                var metadataFile = Path.Combine(versionDir, $"{dirName}.{version}.metadata.json");
                if (!File.Exists(metadataFile))
                {
                    continue;
                }

                foundNested = true;
                var pkg = await ReadInstalledPackageAsync(versionDir, dirName, version);
                if (pkg != null && seen.Add($"{pkg.Id}@{pkg.Version}"))
                {
                    packages.Add(pkg);
                }
            }

            // 兼容手工解包的无版本目录: {packageId}/o8package.json
            if (!foundNested)
            {
                var pkg = await _archiveService.ReadPackageMetadataAsync(entryDir);
                if (pkg != null && !string.IsNullOrWhiteSpace(pkg.Id) && seen.Add($"{pkg.Id}@{pkg.Version}"))
                {
                    pkg.FilePath = entryDir;
                    packages.Add(pkg);
                }
            }
        }

        return packages.OrderBy(p => p.Id).ThenBy(p => p.Version);
    }

    /// <summary>
    /// 获取统一的版本化包目录路径: {installPath}/{packageId}@{version}
    /// </summary>
    public static string GetVersionedPackageDirectory(string installPath, string packageId, string version)
    {
        return Path.Combine(installPath, $"{packageId}@{version}");
    }

    private static string GetLegacyPackageDirectory(string installPath, string packageId, string version)
    {
        return Path.Combine(installPath, packageId, version);
    }

    private static bool IsPackageDirectoryValid(string packageDir, string packageId, string version)
    {
        if (!Directory.Exists(packageDir))
            return false;

        var hasMetadata = File.Exists(Path.Combine(packageDir, $"{packageId}.{version}.metadata.json")) ||
                          File.Exists(Path.Combine(packageDir, "o8package.json")) ||
                          File.Exists(Path.Combine(packageDir, "package.json"));

        return hasMetadata;
    }

    private async Task<Package?> ReadInstalledPackageAsync(string packageDir, string packageId, string version)
    {
        var metadataFile = Path.Combine(packageDir, $"{packageId}.{version}.metadata.json");
        if (File.Exists(metadataFile))
        {
            try
            {
                var json = await File.ReadAllTextAsync(metadataFile);
                var package = JsonSerializer.Deserialize<Package>(json);
                if (package != null)
                {
                    return package;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error reading package metadata for {packageId} {version}: {ex.Message}");
            }
        }

        var manifestPackage = await _archiveService.ReadPackageMetadataAsync(packageDir);
        if (manifestPackage != null)
        {
            manifestPackage.Id = string.IsNullOrWhiteSpace(manifestPackage.Id) ? packageId : manifestPackage.Id;
            manifestPackage.Version = string.IsNullOrWhiteSpace(manifestPackage.Version) ? version : manifestPackage.Version;
            manifestPackage.FilePath = packageDir;
            return manifestPackage;
        }

        return new Package
        {
            Id = packageId,
            Version = version,
            FilePath = packageDir
        };
    }
}
