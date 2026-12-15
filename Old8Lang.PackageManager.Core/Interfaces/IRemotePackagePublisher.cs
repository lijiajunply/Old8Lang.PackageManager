namespace Old8Lang.PackageManager.Core.Interfaces;

/// <summary>
/// 远程包发布接口（对接 Old8Lang.PackageManager.Server）
/// </summary>
public interface IRemotePackagePublisher
{
    /// <summary>
    /// 上传并发布 .o8pkg 包文件到远程服务器
    /// </summary>
    /// <param name="packageFilePath">.o8pkg 包文件路径</param>
    /// <param name="options">发布附加元数据与签名选项</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>发布结果</returns>
    Task<PackagePublishResult> PublishPackageAsync(
        string packageFilePath,
        PackagePublishOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 从远程服务器删除指定版本的包
    /// </summary>
    /// <param name="packageId">包 ID</param>
    /// <param name="version">包版本</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>是否删除成功</returns>
    Task<bool> DeletePackageAsync(
        string packageId,
        string version,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 远程包发布选项
/// </summary>
public class PackagePublishOptions
{
    /// <summary>
    /// 包语言标识（默认为 old8lang）
    /// </summary>
    public string Language { get; set; } = "old8lang";

    /// <summary>
    /// 包类型（library 或 template，默认不指定时由服务端按归档内容自动推断）
    /// </summary>
    public string? PackageType { get; set; }

    /// <summary>
    /// 作者信息（可选，覆盖包内元数据）
    /// </summary>
    public string? Author { get; set; }

    /// <summary>
    /// 包描述（可选，覆盖包内元数据）
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// 许可证（可选）
    /// </summary>
    public string? License { get; set; }

    /// <summary>
    /// 项目主页 URL（可选）
    /// </summary>
    public string? ProjectUrl { get; set; }

    /// <summary>
    /// 标签列表（可选）
    /// </summary>
    public List<string>? Tags { get; set; }

    /// <summary>
    /// 是否为预发布版本
    /// </summary>
    public bool IsPrerelease { get; set; }

    /// <summary>
    /// 可选的包签名文件路径（.o8pkg.sig）
    /// </summary>
    public string? SignatureFilePath { get; set; }
}

/// <summary>
/// 远程包发布结果
/// </summary>
public class PackagePublishResult
{
    /// <summary>
    /// 是否发布成功
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// 包 ID
    /// </summary>
    public string PackageId { get; set; } = string.Empty;

    /// <summary>
    /// 包版本
    /// </summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// 包类型（library 或 template）
    /// </summary>
    public string PackageType { get; set; } = Models.PackageTypes.Library;

    /// <summary>
    /// 校验和
    /// </summary>
    public string Checksum { get; set; } = string.Empty;

    /// <summary>
    /// HTTP 状态码
    /// </summary>
    public int StatusCode { get; set; }

    /// <summary>
    /// 结果消息
    /// </summary>
    public string Message { get; set; } = string.Empty;
}
