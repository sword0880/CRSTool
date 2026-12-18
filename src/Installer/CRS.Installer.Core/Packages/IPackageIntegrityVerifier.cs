namespace CRS.Installer.Core.Packages;

/// <summary>统一的包内容完整性校验契约；格式、清单与兼容性由各产品验证器负责。</summary>
public interface IPackageIntegrityVerifier
{
    PackageIntegrityResult Verify(Stream content, string expectedSha256, long maximumBytes);
}

public sealed record PackageIntegrityResult(bool IsValid, long Length, string ActualSha256, string? Error);

/// <summary>对已打开的只读流执行长度和 SHA-256 校验；不代表发布者身份认证。</summary>
public sealed class Sha256PackageIntegrityVerifier : IPackageIntegrityVerifier
{
    public PackageIntegrityResult Verify(Stream content, string expectedSha256, long maximumBytes)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!content.CanRead || !content.CanSeek)
            throw new ArgumentException("Package content stream must be readable and seekable.", nameof(content));
        if (maximumBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if (expectedSha256.Length != 64 || !expectedSha256.All(char.IsAsciiHexDigit))
            return new(false, content.Length, string.Empty, "Trusted SHA-256 digest is malformed.");

        var originalPosition = content.Position;
        try
        {
            var length = content.Length;
            if (length <= 0 || length > maximumBytes)
                return new(false, length, string.Empty, "Package length is empty or exceeds the configured limit.");

            content.Position = 0;
            var actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content));
            var expected = Convert.FromHexString(expectedSha256);
            var actualBytes = Convert.FromHexString(actual);
            var valid = System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expected, actualBytes);
            return new(valid, length, actual, valid ? null : "Package SHA-256 does not match the trusted digest.");
        }
        finally
        {
            content.Position = Math.Min(originalPosition, content.Length);
        }
    }
}
