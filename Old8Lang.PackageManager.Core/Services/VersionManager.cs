using Old8Lang.PackageManager.Core.Interfaces;

namespace Old8Lang.PackageManager.Core.Services;

/// <summary>
/// 版本管理器 - 处理版本比较和语义化版本范围
/// </summary>
public class VersionManager
{
    /// <summary>
    /// 比较两个版本字符串
    /// </summary>
    /// <returns>-1 if version1 &lt; version2, 0 if equal, 1 if version1 &gt; version2</returns>
    public int CompareVersions(string version1, string version2)
    {
        var v1 = ParseVersion(version1);
        var v2 = ParseVersion(version2);

        if (v1.Major != v2.Major)
            return v1.Major.CompareTo(v2.Major);

        if (v1.Minor != v2.Minor)
            return v1.Minor.CompareTo(v2.Minor);

        if (v1.Patch != v2.Patch)
            return v1.Patch.CompareTo(v2.Patch);

        if (v1.IsPrerelease && !v2.IsPrerelease)
            return -1;

        if (!v1.IsPrerelease && v2.IsPrerelease)
            return 1;

        if (v1.IsPrerelease && v2.IsPrerelease)
        {
            return string.Compare(v1.Prerelease, v2.Prerelease, StringComparison.OrdinalIgnoreCase);
        }

        return 0;
    }

    /// <summary>
    /// 检查版本是否在指定范围内
    /// </summary>
    public bool IsVersionInRange(string version, string versionRange)
    {
        return IsVersionInRange(version, versionRange, includePrerelease: false);
    }

    /// <summary>
    /// 检查版本是否在指定范围内
    /// </summary>
    public bool IsVersionInRange(string version, string versionRange, bool includePrerelease)
    {
        if (string.IsNullOrWhiteSpace(version))
            return false;

        var targetVersion = ParseVersion(version);
        var trimmedRange = versionRange?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(trimmedRange) || trimmedRange == "*" ||
            trimmedRange.Equals("latest", StringComparison.OrdinalIgnoreCase))
        {
            return includePrerelease || !targetVersion.IsPrerelease;
        }

        // 显式指定了预发布版本时允许匹配预发布版本
        var rangeMentionsPrerelease = RangeMentionsPrerelease(trimmedRange);
        if (targetVersion.IsPrerelease && !includePrerelease && !rangeMentionsPrerelease)
        {
            return false;
        }

        var range = ParseVersionRange(trimmedRange);

        if (!string.IsNullOrEmpty(range.MinVersion))
        {
            var minComparison = CompareVersions(version, range.MinVersion);
            if (range.IncludeMinVersion ? minComparison < 0 : minComparison <= 0)
                return false;
        }

        if (!string.IsNullOrEmpty(range.MaxVersion))
        {
            var maxComparison = CompareVersions(version, range.MaxVersion);
            if (range.IncludeMaxVersion ? maxComparison > 0 : maxComparison >= 0)
                return false;
        }

