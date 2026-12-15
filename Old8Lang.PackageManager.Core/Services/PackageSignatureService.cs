using Old8Lang.PackageManager.Core.Models;
using Old8Lang.PackageManager.Core.Interfaces;
using Old8Lang.PackageManager.Core.Exceptions;
using Old8Lang.PackageManager.Core.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Old8Lang.PackageManager.Core.Services;

/// <summary>
/// 包签名服务实现
/// </summary>
public class PackageSignatureService : IPackageSignatureService
{
    private const string DefaultHashAlgorithm = "SHA256";
    private const int DefaultRsaKeySize = 2048;
    private readonly ILogger<PackageSignatureService> _logger;

    /// <summary>
    /// 包签名服务
    /// </summary>
    /// <param name="logger">日志记录器（可选）</param>
    public PackageSignatureService(ILogger<PackageSignatureService>? logger = null)
    {
        _logger = logger ?? NullLogger<PackageSignatureService>.Instance;
    }

    /// <summary>
    /// 签名包
    /// </summary>
    /// <param name="packagePath">包路径</param>
    /// <param name="certificate">证书</param>
    /// <returns>包签名</returns>
    /// <exception cref="PackageNotFoundException">文件未找到</exception>
    /// <exception cref="PackageSignatureException">签名失败</exception>
    public async Task<PackageSignature> SignPackageAsync(string packagePath, X509Certificate2 certificate)
    {
        _logger.LogInformation("Signing package at path '{PackagePath}'", packagePath);

        if (!File.Exists(packagePath))
        {
            var ex = new PackageNotFoundException(Path.GetFileNameWithoutExtension(packagePath), null,
                new FileNotFoundException($"Package file not found: {packagePath}", packagePath));
            _logger.LogError(ex, "Package file not found at '{PackagePath}'", packagePath);
            throw ex;
        }

        if (!certificate.HasPrivateKey)
        {
            var ex = new PackageSignatureException(
                "Certificate does not contain a private key",
                Path.GetFileNameWithoutExtension(packagePath));
            _logger.LogError(ex, "Certificate does not contain private key");
            throw ex;
        }

        try
        {
            // 计算包哈希
            await using var stream = File.OpenRead(packagePath);
            var packageHash = await SHA256.HashDataAsync(stream);

            // 使用 RSA 私钥签名
            using var rsa = certificate.GetRSAPrivateKey();
            if (rsa == null)
            {
                throw new PackageSignatureException(
                    "Unable to get RSA private key from certificate",
                    Path.GetFileNameWithoutExtension(packagePath));
            }

            var signatureBytes = rsa.SignData(packageHash, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            // 构建签名信息
            var signature = new PackageSignature
            {
                Algorithm = $"RSA-{DefaultHashAlgorithm}",
                SignatureData = Convert.ToBase64String(signatureBytes),
                Timestamp = DateTimeOffset.UtcNow,
                PackageHash = Convert.ToBase64String(packageHash),
                HashAlgorithm = DefaultHashAlgorithm,
                Signer = new SignerInfo
                {
                    CertificateThumbprint = certificate.Thumbprint,
                    PublicKey = certificate.ExportCertificatePem(),
                    Name = certificate.GetNameInfo(X509NameType.SimpleName, false),
                    Email = certificate.GetNameInfo(X509NameType.EmailName, false),
                    NotBefore = certificate.NotBefore,
                    NotAfter = certificate.NotAfter
                }
            };

            _logger.LogInformation("Successfully signed package '{PackagePath}' with certificate '{Thumbprint}'",
                packagePath, certificate.Thumbprint);
            return signature;
        }
        catch (PackageSignatureException)
        {
            throw;
        }
        catch (CryptographicException ex)
        {
            var signEx = new PackageSignatureException(
                $"Cryptographic error while signing package: {ex.Message}",
                ex, Path.GetFileNameWithoutExtension(packagePath));
            _logger.LogError(signEx, "Cryptographic error while signing package '{PackagePath}'", packagePath);
            throw signEx;
        }
        catch (Exception ex)
        {
            var signEx = new PackageSignatureException(
                $"Failed to sign package: {ex.Message}",
                ex, Path.GetFileNameWithoutExtension(packagePath));
            _logger.LogError(signEx, "Unexpected error while signing package '{PackagePath}'", packagePath);
            throw signEx;
        }
    }

    /// <summary>
    /// 验证签名
    /// </summary>
    /// <param name="packagePath">包路径</param>
    /// <param name="signature">签名信息</param>
    /// <returns>是否验证通过</returns>
    /// <exception cref="PackageNotFoundException">包文件未找到</exception>
    public async Task<bool> VerifySignatureAsync(string packagePath, PackageSignature signature)
    {
        var packageId = Path.GetFileNameWithoutExtension(packagePath);
        _logger.VerifyingSignature(packageId, signature.Version ?? "unknown");

        if (!File.Exists(packagePath))
        {
            var ex = new PackageNotFoundException(packageId, null,
                new FileNotFoundException($"Package file not found: {packagePath}", packagePath));
            _logger.LogError(ex, "Package file not found at '{PackagePath}'", packagePath);
            throw ex;
        }

        try
        {
            var (isValid, _, _) = await VerifyCryptographicSignatureCoreAsync(packagePath, signature);
            if (isValid)
            {
                _logger.SignatureValid(packageId, signature.Version ?? "unknown", signature.Signer.Name ?? "Unknown");
            }
            else
            {
                _logger.SignatureInvalid(packageId, signature.Version ?? "unknown",
                    new PackageSignatureException("Signature verification failed", packageId, signature.Version));
            }

            return isValid;
        }
        catch (CryptographicException ex)
        {
            _logger.LogError(ex, "Cryptographic error while verifying signature for '{PackagePath}'", packagePath);
            return false;
        }
        catch (FormatException ex)
        {
            _logger.LogError(ex, "Invalid signature format for '{PackagePath}'", packagePath);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while verifying signature for '{PackagePath}'", packagePath);
            return false;
        }
    }

    /// <summary>
    /// 验证包签名并核验发布者信任（不以包自带证书本身作为信任依据）
    /// </summary>
    public async Task<SignatureVerificationResult> VerifySignatureWithTrustAsync(
        string packagePath,
        PackageSignature signature,
        IReadOnlyCollection<string>? trustedThumbprints,
        bool allowCertificateChainTrust = false)
    {
        if (!File.Exists(packagePath))
        {
            return SignatureVerificationResult.Failure($"包文件不存在: {packagePath}");
        }

        if (signature == null || signature.Signer == null)
        {
            return SignatureVerificationResult.Failure("签名信息缺失或格式无效。");
        }

        try
        {
            var (isCryptoValid, errorMessage, cert) = await VerifyCryptographicSignatureCoreAsync(packagePath, signature);
            using (cert)
            {
                if (!isCryptoValid || cert == null)
                {
                    return SignatureVerificationResult.Failure(errorMessage ?? "包签名密码学验证失败。");
                }

                // 验证证书有效期（以真实 X509 证书为准，不轻信 JSON 中声明的时间）
                var now = DateTimeOffset.UtcNow;
                if (now < cert.NotBefore.ToUniversalTime())
                {
                    return SignatureVerificationResult.Failure("签名证书尚未生效。");
                }

                if (now > cert.NotAfter.ToUniversalTime())
                {
                    return SignatureVerificationResult.Failure("签名证书已过期。");
                }

                // 核验发布者信任：匹配预配的受信任指纹（SHA-256 或 SHA-1）或通过系统证书链
                var actualSha1 = NormalizeThumbprint(cert.Thumbprint);
                var actualSha256 = NormalizeThumbprint(cert.GetCertHashString(HashAlgorithmName.SHA256));

                var isTrustedByPin = trustedThumbprints is { Count: > 0 } &&
                                     trustedThumbprints
                                         .Select(NormalizeThumbprint)
                                         .Where(t => !string.IsNullOrEmpty(t))
                                         .Any(t => string.Equals(t, actualSha256, StringComparison.OrdinalIgnoreCase) ||
                                                   string.Equals(t, actualSha1, StringComparison.OrdinalIgnoreCase));

                var isTrustedByChain = false;
                if (!isTrustedByPin && allowCertificateChainTrust)
                {
                    using var chain = new X509Chain();
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
                    isTrustedByChain = chain.Build(cert);
                }

                if (!isTrustedByPin && !isTrustedByChain)
                {
                    return new SignatureVerificationResult
                    {
                        IsValid = false,
                        IsTrusted = false,
                        Signature = signature,
                        Message = $"签名有效但发布者不受信任（证书 SHA256 指纹: {actualSha256}）。请将受信任发布者指纹配置到 ~/.old8lang/config.json 的 trustedTemplatePublishers 或环境变量 OLD8LANG_TRUSTED_TEMPLATE_PUBLISHERS。"
                    };
                }

                return SignatureVerificationResult.Success(signature, isTrusted: true);
            }
        }
        catch (CryptographicException ex)
        {
            return SignatureVerificationResult.Failure($"签名证书或加密数据无效: {ex.Message}");
        }
        catch (FormatException ex)
        {
            return SignatureVerificationResult.Failure($"签名数据编码格式无效: {ex.Message}");
        }
        catch (Exception ex)
        {
            return SignatureVerificationResult.Failure($"验证包签名时发生错误: {ex.Message}");
        }
    }

    /// <summary>
    /// 规范化证书指纹（去除空格、冒号、连字符并转为大写）
    /// </summary>
    public static string NormalizeThumbprint(string? thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return string.Empty;
        }

        return thumbprint
            .Trim()
            .Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();
    }

