using Old8Lang.PackageManager.Core.Interfaces;
using Old8Lang.PackageManager.Core.Models;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Old8Lang.PackageManager.Core.Services;

/// <summary>
/// 包打包服务实现
/// </summary>
public class PackageArchiveService : IPackageArchiveService
{
    private static readonly HashSet<string> DefaultIgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".vs",
        ".idea",
        "dist",
        "packages",
        "bin",
        "obj",
        "node_modules"
    };

    /// <summary>
    /// 首选包元数据文件名（默认 o8package.json，同时兼容 package.json）
    /// </summary>
    public string PackageMetadataFileName { get; set; } = "o8package.json";

    /// <summary>
    /// 备用包元数据文件名
    /// </summary>
    public string FallbackMetadataFileName { get; set; } = "package.json";

    /// <summary>
    /// 模板包清单文件名（纯模板包不含 o8package.json）
    /// </summary>
    public string TemplateManifestFileName { get; set; } = "o8templates.json";

    /// <summary>
    /// 包扩展名
    /// </summary>
    public string PackageExtension { get; set; } = ".o8pkg";

    /// <summary>
    /// 将包文件夹打包成 .o8pkg 压缩包
    /// </summary>
    public async Task<string> PackAsync(string sourcePath, string? outputPath = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(sourcePath))
        {
            throw new DirectoryNotFoundException($"Source directory not found: {sourcePath}");
        }

        var (isValid, message) = await ValidatePackageStructureAsync(sourcePath);
        if (!isValid)
        {
            throw new InvalidOperationException($"Invalid package structure: {message}");
        }

        var package = await ReadPackageMetadataAsync(sourcePath);
        if (package == null)
        {
            throw new InvalidOperationException($"Could not read package metadata from {sourcePath}");
        }

        var fullSourcePath = Path.GetFullPath(sourcePath);

        if (string.IsNullOrEmpty(outputPath))
        {
            var parentDir = Path.GetDirectoryName(fullSourcePath) ?? Directory.GetCurrentDirectory();
            outputPath = Path.Combine(parentDir, $"{package.Id}.{package.Version}{PackageExtension}");
        }
        else if (!outputPath.EndsWith(PackageExtension, StringComparison.OrdinalIgnoreCase))
        {
            outputPath += PackageExtension;
        }

        var fullOutputPath = Path.GetFullPath(outputPath);
        var outputDir = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrEmpty(outputDir) && !Directory.Exists(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        if (File.Exists(fullOutputPath))
        {
            File.Delete(fullOutputPath);
        }

        await Task.Run(() =>
        {
            using var archive = ZipFile.Open(fullOutputPath, ZipArchiveMode.Create);
            foreach (var filePath in EnumeratePackageFiles(fullSourcePath, fullOutputPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = Path.GetRelativePath(fullSourcePath, filePath).Replace('\\', '/');
                archive.CreateEntryFromFile(filePath, relativePath, CompressionLevel.Optimal);
            }
        }, cancellationToken);

        var fileInfo = new FileInfo(fullOutputPath);
        package.Size = fileInfo.Length;
        package.FilePath = fullOutputPath;
        package.Checksum = await ComputeChecksumAsync(fullOutputPath, cancellationToken);
        package.PublishedAt = DateTime.UtcNow;

        return fullOutputPath;
    }

    /// <summary>
    /// 解包 .o8pkg 文件到指定文件夹
    /// </summary>
    public async Task UnpackAsync(string packagePath, string destinationPath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(packagePath))
        {
            throw new FileNotFoundException($"Package file not found: {packagePath}", packagePath);
        }

        if (!packagePath.EndsWith(PackageExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Invalid package file extension. Expected {PackageExtension}",
                nameof(packagePath));
        }

        if (Directory.Exists(destinationPath))
        {
            Directory.Delete(destinationPath, true);
        }

        Directory.CreateDirectory(destinationPath);

        await Task.Run(() =>
        {
            var fullDestDir = Path.GetFullPath(destinationPath);
            using var archive = ZipFile.OpenRead(packagePath);
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                var destFilePath = Path.GetFullPath(Path.Combine(fullDestDir, entry.FullName));
                if (!destFilePath.StartsWith(fullDestDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                    !destFilePath.Equals(fullDestDir, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Unsafe entry path detected in package archive: {entry.FullName}");
                }

                var entryDir = Path.GetDirectoryName(destFilePath);
                if (!string.IsNullOrEmpty(entryDir))
                {
                    Directory.CreateDirectory(entryDir);
                }

                entry.ExtractToFile(destFilePath, overwrite: true);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// 验证包文件夹结构是否有效（支持普通库包 o8package.json/package.json 与纯模板包 o8templates.json）
    /// </summary>
    public async Task<(bool IsValid, string Message)> ValidatePackageStructureAsync(string sourcePath)
    {
        if (!Directory.Exists(sourcePath))
        {
            return (false, "Source directory does not exist");
        }

        var hasLibraryManifest = ResolveLibraryMetadataFilePath(sourcePath) != null;
        var templateManifestPath = Path.Combine(sourcePath, TemplateManifestFileName);
        var hasTemplateManifest = File.Exists(templateManifestPath);

        if (hasLibraryManifest && hasTemplateManifest)
        {
            return (false,
                $"Package directory cannot contain both '{PackageMetadataFileName}'/'{FallbackMetadataFileName}' and '{TemplateManifestFileName}'");
        }

        var metadataPath = hasTemplateManifest
            ? templateManifestPath
            : ResolveLibraryMetadataFilePath(sourcePath);
        if (metadataPath == null)
        {
            return (false, $"Missing required file: {PackageMetadataFileName} (or {TemplateManifestFileName} for template packages)");
        }

        try
        {
            var json = await File.ReadAllTextAsync(metadataPath);
            var package = hasTemplateManifest
                ? ParseTemplatePackageMetadata(json)
                : ParsePackageMetadata(json);

            if (package == null)
            {
                return (false, $"Could not parse {Path.GetFileName(metadataPath)}");
            }

            if (string.IsNullOrWhiteSpace(package.Id))
            {
                return (false, hasTemplateManifest
                    ? $"Template packageId is required in {TemplateManifestFileName}"
                    : $"Package Id (or projectName) is required in {Path.GetFileName(metadataPath)}");
            }

            if (string.IsNullOrWhiteSpace(package.Version))
            {
                return (false, $"Package Version is required in {Path.GetFileName(metadataPath)}");
            }

            if (hasTemplateManifest)
            {
                var (templatesValid, templatesMessage) = ValidateTemplateManifestStructure(json);
                if (!templatesValid)
                {
                    return (false, templatesMessage);
                }
            }

            return (true, "Package structure is valid");
        }
        catch (JsonException ex)
        {
            return (false, $"Invalid JSON in {Path.GetFileName(metadataPath)}: {ex.Message}");
        }
        catch (Exception ex)
        {
            return (false, $"Error validating package structure: {ex.Message}");
        }
    }

    /// <summary>
    /// 从包文件夹中读取包元数据（支持普通库包与纯模板包）
    /// </summary>
    public async Task<Package?> ReadPackageMetadataAsync(string sourcePath)
    {
        var hasLibraryManifest = ResolveLibraryMetadataFilePath(sourcePath) != null;
        var templateManifestPath = Path.Combine(sourcePath, TemplateManifestFileName);
        var hasTemplateManifest = File.Exists(templateManifestPath);

        if (hasLibraryManifest && hasTemplateManifest)
        {
            return null;
        }

        var metadataPath = hasTemplateManifest
            ? templateManifestPath
            : ResolveLibraryMetadataFilePath(sourcePath);
        if (metadataPath == null)
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(metadataPath);
            return hasTemplateManifest
                ? ParseTemplatePackageMetadata(json)
                : ParsePackageMetadata(json);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 从 .o8pkg 压缩包流中读取包元数据（支持 o8package.json/package.json 与纯模板包 o8templates.json）
    /// </summary>
    public async Task<Package?> ReadPackageMetadataFromArchiveAsync(Stream archiveStream,
        CancellationToken cancellationToken = default)
    {
        if (archiveStream == null || !archiveStream.CanRead)
        {
            return null;
        }

        var initialPosition = archiveStream.CanSeek ? archiveStream.Position : 0;

        try
        {
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
            var rootTemplateEntry = FindRootMetadataEntry(archive, TemplateManifestFileName);
            var rootLibraryEntry = FindRootMetadataEntry(archive, PackageMetadataFileName)
                                   ?? FindRootMetadataEntry(archive, FallbackMetadataFileName);

            // 同时包含根级普通包清单和根级模板包清单，拒绝以防止类型混淆
            if (rootTemplateEntry != null && rootLibraryEntry != null)
            {
                return null;
            }

            if (rootTemplateEntry != null)
            {
                await using var templateStream = rootTemplateEntry.Open();
                using var templateReader = new StreamReader(templateStream);
                var templateJson = await templateReader.ReadToEndAsync(cancellationToken);
                var (templatesValid, _) = ValidateTemplateManifestStructure(templateJson);
                return templatesValid ? ParseTemplatePackageMetadata(templateJson) : null;
            }

            var entry = rootLibraryEntry
                        ?? FindMetadataEntry(archive, PackageMetadataFileName)
                        ?? FindMetadataEntry(archive, FallbackMetadataFileName);

            if (entry == null)
            {
                return null;
            }

            await using var entryStream = entry.Open();
            using var reader = new StreamReader(entryStream);
            var json = await reader.ReadToEndAsync(cancellationToken);
            return ParsePackageMetadata(json);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            if (archiveStream.CanSeek)
            {
                archiveStream.Position = initialPosition;
            }
        }
    }

    /// <summary>
    /// 解析纯模板包清单（o8templates.json）为 Package 元数据
    /// </summary>
    public static Package? ParseTemplatePackageMetadata(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var packageId = GetStringProperty(root, "packageId") ?? string.Empty;
        var version = GetStringProperty(root, "version") ?? string.Empty;
        var author = GetStringProperty(root, "author") ?? string.Empty;
        var description = GetStringProperty(root, "description") ?? string.Empty;

        return new Package
        {
            Id = packageId,
            Version = version,
            PackageType = PackageTypes.Template,
            Author = author,
            Description = description,
            Tags = ["template"],
            Dependencies = []
        };
    }

    private static (bool IsValid, string Message) ValidateTemplateManifestStructure(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return (false, "Template manifest root must be a JSON object");
        }

        if (!TryGetPropertyIgnoreCase(root, "templates", out var templatesEl) ||
            templatesEl.ValueKind != JsonValueKind.Array ||
            templatesEl.GetArrayLength() == 0)
        {
            return (false, "Template manifest must declare a non-empty 'templates' array");
        }

        foreach (var item in templatesEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                return (false, "Each entry in 'templates' must be a non-empty relative path string");
            }
        }

        return (true, "Valid");
    }

    /// <summary>
    /// 解析包元数据 JSON，同时兼容标准 Package 格式与 Old8Lang o8package.json (ProjectConfig) 格式
    /// </summary>
    public static Package? ParsePackageMetadata(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var id = GetStringProperty(root, "id")
                 ?? GetStringProperty(root, "projectName")
                 ?? GetStringProperty(root, "name")
                 ?? string.Empty;

        var version = GetStringProperty(root, "version") ?? string.Empty;
        var description = GetStringProperty(root, "description") ?? string.Empty;
        var author = GetStringProperty(root, "author") ?? string.Empty;
        var checksum = GetStringProperty(root, "checksum") ?? string.Empty;
        var filePath = GetStringProperty(root, "filePath") ?? string.Empty;

        var tags = new List<string>();
        if (TryGetPropertyIgnoreCase(root, "tags", out var tagsElement) && tagsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tagsElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var tag = item.GetString();
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        tags.Add(tag);
                    }
                }
            }
        }

        var dependencies = ParseDependencies(root);

        var package = new Package
        {
            Id = id,
            Version = version,
            Description = description,
            Author = author,
            Tags = tags,
            Dependencies = dependencies,
            Checksum = checksum,
            FilePath = filePath
        };

        if (TryGetPropertyIgnoreCase(root, "size", out var sizeElement) && sizeElement.TryGetInt64(out var size))
        {
            package.Size = size;
        }

        if (TryGetPropertyIgnoreCase(root, "publishedAt", out var publishedElement) &&
            publishedElement.TryGetDateTime(out var publishedAt))
        {
            package.PublishedAt = publishedAt;
        }

        return package;
    }

    private static List<PackageDependency> ParseDependencies(JsonElement root)
    {
        var dependencies = new List<PackageDependency>();

        // 1. 标准 dependencies（支持对象字典 {"pkg": "^1.0.0"} 或数组 [{packageId, versionRange, isRequired}]）
        if (TryGetPropertyIgnoreCase(root, "dependencies", out var depsElement))
        {
            if (depsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in depsElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;

                    var pkgId = GetStringProperty(item, "packageId") ?? GetStringProperty(item, "id");
                    var verRange = GetStringProperty(item, "versionRange") ?? GetStringProperty(item, "version") ?? "*";
                    var isRequired = GetBoolProperty(item, "isRequired") ?? true;

                    if (!string.IsNullOrWhiteSpace(pkgId))
                    {
                        dependencies.Add(new PackageDependency
                        {
                            PackageId = pkgId,
                            VersionRange = verRange,
                            IsRequired = isRequired
                        });
                    }
                }
            }
            else if (depsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in depsElement.EnumerateObject())
                {
                    var verRange = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? "*"
                        : "*";
                    dependencies.Add(new PackageDependency
                    {
                        PackageId = prop.Name,
                        VersionRange = verRange,
                        IsRequired = true
                    });
                }
            }
        }

        // 2. Old8Lang o8package.json 的 references（排除 devDependency）
        if (dependencies.Count == 0 &&
            TryGetPropertyIgnoreCase(root, "references", out var refsElement) &&
            refsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in refsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;

                var isDev = GetBoolProperty(item, "isDevDependency") ?? false;
                if (isDev) continue;

                var pkgId = GetStringProperty(item, "packageId") ?? GetStringProperty(item, "id");
                var verRange = GetStringProperty(item, "version") ?? GetStringProperty(item, "versionRange") ?? "*";

                if (!string.IsNullOrWhiteSpace(pkgId))
                {
                    dependencies.Add(new PackageDependency
                    {
                        PackageId = pkgId,
                        VersionRange = verRange,
                        IsRequired = true
                    });
                }
            }
        }

        return dependencies;
    }

    private string? ResolveLibraryMetadataFilePath(string sourcePath)
    {
        var primary = Path.Combine(sourcePath, PackageMetadataFileName);
        if (File.Exists(primary))
        {
            return primary;
        }

        if (!string.Equals(PackageMetadataFileName, FallbackMetadataFileName, StringComparison.OrdinalIgnoreCase))
        {
            var fallback = Path.Combine(sourcePath, FallbackMetadataFileName);
            if (File.Exists(fallback))
            {
                return fallback;
            }
        }

        return null;
    }

    private static ZipArchiveEntry? FindRootMetadataEntry(ZipArchive archive, string fileName)
    {
        return archive.Entries.FirstOrDefault(e =>
            e.FullName.Equals(fileName, StringComparison.OrdinalIgnoreCase) ||
            e.FullName.Equals($"./{fileName}", StringComparison.OrdinalIgnoreCase));
    }

    private static ZipArchiveEntry? FindMetadataEntry(ZipArchive archive, string fileName)
    {
        // 优先匹配根目录下的元数据文件
        var rootMatch = FindRootMetadataEntry(archive, fileName);

        if (rootMatch != null)
        {
            return rootMatch;
        }

        // 回退匹配单层嵌套目录
        return archive.Entries.FirstOrDefault(e =>
            e.Name.Equals(fileName, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> EnumeratePackageFiles(string sourceRoot, string excludedOutputPath)
    {
        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            var fullFilePath = Path.GetFullPath(file);
            if (fullFilePath.Equals(excludedOutputPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (fullFilePath.EndsWith(".o8pkg", StringComparison.OrdinalIgnoreCase) ||
                fullFilePath.EndsWith(".o8pkg.sig", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relative = Path.GetRelativePath(sourceRoot, fullFilePath);
            var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);

            var inIgnoredDir = false;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                if (DefaultIgnoredDirectories.Contains(segments[i]))
                {
                    inIgnoredDir = true;
                    break;
                }
            }

            if (!inIgnoredDir)
            {
                yield return fullFilePath;
            }
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? GetStringProperty(JsonElement element, string name)
    {
        if (TryGetPropertyIgnoreCase(element, name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static bool? GetBoolProperty(JsonElement element, string name)
    {
        if (TryGetPropertyIgnoreCase(element, name, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.True) return true;
            if (prop.ValueKind == JsonValueKind.False) return false;
        }

        return null;
    }

    private static async Task<string> ComputeChecksumAsync(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
