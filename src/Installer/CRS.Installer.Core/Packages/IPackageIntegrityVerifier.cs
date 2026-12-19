using System.Security.Cryptography;

namespace CRS.Installer.Core.Packages;

/// <summary>统一的包内容完整性校验契约；格式、清单与兼容性由各产品验证器负责。</summary>
public interface IPackageIntegrityVerifier
{
    PackageIntegrityResult Verify(Stream content, string expectedSha256, long maximumBytes, bool allowEmpty = false);
    Task<PackageIntegrityResult> VerifyAsync(Stream content, string expectedSha256, long maximumBytes,
        CancellationToken cancellationToken = default, bool allowEmpty = false);
}

public sealed record PackageIntegrityResult(bool IsValid, long Length, string ActualSha256, string? Error);

/// <summary>对已打开的只读流执行长度和 SHA-256 校验；不代表发布者身份认证。</summary>
public sealed class Sha256PackageIntegrityVerifier : IPackageIntegrityVerifier
{
    public PackageIntegrityResult Verify(Stream content, string expectedSha256, long maximumBytes, bool allowEmpty = false)
    {
        var invalid = Validate(content, expectedSha256, maximumBytes, allowEmpty);
        if (invalid is not null) return invalid;
        var originalPosition = content.Position;
        try
        {
            var length = content.Length;
            content.Position = 0;
            return Compare(length, SHA256.HashData(content), expectedSha256);
        }
        finally { content.Position = Math.Min(originalPosition, content.Length); }
    }

    public async Task<PackageIntegrityResult> VerifyAsync(Stream content, string expectedSha256, long maximumBytes,
        CancellationToken cancellationToken = default, bool allowEmpty = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var invalid = Validate(content, expectedSha256, maximumBytes, allowEmpty);
        if (invalid is not null) return invalid;
        var originalPosition = content.Position;
        try
        {
            var length = content.Length;
            content.Position = 0;
            var actual = await SHA256.HashDataAsync(content, cancellationToken).ConfigureAwait(false);
            return Compare(length, actual, expectedSha256);
        }
        finally { content.Position = Math.Min(originalPosition, content.Length); }
    }

    private static PackageIntegrityResult? Validate(Stream content, string expectedSha256, long maximumBytes, bool allowEmpty)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!content.CanRead || !content.CanSeek)
            throw new ArgumentException("Package content stream must be readable and seekable.", nameof(content));
        if (maximumBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if (expectedSha256 is not { Length: 64 } || !expectedSha256.All(char.IsAsciiHexDigit))
            return new(false, content.Length, string.Empty, "Trusted SHA-256 digest is malformed.");
        if ((!allowEmpty && content.Length == 0) || content.Length > maximumBytes)
            return new(false, content.Length, string.Empty, "Package length is empty or exceeds the configured limit.");
        return null;
    }

    private static PackageIntegrityResult Compare(long length, byte[] actual, string expectedSha256)
    {
        var valid = CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expectedSha256), actual);
        return new(valid, length, Convert.ToHexString(actual),
            valid ? null : "Package SHA-256 does not match the trusted digest.");
    }
}