    private static async Task<(bool IsValid, string? Error, X509Certificate2? Certificate)> VerifyCryptographicSignatureCoreAsync(
        string packagePath,
        PackageSignature signature)
    {
        var hashAlgName = signature.HashAlgorithm?.ToUpperInvariant() switch
        {
            "SHA256" => HashAlgorithmName.SHA256,
            "SHA512" => HashAlgorithmName.SHA512,
            _ => default
        };

        if (hashAlgName == default)
        {
            return (false, $"不支持的签名哈希算法: '{signature.HashAlgorithm}'。", null);
        }

        // 计算包原始字节哈希
        await using var stream = File.OpenRead(packagePath);
        var packageHash = hashAlgName == HashAlgorithmName.SHA512
            ? await SHA512.HashDataAsync(stream)
            : await SHA256.HashDataAsync(stream);
        var packageHashBase64 = Convert.ToBase64String(packageHash);

        if (!string.Equals(signature.PackageHash, packageHashBase64, StringComparison.Ordinal))
        {
            return (false, "包内容哈希与签名记录不匹配，包文件可能已被篡改。", null);
        }

        if (string.IsNullOrWhiteSpace(signature.Signer?.PublicKey))
        {
            return (false, "签名缺少签名者公钥证书。", null);
        }

        var cert = X509Certificate2.CreateFromPem(signature.Signer.PublicKey);

        // 防止签名 JSON 中的 CertificateThumbprint 字段与实际公钥证书不符
        var declaredThumbprint = NormalizeThumbprint(signature.Signer.CertificateThumbprint);
        var actualSha1 = NormalizeThumbprint(cert.Thumbprint);
        var actualSha256 = NormalizeThumbprint(cert.GetCertHashString(HashAlgorithmName.SHA256));
        if (!string.IsNullOrEmpty(declaredThumbprint) &&
            !string.Equals(declaredThumbprint, actualSha1, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(declaredThumbprint, actualSha256, StringComparison.OrdinalIgnoreCase))
        {
            cert.Dispose();
            return (false, "签名声明的证书指纹与签名证书不匹配。", null);
        }

        using var rsa = cert.GetRSAPublicKey();
        if (rsa == null)
        {
            cert.Dispose();
            return (false, "无法从签名证书提取 RSA 公钥。", null);
        }

        var signatureBytes = Convert.FromBase64String(signature.SignatureData);
        var isValid = rsa.VerifyData(packageHash, signatureBytes, hashAlgName, RSASignaturePadding.Pkcs1);
        if (!isValid)
        {
            cert.Dispose();
            return (false, "RSA 签名验证失败。", null);
        }

        return (true, null, cert);
    }

    /// <inheritdoc/>
    public async Task<PackageSignature?> ReadSignatureAsync(string signatureFilePath)
    {
        if (!File.Exists(signatureFilePath))
        {
            _logger.LogDebug("Signature file not found at '{SignatureFilePath}'", signatureFilePath);
            return null;
        }

        try
        {
            var signatureJson = await File.ReadAllTextAsync(signatureFilePath);
            var signature = JsonSerializer.Deserialize<PackageSignature>(signatureJson);
            _logger.LogDebug("Successfully read signature from '{SignatureFilePath}'", signatureFilePath);
            return signature;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse signature file '{SignatureFilePath}'", signatureFilePath);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error reading signature file '{SignatureFilePath}'", signatureFilePath);
            return null;
        }
    }