        return true;
    }

    /// <summary>
    /// 获取范围内的最新版本
    /// </summary>
    public string? GetLatestVersionInRange(IEnumerable<string> versions, string versionRange)
    {
        return GetLatestVersionInRange(versions, versionRange, includePrerelease: false);
    }

    /// <summary>
    /// 获取范围内的最新版本
    /// </summary>
    public string? GetLatestVersionInRange(IEnumerable<string> versions, string versionRange, bool includePrerelease)
    {
        return versions
            .Where(v => IsVersionInRange(v, versionRange, includePrerelease))
            .OrderByDescending(v => v, new VersionComparer())
            .FirstOrDefault();
    }

    /// <summary>
    /// 解析版本字符串为结构化版本
    /// </summary>
    public SemanticVersion ParseVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return new SemanticVersion();

        var cleaned = version.Trim();
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
        {
            cleaned = cleaned[1..];
        }

        // 忽略 build metadata (+...)
        var plusIndex = cleaned.IndexOf('+');
        if (plusIndex >= 0)
        {
            cleaned = cleaned[..plusIndex];
        }

        var parts = cleaned.Split('-', 2);
        var versionPart = parts[0];
        var prereleasePart = parts.Length > 1 ? parts[1] : string.Empty;

        var versionNumbers = versionPart.Split('.');
        var semanticVersion = new SemanticVersion
        {
            IsPrerelease = !string.IsNullOrEmpty(prereleasePart),
            Prerelease = prereleasePart
        };

        if (versionNumbers.Length > 0 && int.TryParse(versionNumbers[0], out var major))
            semanticVersion.Major = major;

        if (versionNumbers.Length > 1 && int.TryParse(versionNumbers[1], out var minor))
            semanticVersion.Minor = minor;

        if (versionNumbers.Length > 2 && int.TryParse(versionNumbers[2], out var patch))
            semanticVersion.Patch = patch;

        return semanticVersion;
    }

    /// <summary>
    /// 解析版本范围字符串（支持 *, ^, ~, >=, &lt;=, &gt;, &lt;, x.y.*, min-max, 精确版本）
    /// </summary>
    public VersionRange ParseVersionRange(string versionRange)
    {
        var range = new VersionRange();

        if (string.IsNullOrWhiteSpace(versionRange))
            return range;

        versionRange = versionRange.Trim();

        if (versionRange == "*" || versionRange.Equals("latest", StringComparison.OrdinalIgnoreCase))
        {
            return range;
        }

        // 兼容版本范围: ^1.2.3 -> >=1.2.3 <2.0.0; ^0.2.3 -> >=0.2.3 <0.3.0; ^0.0.3 -> >=0.0.3 <0.0.4
        if (versionRange.StartsWith('^'))
        {
            var baseVer = ParseVersion(versionRange[1..]);
            range.MinVersion = baseVer.ToString();
            range.IncludeMinVersion = true;
            range.IncludeMaxVersion = false;

            if (baseVer.Major > 0)
            {
                range.MaxVersion = $"{baseVer.Major + 1}.0.0";
            }
            else if (baseVer.Minor > 0)
            {
                range.MaxVersion = $"0.{baseVer.Minor + 1}.0";
            }
            else
            {
                range.MaxVersion = $"0.0.{baseVer.Patch + 1}";
            }

            return range;
        }

        // 次版本兼容范围: ~1.2.3 -> >=1.2.3 <1.3.0
        if (versionRange.StartsWith('~'))
        {
            var baseVer = ParseVersion(versionRange[1..]);
            range.MinVersion = baseVer.ToString();
            range.IncludeMinVersion = true;
            range.MaxVersion = $"{baseVer.Major}.{baseVer.Minor + 1}.0";
            range.IncludeMaxVersion = false;
            return range;
        }

        // 处理通配符版本 (例如: "1.2.*" 或 "1.*")
        if (versionRange.EndsWith(".*", StringComparison.Ordinal))
        {
            var baseText = versionRange[..^2];
            var segments = baseText.Split('.');
            if (segments.Length == 1 && int.TryParse(segments[0], out var major))
            {
                range.MinVersion = $"{major}.0.0";
                range.IncludeMinVersion = true;
                range.MaxVersion = $"{major + 1}.0.0";
                range.IncludeMaxVersion = false;
            }
            else if (segments.Length >= 2 &&
                     int.TryParse(segments[0], out major) &&
                     int.TryParse(segments[1], out var minor))
            {
                range.MinVersion = $"{major}.{minor}.0";
                range.IncludeMinVersion = true;
                range.MaxVersion = $"{major}.{minor + 1}.0";
                range.IncludeMaxVersion = false;
            }
            else
            {
                range.MinVersion = baseText;
                range.MaxVersion = baseText + ".999";
                range.IncludeMinVersion = true;
                range.IncludeMaxVersion = true;
            }

            return range;
        }

        // 处理比较版本 (例如: ">=1.2.0")
        if (versionRange.StartsWith(">=", StringComparison.Ordinal))
        {
            range.MinVersion = versionRange[2..].Trim();
            range.IncludeMinVersion = true;
            return range;
        }

        if (versionRange.StartsWith('>') )
        {
            range.MinVersion = versionRange[1..].Trim();
            range.IncludeMinVersion = false;
            return range;
        }

        if (versionRange.StartsWith("<=", StringComparison.Ordinal))
        {
            range.MaxVersion = versionRange[2..].Trim();
            range.IncludeMaxVersion = true;
            return range;
        }

        if (versionRange.StartsWith('<'))
        {
            range.MaxVersion = versionRange[1..].Trim();
            range.IncludeMaxVersion = false;
            return range;
        }

        // 处理区间范围版本 (例如: "1.2.0-2.0.0" 或 "1.2.0 - 2.0.0")，注意区分预发布版本如 "1.0.0-alpha.1"
        if (TrySplitRangeBounds(versionRange, out var minBound, out var maxBound))
        {
            range.MinVersion = minBound;
            range.MaxVersion = maxBound;
            range.IncludeMinVersion = true;
            range.IncludeMaxVersion = true;
            return range;
        }

        // 处理精确版本
        range.MinVersion = versionRange;
        range.MaxVersion = versionRange;
        range.IncludeMinVersion = true;
        range.IncludeMaxVersion = true;
        return range;
    }

    private static bool TrySplitRangeBounds(string versionRange, out string minBound, out string maxBound)
    {
        minBound = string.Empty;
        maxBound = string.Empty;

        // 优先识别带空格的连字符 "1.0.0-alpha - 2.0.0"
        var spacedIndex = versionRange.IndexOf(" - ", StringComparison.Ordinal);
        if (spacedIndex > 0)
        {
            minBound = versionRange[..spacedIndex].Trim();
            maxBound = versionRange[(spacedIndex + 3)..].Trim();
            return !string.IsNullOrEmpty(minBound) && !string.IsNullOrEmpty(maxBound);
        }

        // 紧贴连字符 "1.0.0-2.0.0"：只有右侧以数字开头且含 '.' 才视为版本区间（避免误把 1.0.0-alpha.1 当区间）
        var dashIndex = versionRange.IndexOf('-');
        if (dashIndex > 0 && dashIndex < versionRange.Length - 1)
        {
            var left = versionRange[..dashIndex].Trim();
            var right = versionRange[(dashIndex + 1)..].Trim();
            if (right.Length > 0 && char.IsDigit(right[0]) && right.Contains('.'))
            {
                minBound = left;
                maxBound = right;
                return true;
            }
        }

        return false;
    }

    private static bool RangeMentionsPrerelease(string trimmedRange)
    {
        if (!trimmedRange.Contains('-'))
            return false;

        // 纯区间 "1.0.0-2.0.0" 不算提及预发布
        if (TrySplitRangeBounds(trimmedRange, out var left, out var right))
        {
            return left.Contains('-') || right.Contains('-');
        }

        return true;
    }
}

