using Old8Lang.PackageManager.Core.Interfaces;
using Old8Lang.PackageManager.Core.Models;
using Old8Lang.PackageManager.Core.Exceptions;
using Old8Lang.PackageManager.Core.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Old8Lang.PackageManager.Core.Services;

/// <summary>
/// 默认包依赖解析器
/// </summary>
public class DefaultPackageResolver : IPackageResolver
{
    private readonly ILogger<DefaultPackageResolver> _logger;
    private readonly VersionManager _versionManager = new();

    /// <summary>
    /// 默认包依赖解析器
    /// </summary>
    /// <param name="logger">日志记录器（可选）</param>
    public DefaultPackageResolver(ILogger<DefaultPackageResolver>? logger = null)
    {
        _logger = logger ?? NullLogger<DefaultPackageResolver>.Instance;
    }

    /// <summary>
    /// 解析依赖
    /// </summary>
    /// <param name="packageId">包ID</param>
    /// <param name="version">包版本</param>
    /// <param name="sources">包源列表</param>
    /// <returns>解析结果</returns>
    public async Task<ResolveResult> ResolveDependenciesAsync(string packageId, string version,
        IEnumerable<IPackageSource> sources)
    {
        _logger.ResolvingDependencies(packageId, version);

        var result = new ResolveResult();
        var resolvedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            await ResolveDependenciesRecursive(packageId, version, sources, resolvedPackages, visited, result);
            result.Success = true;
            result.Message = "Dependencies resolved successfully.";

            _logger.DependenciesResolved(packageId, result.ResolvedDependencies.Count);
        }
        catch (DependencyResolutionException ex)
        {
            result.Success = false;
            result.Message = ex.Message;
            _logger.LogError(ex, "Dependency resolution failed for package '{PackageId}' version '{Version}'",
                packageId, version);
        }
        catch (PackageNotFoundException ex)
        {
            result.Success = false;
            result.Message = $"Package not found: {ex.Message}";
            _logger.LogError(ex, "Package '{PackageId}' version '{Version}' not found during dependency resolution",
                ex.PackageId, ex.Version);
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Message = $"Dependency resolution failed: {ex.Message}";
            _logger.LogError(ex, "Unexpected error during dependency resolution for package '{PackageId}' version '{Version}'",
                packageId, version);
        }

