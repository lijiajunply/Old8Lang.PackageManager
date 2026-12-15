namespace Old8Lang.PackageManager.Core.Models;

/// <summary>
/// 包类型常量（用于区分普通库包与项目模板包）
/// </summary>
public static class PackageTypes
{
    /// <summary>
    /// 普通代码库/项目依赖包（o8package.json / package.json）
    /// </summary>
    public const string Library = "library";

    /// <summary>
    /// 项目模板包（o8templates.json）
    /// </summary>
    public const string Template = "template";

    /// <summary>
    /// 规范化包类型字符串；为空时默认返回 library
    /// </summary>
    public static string Normalize(string? packageType)
    {
        if (string.IsNullOrWhiteSpace(packageType))
        {
            return Library;
        }

        return packageType.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// 判断是否为受支持的包类型
    /// </summary>
    public static bool IsValid(string? packageType)
    {
        var normalized = Normalize(packageType);
        return normalized is Library or Template;
    }
}

/// <summary>
/// 表示一个 Old8Lang 包
/// </summary>
[Serializable]
public class Package
{
    /// <summary>
    /// 包的唯一标识符
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 包版本
    /// </summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// 包类型（library 或 template，默认 library）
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
    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// 依赖包列表
    /// </summary>
    public List<PackageDependency> Dependencies { get; set; } = [];

    /// <summary>
    /// 包文件路径
    /// </summary>
    public string FilePath { get; set; } = string.Empty;

    /// <summary>
    /// 包校验和
    /// </summary>
    public string Checksum { get; set; } = string.Empty;

    /// <summary>
    /// 发布时间
    /// </summary>
    public DateTime PublishedAt { get; set; }

    /// <summary>
    /// 包大小（字节）
    /// </summary>
    public long Size { get; set; }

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
}

/// <summary>
/// 包依赖关系
/// </summary>
[Serializable]
public class PackageDependency
{
    /// <summary>
    /// 依赖包ID
    /// </summary>
    public string PackageId { get; set; } = string.Empty;

    /// <summary>
    /// 版本范围
    /// </summary>
    public string VersionRange { get; set; } = string.Empty;

    /// <summary>
    /// 是否为必需依赖
    /// </summary>
    public bool IsRequired { get; set; } = true;
}