    /// <summary>
    /// 写入签名
    /// </summary>
    /// <param name="signature">签名信息</param>
    /// <param name="signatureFilePath">签名文件路径</param>
    public async Task WriteSignatureAsync(PackageSignature signature, string signatureFilePath)
    {
        try
        {
            var signatureJson = JsonSerializer.Serialize(signature, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            await File.WriteAllTextAsync(signatureFilePath, signatureJson);
            _logger.LogInformation("Successfully wrote signature to '{SignatureFilePath}'", signatureFilePath);
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "IO error while writing signature to '{SignatureFilePath}'", signatureFilePath);
            throw new PackageSignatureException(
                $"Failed to write signature file: {ex.Message}", ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while writing signature to '{SignatureFilePath}'", signatureFilePath);
            throw new PackageSignatureException(
                $"Failed to write signature file: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// 生成自签名证书
    /// </summary>
    /// <param name="subjectName"></param>
    /// <param name="email"></param>
    /// <param name="validityYears"></param>
    /// <returns></returns>
    public X509Certificate2 GenerateSelfSignedCertificate(string subjectName, string? email = null,
        int validityYears = 5)
    {
        using var rsa = RSA.Create(DefaultRsaKeySize);

        var distinguishedName = string.IsNullOrEmpty(email)
            ? $"CN={subjectName}"
            : $"CN={subjectName}, E={email}";

        var request = new CertificateRequest(
            distinguishedName,
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                true));

        var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(validityYears));

        return certificate;
    }

    /// <inheritdoc/>
    public async Task<X509Certificate2> LoadCertificateAsync(string certPath, string? password = null)
    {
        if (!File.Exists(certPath))
        {
            throw new FileNotFoundException($"Certificate file not found: {certPath}", certPath);
        }

        var certBytes = await File.ReadAllBytesAsync(certPath);

        return string.IsNullOrEmpty(password)
            ? X509CertificateLoader.LoadCertificate(certBytes)
            : X509CertificateLoader.LoadPkcs12(certBytes, password);
    }

    /// <summary>
    /// 导出证书
    /// </summary>
    /// <param name="certificate"></param>
    /// <param name="outputPath"></param>
    /// <param name="password"></param>
    public async Task ExportCertificateAsync(X509Certificate2 certificate, string outputPath, string? password = null)
    {
        var exportBytes = string.IsNullOrEmpty(password)
            ? certificate.Export(X509ContentType.Cert)
            : certificate.Export(X509ContentType.Pfx, password);

        await File.WriteAllBytesAsync(outputPath, exportBytes);
    }

    /// <summary>
    /// 获取证书信息
    /// </summary>
    /// <param name="certificate"></param>
    /// <returns></returns>
    public string GetCertificateInfo(X509Certificate2 certificate)
    {
        var status = certificate.NotAfter < DateTime.UtcNow ? "EXPIRED" : "Valid";

        return $@"Certificate Information:
Subject: {certificate.Subject}
Issuer: {certificate.Issuer}
Thumbprint: {certificate.Thumbprint}
Valid From: {certificate.NotBefore:yyyy-MM-dd HH:mm:ss}
Valid Until: {certificate.NotAfter:yyyy-MM-dd HH:mm:ss}
Has Private Key: {certificate.HasPrivateKey}
Status: {status}";
    }
}