        return result;
    }

    private async Task ResolveDependenciesRecursive(
        string packageId,
        string version,
        IEnumerable<IPackageSource> sources,
        HashSet<string> resolvedPackages,
        HashSet<string> visited,
        ResolveResult result)
    {
        var packageKey = $"{packageId}@{version}";

        if (!visited.Add(packageKey))
        {
            _logger.LogDebug("Circular dependency detected for package '{PackageKey}', skipping", packageKey);
            return;
        }

        _logger.LogDebug("Resolving dependencies for package '{PackageId}' version '{Version}'",
            packageId, version);

        var packageSources = sources as IPackageSource[] ?? sources.ToArray();
        var sourceErrors = new List<string>();

        var metadataTasks = packageSources.Select(async source =>
        {
            try
            {
                var pkg = await source.GetPackageMetadataAsync(packageId, version);
                if (pkg != null)
                {
                    _logger.LogDebug("Found package '{PackageId}' version '{Version}' in source '{SourceName}'",
                        packageId, version, source.Name);
                }
                return (Source: source.Name, Package: pkg, Error: (string?)null);
            }
            catch (PackageSourceException ex)
            {
                _logger.LogWarning(ex, "Failed to get package metadata from source '{SourceName}'", source.Name);
                return (Source: source.Name, Package: (Package?)null, Error: $"{source.Name}: {ex.Message}");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error getting package metadata from source '{SourceName}'",
                    source.Name);
                return (Source: source.Name, Package: (Package?)null, Error: $"{source.Name}: {ex.Message}");
            }
        });

        var metadataResults = await Task.WhenAll(metadataTasks);

        var successfulResult = metadataResults.FirstOrDefault(r => r.Package != null);
        var package = successfulResult.Package;

        sourceErrors.AddRange(metadataResults.Where(r => r.Error != null).Select(r => r.Error!));

        if (package == null)
        {
            var errorDetails = sourceErrors.Any()
                ? $"Errors from sources: {string.Join(", ", sourceErrors)}"
                : "No sources available or package not found in any source.";

            throw new PackageNotFoundException(packageId, version,
                new Exception($"Package {packageId} version {version} not found in any source. {errorDetails}"));
        }

        _logger.LogDebug("Package '{PackageId}' has {DependencyCount} dependencies",
            packageId, package.Dependencies.Count);

        foreach (var dependency in package.Dependencies)
        {
            var depKey = $"{dependency.PackageId}@{dependency.VersionRange}";

            if (!resolvedPackages.Contains(depKey))
            {
                var concreteVersion =
                    await ResolveVersionToConcrete(dependency.PackageId, dependency.VersionRange, packageSources);

                if (string.IsNullOrEmpty(concreteVersion))
                {
                    var conflictMessage =
                        $"Cannot resolve version {dependency.VersionRange} for package {dependency.PackageId}";
                    result.Conflicts.Add(conflictMessage);

                    _logger.VersionConflict(dependency.PackageId, conflictMessage,
                        new DependencyResolutionException(conflictMessage, dependency.PackageId));

                    if (dependency.IsRequired)
                    {
                        throw new DependencyResolutionException(
                            $"Required dependency {dependency.PackageId} version {dependency.VersionRange} cannot be resolved.",
                            dependency.PackageId);
                    }

                    continue;
                }

                _logger.LogDebug("Resolved version '{Version}' for dependency '{PackageId}' (requested: '{VersionRange}')",
                    concreteVersion, dependency.PackageId, dependency.VersionRange);

                await ResolveDependenciesRecursive(dependency.PackageId, concreteVersion, packageSources,
                    resolvedPackages, visited, result);

                result.ResolvedDependencies.Add(new PackageDependency
                {
                    PackageId = dependency.PackageId,
                    VersionRange = concreteVersion,
                    IsRequired = dependency.IsRequired
                });

                resolvedPackages.Add(depKey);
            }
        }
    }

    private async Task<string?> ResolveVersionToConcrete(string packageId, string versionRange,
        IEnumerable<IPackageSource> sources)
    {
        _logger.LogDebug("Resolving version range '{VersionRange}' for package '{PackageId}'",
            versionRange, packageId);

        var sourceList = sources.ToList();

        var tasks = sourceList.Select(async source =>
        {
            try
            {
                var versions = await source.GetPackageVersionsAsync(packageId, includePrerelease: true);
                var versionList = versions as string[] ?? versions.ToArray();

                if (!versionList.Any())
                {
                    _logger.LogDebug("No versions found for package '{PackageId}' in source '{SourceName}'",
                        packageId, source.Name);
                    return Array.Empty<string>();
                }

                return versionList;
            }
            catch (PackageSourceException ex)
            {
                _logger.LogWarning(ex, "Failed to get versions for package '{PackageId}' from source '{SourceName}'",
                    packageId, source.Name);
                return Array.Empty<string>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error getting versions for package '{PackageId}' from source '{SourceName}'",
                    packageId, source.Name);
                return Array.Empty<string>();
            }
        });

        var allVersions = (await Task.WhenAll(tasks))
            .SelectMany(v => v)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 优先选择最新稳定兼容版本；如果没有则回退允许预发布版本
        var resolvedVersion = _versionManager.GetLatestVersionInRange(allVersions, versionRange, includePrerelease: false)
                              ?? _versionManager.GetLatestVersionInRange(allVersions, versionRange, includePrerelease: true);

        if (resolvedVersion == null)
        {
            _logger.LogWarning("Could not resolve version range '{VersionRange}' for package '{PackageId}' from any source",
                versionRange, packageId);
        }

        return resolvedVersion;
    }

    /// <summary>
    /// 判断版本是否兼容
    /// </summary>
    public bool IsVersionCompatible(string requestedVersion, string availableVersion)
    {
        return _versionManager.IsVersionInRange(availableVersion, requestedVersion, includePrerelease: true);
    }

    /// <summary>
    /// 解析版本范围
    /// </summary>
    public VersionRange ParseVersionRange(string versionRange)
    {
        return _versionManager.ParseVersionRange(versionRange);
    }
}
