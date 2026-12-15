using Old8Lang.PackageManager.Core.Interfaces;
using Old8Lang.PackageManager.Core.Models;
using Old8Lang.PackageManager.Core.Exceptions;
using Old8Lang.PackageManager.Core.Logging;
using Old8Lang.PackageManager.Core.Resilience;
using Polly;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Old8Lang.PackageManager.Core.Services;

/// <summary>
/// 远程包源 - 通过 Old8Lang.PackageManager.Server HTTP v3 API 读写包
/// </summary>
public class RemotePackageSource : IPackageSource, IRemotePackagePublisher, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _baseUrl;
    private readonly string? _language;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly ILogger<RemotePackageSource> _logger;
    private readonly ResiliencePipeline _httpRetryPipeline;
    private readonly ResiliencePipeline _downloadPipeline;

    /// <summary>
    /// 包源名称
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// 规范化后的远程服务器根地址（不含末尾 /v3）
    /// </summary>
    public string Source { get; }

    /// <summary>
    /// 是否启用
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// 远程包源
    /// </summary>
    /// <param name="name">包源名称</param>
    /// <param name="source">远程服务器地址（自动规范化末尾 / 与 /v3）</param>
    /// <param name="apiKey">可选的 API 密钥</param>
    /// <param name="timeout">请求超时时间（秒）</param>
    /// <param name="logger">日志记录器（可选）</param>
    /// <param name="retryOptions">重试选项（可选）</param>
    public RemotePackageSource(
        string name,
        string source,
        string? apiKey = null,
        int timeout = 30,
        ILogger<RemotePackageSource>? logger = null,
        ResiliencePolicies.HttpRetryOptions? retryOptions = null)
        : this(name, source, apiKey, timeout, language: "old8lang", httpClient: null, logger, retryOptions)
    {
    }

    /// <summary>
    /// 远程包源（支持指定语言过滤与外部 HttpClient 注入）
    /// </summary>
    /// <param name="name">包源名称</param>
    /// <param name="source">远程服务器地址</param>
    /// <param name="apiKey">可选的 API 密钥</param>
    /// <param name="timeout">请求超时时间（秒）</param>
    /// <param name="language">语言过滤（默认 old8lang，传 null 表示不限）</param>
    /// <param name="httpClient">可选的自定义 HttpClient（用于测试或工厂复用）</param>
    /// <param name="logger">日志记录器（可选）</param>
    /// <param name="retryOptions">重试选项（可选）</param>
    public RemotePackageSource(
        string name,
        string source,
        string? apiKey,
        int timeout,
        string? language,
        HttpClient? httpClient,
        ILogger<RemotePackageSource>? logger = null,
        ResiliencePolicies.HttpRetryOptions? retryOptions = null)
    {
        Name = name;
        Source = NormalizeBaseUrl(source);
        _baseUrl = Source;
        _language = string.IsNullOrWhiteSpace(language) ? null : language.Trim().ToLowerInvariant();
        _logger = logger ?? NullLogger<RemotePackageSource>.Instance;

        _httpRetryPipeline = ResiliencePolicies.CreateHttpRetryPipeline(retryOptions, _logger);
        _downloadPipeline = ResiliencePolicies.CreateDownloadPipeline(_logger);

        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false
            };
            _httpClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(timeout)
            };
            _ownsHttpClient = true;
        }

        if (!string.IsNullOrEmpty(apiKey))
        {
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", apiKey);
        }

        if (!_httpClient.DefaultRequestHeaders.UserAgent.Any())
        {
            _httpClient.DefaultRequestHeaders.Add("User-Agent", "Old8Lang.PackageManager/1.3.0");
        }

        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
    }

    /// <summary>
    /// 规范化远程包源基地址：移除末尾斜杠以及重复的 /v3 后缀
    /// </summary>
    public static string NormalizeBaseUrl(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return string.Empty;
        }

        var normalized = source.Trim().TrimEnd('/');
        if (normalized.EndsWith("/v3", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^3].TrimEnd('/');
        }

        return normalized;
    }

    /// <summary>
    /// 搜索包
    /// </summary>
    public Task<IEnumerable<Package>> SearchPackagesAsync(string searchTerm, bool includePrerelease = false) =>
        SearchPackagesAsync(searchTerm, includePrerelease, packageType: null);

    /// <summary>
    /// 搜索包（支持按包类型筛选）
    /// </summary>
    public async Task<IEnumerable<Package>> SearchPackagesAsync(
        string searchTerm,
        bool includePrerelease,
        string? packageType)
    {
        _logger.SearchingPackages(Name, searchTerm);

        try
        {
            var url = $"{_baseUrl}/v3/search?q={Uri.EscapeDataString(searchTerm ?? string.Empty)}&prerelease={includePrerelease.ToString().ToLowerInvariant()}";
            if (!string.IsNullOrEmpty(_language))
            {
                url += $"&language={Uri.EscapeDataString(_language)}";
            }

            if (!string.IsNullOrWhiteSpace(packageType))
            {
                url += $"&packageType={Uri.EscapeDataString(PackageTypes.Normalize(packageType))}";
            }

            var response = await _httpRetryPipeline.ExecuteAsync(async ct =>
                await GetWithSameOriginGuardAsync(url, HttpCompletionOption.ResponseContentRead, ct));

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                _logger.HttpRequestFailed(Name, url, statusCode,
                    new PackageSourceNetworkException(
                        $"Search request failed with status code {statusCode}",
                        statusCode, Name, _baseUrl));
                return [];
            }

            var jsonContent = await response.Content.ReadAsStringAsync();
            var searchResponse = JsonSerializer.Deserialize<PackageSearchResponse>(jsonContent, _jsonOptions);

            if (searchResponse?.Data == null)
            {
                _logger.LogWarning("Search response is null or has no data for term '{SearchTerm}' in source '{SourceName}'",
                    searchTerm, Name);
                return [];
            }

            var packages = searchResponse.Data.Select(ToPackage).Where(p => p != null).Cast<Package>().ToList();
            _logger.SearchCompleted(Name, packages.Count);
            return packages;
        }
        catch (HttpRequestException ex)
        {
            _logger.NetworkError(Name, ex);
            throw new PackageSourceNetworkException(
                $"Network error occurred while searching packages in source '{Name}'",
                ex, null, Name, _baseUrl);
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogError(ex, "Search request timed out for term '{SearchTerm}' in source '{SourceName}'",
                searchTerm, Name);
            throw new PackageSourceNetworkException(
                $"Search request timed out in source '{Name}'",
                ex, null, Name, _baseUrl);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse search response for term '{SearchTerm}' in source '{SourceName}'",
                searchTerm, Name);
            throw new PackageParseException(
                $"Failed to parse search response from source '{Name}'", ex);
        }
        catch (Exception ex) when (ex is not PackageManagerException)
        {
            _logger.SearchFailed(Name, searchTerm ?? string.Empty, ex);
            throw new PackageSourceException(
                $"Unexpected error occurred while searching packages in source '{Name}'",
                ex, Name, _baseUrl);
        }
    }

    /// <summary>
    /// 获取包的可用版本
    /// </summary>
    public Task<IEnumerable<string>> GetPackageVersionsAsync(string packageId, bool includePrerelease = false) =>
        GetPackageVersionsAsync(packageId, includePrerelease, packageType: null);

    /// <summary>
    /// 获取包的可用版本（支持按包类型筛选）
    /// </summary>
    public async Task<IEnumerable<string>> GetPackageVersionsAsync(
        string packageId,
        bool includePrerelease,
        string? packageType)
    {
        _logger.LogInformation("Fetching versions for package '{PackageId}' from source '{SourceName}'",
            packageId, Name);

        try
        {
            var queryParts = new List<string>();
            if (!string.IsNullOrEmpty(_language))
            {
                queryParts.Add($"language={Uri.EscapeDataString(_language)}");
            }

            if (!string.IsNullOrWhiteSpace(packageType))
            {
                queryParts.Add($"packageType={Uri.EscapeDataString(PackageTypes.Normalize(packageType))}");
            }

            var url = $"{_baseUrl}/v3/package/{Uri.EscapeDataString(packageId)}" +
                      (queryParts.Count > 0 ? "?" + string.Join("&", queryParts) : string.Empty);

            var response = await _httpRetryPipeline.ExecuteAsync(async ct =>
                await GetWithSameOriginGuardAsync(url, HttpCompletionOption.ResponseContentRead, ct));

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                _logger.LogWarning("Package '{PackageId}' not found in source '{SourceName}'",
                    packageId, Name);
                return [];
            }

            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                var authStatus = (int)response.StatusCode;
                throw new PackageSourceNetworkException(
                    $"Authentication failed (HTTP {authStatus}) while querying package '{packageId}' from source '{Name}'",
                    authStatus, Name, _baseUrl);
            }

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                _logger.HttpRequestFailed(Name, url, statusCode,
                    new PackageSourceNetworkException(
                        $"Get versions request failed with status code {statusCode}",
                        statusCode, Name, _baseUrl));
                return [];
            }

            var jsonContent = await response.Content.ReadAsStringAsync();
            var packageResponse = JsonSerializer.Deserialize<PackageDetailResponse>(jsonContent, _jsonOptions);

            if (packageResponse != null &&
                !string.IsNullOrWhiteSpace(packageType) &&
                !string.Equals(PackageTypes.Normalize(packageResponse.PackageType), PackageTypes.Normalize(packageType),
                    StringComparison.OrdinalIgnoreCase))
            {
                return [];
            }

            if (packageResponse?.Versions == null || packageResponse.Versions.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(packageResponse?.Version) &&
                    (includePrerelease || !packageResponse.IsPrerelease))
                {
                    return [packageResponse.Version];
                }

                _logger.LogWarning("Version response is null or has no versions for package '{PackageId}' in source '{SourceName}'",
                    packageId, Name);
                return [];
            }

            var versions = packageResponse.Versions
                .Where(v => includePrerelease || !v.IsPrerelease)
                .Where(v => string.IsNullOrWhiteSpace(packageType) ||
                            string.Equals(PackageTypes.Normalize(v.PackageType), PackageTypes.Normalize(packageType),
                                StringComparison.OrdinalIgnoreCase))
                .Select(v => v.Version)
                .ToList();

            _logger.LogInformation("Found {Count} versions for package '{PackageId}' in source '{SourceName}'",
                versions.Count, packageId, Name);
            return versions;
        }
        catch (PackageManagerException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.NetworkError(Name, ex);
            throw new PackageSourceNetworkException(
                $"Network error occurred while fetching versions for package '{packageId}' in source '{Name}'",
                ex, null, Name, _baseUrl);
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogError(ex, "Get versions request timed out for package '{PackageId}' in source '{SourceName}'",
                packageId, Name);
            throw new PackageSourceNetworkException(
                $"Get versions request timed out for package '{packageId}' in source '{Name}'",
                ex, null, Name, _baseUrl);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse versions response for package '{PackageId}' in source '{SourceName}'",
                packageId, Name);
            throw new PackageParseException(
                $"Failed to parse versions response for package '{packageId}' from source '{Name}'", ex);
        }
        catch (Exception ex) when (ex is not PackageManagerException)
        {
            _logger.LogError(ex, "Unexpected error while getting versions for package '{PackageId}' in source '{SourceName}'",
                packageId, Name);
            throw new PackageSourceException(
                $"Unexpected error occurred while getting versions for package '{packageId}' in source '{Name}'",
                ex, Name, _baseUrl);
        }
    }

    /// <summary>
    /// 下载包
    /// </summary>
    public async Task<Stream> DownloadPackageAsync(string packageId, string version)
    {
        _logger.DownloadingPackage(Name, packageId, version);

        try
        {
            var url = $"{_baseUrl}/v3/package/{Uri.EscapeDataString(packageId)}/{Uri.EscapeDataString(version)}/download";
            var response = await _downloadPipeline.ExecuteAsync(async ct =>
                await GetWithSameOriginGuardAsync(url, HttpCompletionOption.ResponseHeadersRead, ct));

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                var notFoundEx = new PackageNotFoundException(packageId, version);
                _logger.LogWarning(notFoundEx, "Package '{PackageId}' version '{Version}' not found in source '{SourceName}'",
                    packageId, version, Name);
                throw notFoundEx;
            }

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                var networkEx = new PackageSourceNetworkException(
                    $"Failed to download package '{packageId}' version '{version}' from source '{Name}'. Status: {response.StatusCode}",
                    statusCode, Name, _baseUrl);
                _logger.HttpRequestFailed(Name, url, statusCode, networkEx);
                throw networkEx;
            }

            var stream = await response.Content.ReadAsStreamAsync();
            var contentLength = response.Content.Headers.ContentLength ?? 0;
            _logger.DownloadCompleted(packageId, version, contentLength);

            return stream;
        }
        catch (PackageNotFoundException)
        {
            throw;
        }
        catch (PackageSourceNetworkException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.NetworkError(Name, ex);
            throw new PackageSourceNetworkException(
                $"Network error occurred while downloading package '{packageId}' version '{version}' from source '{Name}'",
                ex, null, Name, _baseUrl);
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogError(ex, "Download request timed out for package '{PackageId}' version '{Version}' in source '{SourceName}'",
                packageId, version, Name);
            throw new PackageSourceNetworkException(
                $"Download request timed out for package '{packageId}' version '{version}' in source '{Name}'",
                ex, null, Name, _baseUrl);
        }
        catch (Exception ex) when (ex is not PackageManagerException)
        {
            _logger.LogError(ex, "Unexpected error while downloading package '{PackageId}' version '{Version}' from source '{SourceName}'",
                packageId, version, Name);
            throw new PackageSourceException(
                $"Failed to download package '{packageId}' version '{version}' from source '{Name}': {ex.Message}",
                ex, Name, _baseUrl);
        }
    }

    /// <summary>
    /// 只下载原始归档字节到指定隔离文件（不解包），同时计算 SHA-256 摘要并阻止跨源重定向与超限下载
    /// </summary>
    public async Task<PackageDownloadResult> DownloadPackageToFileAsync(
        string packageId,
        string version,
        string destinationFilePath,
        long maxBytes = 50L * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        _logger.DownloadingPackage(Name, packageId, version);

        try
        {
            var url = $"{_baseUrl}/v3/package/{Uri.EscapeDataString(packageId)}/{Uri.EscapeDataString(version)}/download";
            using var response = await _downloadPipeline.ExecuteAsync(async ct =>
                await GetWithSameOriginGuardAsync(url, HttpCompletionOption.ResponseHeadersRead, ct),
                cancellationToken);

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new PackageNotFoundException(packageId, version);
            }

            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                var authStatus = (int)response.StatusCode;
                throw new PackageSourceNetworkException(
                    $"Authentication failed (HTTP {authStatus}) while downloading package '{packageId}@{version}' from source '{Name}'",
                    authStatus, Name, _baseUrl);
            }

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                throw new PackageSourceNetworkException(
                    $"Failed to download package '{packageId}' version '{version}' from source '{Name}'. Status: {response.StatusCode}",
                    statusCode, Name, _baseUrl);
            }

            if (response.Content.Headers.ContentLength is long declaredLength && declaredLength > maxBytes)
            {
                throw new PackageSourceException(
                    $"Package archive '{packageId}@{version}' size ({declaredLength} bytes) exceeds download limit ({maxBytes} bytes).",
                    Name, _baseUrl);
            }

            var destDir = Path.GetDirectoryName(destinationFilePath);
            if (!string.IsNullOrEmpty(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            long totalWritten = 0;
            using var sha256 = System.Security.Cryptography.IncrementalHash.CreateHash(
                System.Security.Cryptography.HashAlgorithmName.SHA256);

            await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var fileStream = new FileStream(destinationFilePath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                int bytesRead;
                while ((bytesRead = await remoteStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    totalWritten += bytesRead;
                    if (totalWritten > maxBytes)
                    {
                        throw new PackageSourceException(
                            $"Package archive '{packageId}@{version}' exceeded download limit ({maxBytes} bytes).",
                            Name, _baseUrl);
                    }

                    sha256.AppendData(buffer.AsSpan(0, bytesRead));
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                }
            }

            var hashBytes = sha256.GetHashAndReset();
            var headerPackageType = response.Headers.TryGetValues("X-Package-Type", out var ptValues)
                ? ptValues.FirstOrDefault()
                : null;
            var headerChecksum = response.Headers.TryGetValues("X-Package-Checksum", out var csValues)
                ? csValues.FirstOrDefault()
                : null;

            return new PackageDownloadResult
            {
                FilePath = destinationFilePath,
                Size = totalWritten,
                Sha256Hex = Convert.ToHexString(hashBytes).ToLowerInvariant(),
                Sha256Base64 = Convert.ToBase64String(hashBytes),
                HeaderPackageType = headerPackageType,
                HeaderChecksum = headerChecksum
            };
        }
        catch (PackageManagerException)
        {
            TryDeletePartialFile(destinationFilePath);
            throw;
        }
        catch (HttpRequestException ex)
        {
            TryDeletePartialFile(destinationFilePath);
            _logger.NetworkError(Name, ex);
            throw new PackageSourceNetworkException(
                $"Network error occurred while downloading package '{packageId}' version '{version}' from source '{Name}'",
                ex, null, Name, _baseUrl);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            TryDeletePartialFile(destinationFilePath);
            throw new PackageSourceNetworkException(
                $"Download request timed out for package '{packageId}' version '{version}' in source '{Name}'",
                ex, null, Name, _baseUrl);
        }
        catch (Exception ex) when (ex is not PackageManagerException)
        {
            TryDeletePartialFile(destinationFilePath);
            throw new PackageSourceException(
                $"Failed to download package '{packageId}' version '{version}' from source '{Name}': {ex.Message}",
                ex, Name, _baseUrl);
        }
    }

    /// <summary>
    /// 在解包前获取指定包的原始签名文件（GET /v3/package/{id}/{version}/signature）；未签名返回 null
    /// </summary>
    public async Task<PackageSignature?> GetPackageSignatureAsync(
        string packageId,
        string version,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"{_baseUrl}/v3/package/{Uri.EscapeDataString(packageId)}/{Uri.EscapeDataString(version)}/signature";
            using var response = await _httpRetryPipeline.ExecuteAsync(async ct =>
                await GetWithSameOriginGuardAsync(url, HttpCompletionOption.ResponseContentRead, ct),
                cancellationToken);

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                var authStatus = (int)response.StatusCode;
                throw new PackageSourceNetworkException(
                    $"Authentication failed (HTTP {authStatus}) while fetching signature for '{packageId}@{version}' from source '{Name}'",
                    authStatus, Name, _baseUrl);
            }

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                throw new PackageSourceNetworkException(
                    $"Failed to fetch signature for '{packageId}@{version}' from source '{Name}'. Status: {response.StatusCode}",
                    statusCode, Name, _baseUrl);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            return JsonSerializer.Deserialize<PackageSignature>(json, _jsonOptions);
        }
        catch (PackageManagerException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.NetworkError(Name, ex);
            throw new PackageSourceNetworkException(
                $"Network error occurred while fetching signature for '{packageId}@{version}' from source '{Name}'",
                ex, null, Name, _baseUrl);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PackageSourceNetworkException(
                $"Signature request timed out for '{packageId}@{version}' in source '{Name}'",
                ex, null, Name, _baseUrl);
        }
        catch (JsonException ex)
        {
            throw new PackageParseException(
                $"Failed to parse signature response for '{packageId}@{version}' from source '{Name}'", ex);
        }
    }

    /// <summary>
    /// 获取包元数据
    /// </summary>
    public Task<Package?> GetPackageMetadataAsync(string packageId, string version) =>
        GetPackageMetadataAsync(packageId, version, packageType: null);

    /// <summary>
    /// 获取包元数据（支持按包类型筛选）
    /// </summary>
    public async Task<Package?> GetPackageMetadataAsync(string packageId, string version, string? packageType)
    {
        _logger.LogDebug("Fetching metadata for package '{PackageId}' version '{Version}' from source '{SourceName}'",
            packageId, version, Name);

        try
        {
            var url = $"{_baseUrl}/v3/package/{Uri.EscapeDataString(packageId)}?version={Uri.EscapeDataString(version)}";
            if (!string.IsNullOrEmpty(_language))
            {
                url += $"&language={Uri.EscapeDataString(_language)}";
            }

            if (!string.IsNullOrWhiteSpace(packageType))
            {
                url += $"&packageType={Uri.EscapeDataString(PackageTypes.Normalize(packageType))}";
            }

            var response = await _httpRetryPipeline.ExecuteAsync(async ct =>
                await GetWithSameOriginGuardAsync(url, HttpCompletionOption.ResponseContentRead, ct));

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                _logger.LogDebug("Package '{PackageId}' version '{Version}' not found in source '{SourceName}'",
                    packageId, version, Name);
                return null;
            }

            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                var authStatus = (int)response.StatusCode;
                throw new PackageSourceNetworkException(
                    $"Authentication failed (HTTP {authStatus}) while fetching metadata for '{packageId}@{version}' from source '{Name}'",
                    authStatus, Name, _baseUrl);
            }

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                _logger.HttpRequestFailed(Name, url, statusCode,
                    new PackageSourceNetworkException(
                        $"Get metadata request failed with status code {statusCode}",
                        statusCode, Name, _baseUrl));
                return null;
            }

            var jsonContent = await response.Content.ReadAsStringAsync();
            var packageResponse = JsonSerializer.Deserialize<PackageDetailResponse>(jsonContent, _jsonOptions);

            if (packageResponse == null)
            {
                _logger.LogWarning("Metadata response is null for package '{PackageId}' version '{Version}' in source '{SourceName}'",
                    packageId, version, Name);
                return null;
            }

            _logger.LogDebug("Successfully fetched metadata for package '{PackageId}' version '{Version}' from source '{SourceName}'",
                packageId, version, Name);
            return ToPackage(packageResponse);
        }
        catch (PackageManagerException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Network error while fetching metadata for package '{PackageId}' version '{Version}' in source '{SourceName}'",
                packageId, version, Name);
            return null;
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogWarning(ex, "Get metadata request timed out for package '{PackageId}' version '{Version}' in source '{SourceName}'",
                packageId, version, Name);
            return null;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse metadata response for package '{PackageId}' version '{Version}' in source '{SourceName}'",
                packageId, version, Name);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while getting metadata for package '{PackageId}' version '{Version}' in source '{SourceName}'",
                packageId, version, Name);
            return null;
        }
    }

    /// <summary>
    /// 上传并发布 .o8pkg 包文件到远程服务器（POST /v3/package）
    /// </summary>
    public async Task<PackagePublishResult> PublishPackageAsync(
        string packageFilePath,
        PackagePublishOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(packageFilePath))
        {
            throw new FileNotFoundException($"Package file not found: {packageFilePath}", packageFilePath);
        }

        options ??= new PackagePublishOptions();
        var url = $"{_baseUrl}/v3/package";

        using var formData = new MultipartFormDataContent();

        await using var packageStream = File.OpenRead(packageFilePath);
        var packageContent = new StreamContent(packageStream);
        packageContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        formData.Add(packageContent, "PackageFile", Path.GetFileName(packageFilePath));

        FileStream? signatureStream = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(options.SignatureFilePath) && File.Exists(options.SignatureFilePath))
            {
                signatureStream = File.OpenRead(options.SignatureFilePath);
                var sigContent = new StreamContent(signatureStream);
                sigContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                formData.Add(sigContent, "SignatureFile", Path.GetFileName(options.SignatureFilePath));
            }

            formData.Add(new StringContent(options.Language ?? _language ?? "old8lang"), "Language");

            if (!string.IsNullOrWhiteSpace(options.PackageType))
                formData.Add(new StringContent(PackageTypes.Normalize(options.PackageType)), "PackageType");

            if (!string.IsNullOrWhiteSpace(options.Author))
                formData.Add(new StringContent(options.Author), "Author");

            if (!string.IsNullOrWhiteSpace(options.Description))
                formData.Add(new StringContent(options.Description), "Description");

            if (!string.IsNullOrWhiteSpace(options.License))
                formData.Add(new StringContent(options.License), "License");

            if (!string.IsNullOrWhiteSpace(options.ProjectUrl))
                formData.Add(new StringContent(options.ProjectUrl), "ProjectUrl");

            formData.Add(new StringContent(options.IsPrerelease.ToString().ToLowerInvariant()), "IsPrerelease");

            if (options.Tags is { Count: > 0 })
            {
                foreach (var tag in options.Tags)
                {
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        formData.Add(new StringContent(tag), "Tags");
                    }
                }
            }

            var response = await _httpClient.PostAsync(url, formData, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var errorMessage = ExtractErrorMessage(body) ?? $"Upload failed with status code {(int)response.StatusCode}";
                return new PackagePublishResult
                {
                    Success = false,
                    StatusCode = (int)response.StatusCode,
                    Message = errorMessage
                };
            }

            var detail = JsonSerializer.Deserialize<PackageDetailResponse>(body, _jsonOptions);
            return new PackagePublishResult
            {
                Success = true,
                StatusCode = (int)response.StatusCode,
                PackageId = detail?.PackageId ?? string.Empty,
                Version = detail?.Version ?? string.Empty,
                PackageType = PackageTypes.Normalize(detail?.PackageType ?? options.PackageType),
                Checksum = detail?.Checksum ?? string.Empty,
                Message = detail != null
                    ? $"Published {detail.PackageId}@{detail.Version} successfully."
                    : "Package published successfully."
            };
        }
        catch (HttpRequestException ex)
        {
            _logger.NetworkError(Name, ex);
            throw new PackageSourceNetworkException(
                $"Network error occurred while publishing package to source '{Name}'",
                ex, null, Name, _baseUrl);
        }
        finally
        {
            if (signatureStream != null)
            {
                await signatureStream.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// 从远程服务器删除指定版本的包（DELETE /v3/package/{id}/{version}）
    /// </summary>
    public async Task<bool> DeletePackageAsync(
        string packageId,
        string version,
        CancellationToken cancellationToken = default)
    {
        var url = $"{_baseUrl}/v3/package/{Uri.EscapeDataString(packageId)}/{Uri.EscapeDataString(version)}";

        try
        {
            var response = await _httpClient.DeleteAsync(url, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException ex)
        {
            _logger.NetworkError(Name, ex);
            throw new PackageSourceNetworkException(
                $"Network error occurred while deleting package '{packageId}@{version}' from source '{Name}'",
                ex, null, Name, _baseUrl);
        }
    }

    /// <summary>
    /// 测试连接
    /// </summary>
    public async Task<bool> TestConnectionAsync()
    {
        try
        {
            _logger.LogDebug("Testing connection to source '{SourceName}' at '{BaseUrl}'", Name, _baseUrl);
            var response = await _httpRetryPipeline.ExecuteAsync(async ct =>
                await _httpClient.GetAsync($"{_baseUrl}/v3/index.json", ct));
            var success = response.IsSuccessStatusCode;

            if (success)
            {
                _logger.LogInformation("Successfully connected to source '{SourceName}'", Name);
            }
            else
            {
                _logger.LogWarning("Connection test failed for source '{SourceName}', status code: {StatusCode}",
                    Name, response.StatusCode);
            }

            return success;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Network error during connection test for source '{SourceName}'", Name);
            return false;
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogWarning(ex, "Connection test timed out for source '{SourceName}'", Name);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error during connection test for source '{SourceName}'", Name);
            return false;
        }
    }

    /// <summary>
    /// 释放资源
    /// </summary>
    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    #region 私有方法

    private async Task<HttpResponseMessage> GetWithSameOriginGuardAsync(
        string url,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        const int maxRedirects = 3;
        var currentUri = new Uri(url, UriKind.Absolute);
        var baseUri = new Uri(_baseUrl, UriKind.Absolute);

        for (int hop = 0; hop <= maxRedirects; hop++)
        {
            var response = await _httpClient.GetAsync(currentUri, completionOption, cancellationToken);

            // 若外部注入的 HttpClient 自动跟随了重定向，仍核验最终请求 URI 是否同源
            var finalUri = response.RequestMessage?.RequestUri;
            if (finalUri != null && !IsSameOrigin(baseUri, finalUri))
            {
                response.Dispose();
                throw new PackageSourceNetworkException(
                    $"Refused cross-origin redirect from '{baseUri.GetLeftPart(UriPartial.Authority)}' to '{finalUri.GetLeftPart(UriPartial.Authority)}'.",
                    (int)response.StatusCode, Name, _baseUrl);
            }

            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location != null)
            {
                var nextUri = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(currentUri, response.Headers.Location);
                var statusCode = (int)response.StatusCode;
                response.Dispose();

                if (!IsSameOrigin(baseUri, nextUri))
                {
                    throw new PackageSourceNetworkException(
                        $"Refused cross-origin redirect from '{baseUri.GetLeftPart(UriPartial.Authority)}' to '{nextUri.GetLeftPart(UriPartial.Authority)}'.",
                        statusCode, Name, _baseUrl);
                }

                if (hop == maxRedirects)
                {
                    throw new PackageSourceNetworkException(
                        $"Too many redirects while requesting '{url}' from source '{Name}'.",
                        statusCode, Name, _baseUrl);
                }

                currentUri = nextUri;
                continue;
            }

            return response;
        }

        throw new PackageSourceNetworkException($"Redirect limit exceeded for '{url}'.", null, Name, _baseUrl);
    }

    private static bool IsSameOrigin(Uri expectedBase, Uri target)
    {
        return string.Equals(expectedBase.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(expectedBase.Host, target.Host, StringComparison.OrdinalIgnoreCase) &&
               expectedBase.Port == target.Port;
    }

    private static void TryDeletePartialFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // ignore cleanup error
        }
    }

    private static string? ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name.Equals("message", StringComparison.OrdinalIgnoreCase) &&
                        prop.Value.ValueKind == JsonValueKind.String)
                    {
                        return prop.Value.GetString();
                    }
                }
            }
        }
        catch
        {
            // 非 JSON 错误体直接返回原文
        }

        return body.Length > 300 ? body[..300] : body;
    }

    private static Package? ToPackage(PackageSearchResult? result)
    {
        if (result == null) return null;

        return new Package
        {
            Id = result.PackageId,
            Version = result.Version,
            PackageType = PackageTypes.Normalize(result.PackageType),
            Description = result.Description,
            Author = result.Author,
            Tags = result.Tags,
            PublishedAt = result.PublishedAt,
            Size = 0,
            Checksum = string.Empty,
            FilePath = string.Empty,
            Dependencies = new List<PackageDependency>()
        };
    }

    private static Package? ToPackage(PackageDetailResponse? response)
    {
        if (response == null) return null;

        return new Package
        {
            Id = response.PackageId,
            Version = response.Version,
            PackageType = PackageTypes.Normalize(response.PackageType),
            Description = response.Description,
            Author = response.Author,
            Tags = response.Tags,
            PublishedAt = response.PublishedAt,
            Size = response.Size,
            Checksum = response.Checksum,
            IsSigned = response.IsSigned,
            SignedBy = response.SignedBy,
            SignedAt = response.SignedAt,
            FilePath = string.Empty,
            Dependencies = response.Dependencies.Select(d => new PackageDependency
            {
                PackageId = d.PackageId,
                VersionRange = d.VersionRange,
                IsRequired = d.IsRequired
            }).ToList()
        };
    }

    #endregion
}