/// <summary>
/// 语义化版本
/// </summary>
public class SemanticVersion
{
    /// <summary>
    /// 主版本
    /// </summary>
    public int Major { get; set; }

    /// <summary>
    /// 次要版本
    /// </summary>
    public int Minor { get; set; }

    /// <summary>
    /// 补丁版本
    /// </summary>
    public int Patch { get; set; }

    /// <summary>
    /// 是否为预发布版本
    /// </summary>
    public bool IsPrerelease { get; set; }

    /// <summary>
    /// 预发布版本
    /// </summary>
    public string Prerelease { get; set; } = string.Empty;

    /// <summary>
    /// 转换为字符串
    /// </summary>
    public override string ToString()
    {
        var version = $"{Major}.{Minor}.{Patch}";
        if (IsPrerelease && !string.IsNullOrEmpty(Prerelease))
        {
            version += $"-{Prerelease}";
        }

        return version;
    }
}

/// <summary>
/// 版本比较器
/// </summary>
public class VersionComparer : IComparer<string>
{
    private readonly VersionManager _versionManager;

    /// <summary>
    /// 构造函数
    /// </summary>
    public VersionComparer()
    {
        _versionManager = new VersionManager();
    }

    /// <summary>
    /// 比较版本
    /// </summary>
    public int Compare(string? x, string? y)
    {
        if (x == null && y == null) return 0;
        if (x == null) return -1;
        if (y == null) return 1;

        return _versionManager.CompareVersions(x, y);
    }
}