#region 响应模型

/// <summary>
/// 包搜索结果
/// </summary>
[Serializable]
public class PackageSearchResult
{
    /// <summary>
    /// 包标识符
    /// </summary>
    public string PackageId { get; set; } = string.Empty;

    /// <summary>
    /// 包版本
    /// </summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// 包语言
    /// </summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>
    /// 包类型（library 或 template）
    /// </summary>
    public string PackageType { get; set; } = PackageTypes.Library;

    /// <summary>
    /// 包描述
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// 包作者
    /// </summary>
    public string Author { get; set; } = string.Empty;

    /// <summary>
    /// 包标签
    /// </summary>
    public List<string> Tags { get; set; } = new();

    /// <summary>
    /// 发布时间
    /// </summary>
    public DateTime PublishedAt { get; set; }

    /// <summary>
    /// 下载计数
    /// </summary>
    public long DownloadCount { get; set; }

    /// <summary>
    /// 是否为预发布版本
    /// </summary>
    public bool IsPrerelease { get; set; }
}

/// <summary>
/// 包搜索响应
/// </summary>
[Serializable]
public class PackageSearchResponse
{
    /// <summary>
    /// 总命中数
    /// </summary>
    public int TotalHits { get; set; }

    /// <summary>
    /// 搜索结果数据
    /// </summary>
    public List<PackageSearchResult> Data { get; set; } = [];
}

/// <summary>
/// 包详细信息响应
/// </summary>
[Serializable]
public class PackageDetailResponse
{
    /// <summary>
    /// 包标识符
    /// </summary>
    public string PackageId { get; set; } = string.Empty;

    /// <summary>
    /// 包版本
    /// </summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// 包语言
    /// </summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>
    /// 包类型（library 或 template）
    /// </summary>
    public string PackageType { get; set; } = PackageTypes.Library;

    /// <summary>
    /// 包描述
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// 包作者
    /// </summary>
    public string Author { get; set; } = string.Empty;

    /// <summary>
    /// 包许可证
    /// </summary>
    public string License { get; set; } = string.Empty;

    /// <summary>
    /// 包项目网址
    /// </summary>
    public string ProjectUrl { get; set; } = string.Empty;

    /// <summary>
    /// 包标签
    /// </summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// 包依赖项
    /// </summary>
    public List<PackageDependency> Dependencies { get; set; } = [];

    /// <summary>
    /// 包外部依赖项
    /// </summary>
    public List<ExternalDependencyInfo> ExternalDependencies { get; set; } = [];

    /// <summary>
    /// 包语言元数据
    /// </summary>
    public Dictionary<string, string> LanguageMetadata { get; set; } = new();

    /// <summary>
    /// 包发布时间
    /// </summary>
    public DateTime PublishedAt { get; set; }

    /// <summary>
    /// 包更新时间
    /// </summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// 包下载计数
    /// </summary>
    public long DownloadCount { get; set; }

    /// <summary>
    /// 包大小
    /// </summary>
    public long Size { get; set; }

    /// <summary>
    /// 包校验和
    /// </summary>
    public string Checksum { get; set; } = string.Empty;

    /// <summary>
    /// 包是否已列出
    /// </summary>
    public bool IsListed { get; set; }

    /// <summary>
    /// 包是否为预发布版本
    /// </summary>
    public bool IsPrerelease { get; set; }

    /// <summary>
    /// 是否已签名
    /// </summary>
    public bool IsSigned { get; set; }

    /// <summary>
    /// 签名者标识
    /// </summary>
    public string? SignedBy { get; set; }

    /// <summary>
    /// 签名时间
    /// </summary>
    public DateTimeOffset? SignedAt { get; set; }

    /// <summary>
    /// 包版本信息
    /// </summary>
    public List<PackageVersionInfo> Versions { get; set; } = [];
}

/// <summary>
/// 包版本信息
/// </summary>
[Serializable]
public class PackageVersionInfo
{
    /// <summary>
    /// 包版本
    /// </summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// 包类型（library 或 template）
    /// </summary>
    public string PackageType { get; set; } = PackageTypes.Library;

    /// <summary>
    /// 包发布时间
    /// </summary>
    public DateTime PublishedAt { get; set; }

    /// <summary>
    /// 包下载计数
    /// </summary>
    public long DownloadCount { get; set; }

    /// <summary>
    /// 包是否为预发布版本
    /// </summary>
    public bool IsPrerelease { get; set; }

    /// <summary>
    /// 包校验和
    /// </summary>
    public string Checksum { get; set; } = string.Empty;

    /// <summary>
    /// 包大小
    /// </summary>
    public long Size { get; set; }
}

/// <summary>
/// 外部依赖信息
/// </summary>
[Serializable]
public class ExternalDependencyInfo
{
    /// <summary>
    /// 依赖类型
    /// </summary>
    public string DependencyType { get; set; } = string.Empty;

    /// <summary>
    /// 包标识符
    /// </summary>
    public string PackageName { get; set; } = string.Empty;

    /// <summary>
    /// 包版本范围
    /// </summary>
    public string VersionSpec { get; set; } = string.Empty;

    /// <summary>
    /// 包索引网址
    /// </summary>
    public string IndexUrl { get; set; } = string.Empty;

    /// <summary>
    /// 额外的索引网址
    /// </summary>
    public string ExtraIndexUrl { get; set; } = string.Empty;

    /// <summary>
    /// 是否为开发依赖
    /// </summary>
    public bool IsDevDependency { get; set; }
}

/// <summary>
/// 隔离下载原始包归档的结果（不自动解包）
/// </summary>
public sealed record PackageDownloadResult
{
    /// <summary>
    /// 下载保存的本地文件路径
    /// </summary>
    public required string FilePath { get; init; }

    /// <summary>
    /// 实际下载字节数
    /// </summary>
    public required long Size { get; init; }

    /// <summary>
    /// 下载内容的 SHA-256 十六进制小写摘要
    /// </summary>
    public required string Sha256Hex { get; init; }

    /// <summary>
    /// 下载内容的 SHA-256 Base64 摘要
    /// </summary>
    public required string Sha256Base64 { get; init; }

    /// <summary>
    /// 服务端响应头声明的包类型（X-Package-Type，可选）
    /// </summary>
    public string? HeaderPackageType { get; init; }

    /// <summary>
    /// 服务端响应头声明的校验和（X-Package-Checksum，可选）
    /// </summary>
    public string? HeaderChecksum { get; init; }
}

#endregion
