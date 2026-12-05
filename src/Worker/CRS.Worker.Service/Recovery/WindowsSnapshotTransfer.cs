using System.Buffers.Binary;
using System.Security.Cryptography;
using CRS.Common.Integrity;
using CRS.IO;
using static CRS.Worker.Service.WindowsSnapshotFormat;

namespace CRS.Worker.Service;

/// <summary>Windows 冷备的有界认证传输格式。文件路径仅来自已认证并通过白名单的清单。</summary>
internal static class WindowsSnapshotTransfer
{
    internal const string Extension = ".crsw";
    internal const int BlockSize = 256 * 1024;
    private const long MaxPlaintextBytes = 16L * 1024 * 1024 * 1024;
    private const int HeaderSize = 56;
    private const int TagSize = 16;
    private static ReadOnlySpan<byte> Magic => "CRSXFER1"u8;
    private static ReadOnlySpan<byte> Domain => "CRS.Worker.Service/recovery-transfer/v1"u8;

    private enum Frame : byte { Length = 1, Manifest = 2, Envelope = 3, File = 4, End = 5 }

    internal static void Write(Stream output, string data, byte[] manifest, byte[] envelope, Guid bundleId, string sourceRelease,
        ReadOnlySpan<byte> recoverySecret, CancellationToken token)
    {
        ValidateIdentity(bundleId, sourceRelease, recoverySecret);
        if (manifest.Length is 0 or > MaxManifestBytes || envelope.Length != ServiceKeyRecoveryEnvelope.Size)
            throw new InvalidDataException("传输包元数据长度无效。");
        var files = ReadManifest(manifest, bundleId, sourceRelease);
        using var key = ServiceKeyRecoveryEnvelope.Open(envelope, recoverySecret, bundleId, SHA256.HashData(manifest));
        var header = new byte[HeaderSize];
        Magic.CopyTo(header);
        bundleId.TryWriteBytes(header.AsSpan(8, 16));
        RandomNumberGenerator.Fill(header.AsSpan(24, 32));
        token.ThrowIfCancellationRequested();
        output.Write(header);
        using var frames = new Frames(output, header, sourceRelease, recoverySecret, token);
        frames.WriteLength(manifest.Length);
        frames.WriteMetadata(Frame.Manifest, manifest);
        frames.WriteMetadata(Frame.Envelope, envelope);

        var remaining = MaxPlaintextBytes - manifest.Length - envelope.Length;
        foreach (var (relative, digest) in files.OrderBy(file => file.Key, StringComparer.Ordinal))
        {
            var path = PhysicalPathGuard.Child(data, relative);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var length = Reserve(input.Length, ref remaining);
            frames.WriteLength(length);
            frames.WriteFile(input, length, digest);
            if (input.ReadByte() != -1) throw new InvalidDataException("冷备文件在加密期间改变。");
        }
        frames.Write(Frame.End, []);
    }

    // 调用者创建独立私有空目录，持有该目录，且负责失败或正常结束后的递归清理。
    internal static void Extract(Stream input, string scratch, Guid expectedId, string sourceRelease, ReadOnlySpan<byte> recoverySecret,
        CancellationToken token)
    {
        ValidateIdentity(expectedId, sourceRelease, recoverySecret);
        scratch = PhysicalPathGuard.RejectLinks(scratch);
        if (Directory.EnumerateFileSystemEntries(scratch).Any())
            throw new InvalidDataException("接收工作目录必须为空。");
        token.ThrowIfCancellationRequested();
        var header = new byte[HeaderSize];
        input.ReadExactly(header);
        if (!header.AsSpan(0, 8).SequenceEqual(Magic) || new Guid(header.AsSpan(8, 16)) != expectedId)
            throw new InvalidDataException("传输包格式或身份不符。");

        using var frames = new Frames(input, header, sourceRelease, recoverySecret, token);
        var manifestLength = frames.ReadLength();
        if (manifestLength is < 1 or > MaxManifestBytes) throw new InvalidDataException("传输包清单长度无效。");
        var manifest = frames.ReadMetadata(Frame.Manifest, (int)manifestLength);
        var envelope = frames.ReadMetadata(Frame.Envelope, ServiceKeyRecoveryEnvelope.Size);
        using var key = ServiceKeyRecoveryEnvelope.Open(envelope, recoverySecret, expectedId, SHA256.HashData(manifest));
        var files = ReadManifest(manifest, expectedId, sourceRelease);
        var data = PrivateDirectory(PhysicalPathGuard.Child(scratch, "data"));
        var remaining = MaxPlaintextBytes - manifest.Length - envelope.Length;
        foreach (var (relative, digest) in files.OrderBy(file => file.Key, StringComparer.Ordinal))
        {
            var length = Reserve(frames.ReadLength(), ref remaining);
            var path = PhysicalPathGuard.Child(data, relative);
            var parts = relative.Split('/');
            var parent = data;
            foreach (var part in parts.AsSpan(0, parts.Length - 1))
                parent = PrivateDirectory(PhysicalPathGuard.Child(parent, part));
            using var output = PrivateFile(path);
            frames.ReadFile(output, length, digest);
            output.Flush(flushToDisk: true);
        }
        frames.Read(Frame.End, []);
        if (input.ReadByte() != -1) throw new InvalidDataException("传输包结束标记之后仍有数据。");
        WriteMetadata(PhysicalPathGuard.Child(scratch, Manifest), manifest);
        WriteMetadata(PhysicalPathGuard.Child(scratch, Envelope), envelope);
    }

    private static void ValidateIdentity(Guid bundleId, string sourceRelease, ReadOnlySpan<byte> secret)
    {
        if (bundleId == Guid.Empty || !ContentFingerprint.IsSha256Hex(sourceRelease) || secret.Length != 32)
            throw new ArgumentException("缺少有效的传输包标识、发行指纹或恢复秘密。");
    }

    private static long Reserve(long length, ref long remaining)
    {
        if (length < 0 || length > remaining) throw new InvalidDataException("传输包数据总量超出限制。");
        remaining -= length;
        return length;
    }

    private static string PrivateDirectory(string path) => OperatingSystem.IsLinux()
        ? Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName
        : Directory.CreateDirectory(path).FullName;

    private static FileStream PrivateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    private static void WriteMetadata(string path, byte[] bytes)
    {
        using var output = PrivateFile(path);
        output.Write(bytes);
        output.Flush(flushToDisk: true);
    }

    private sealed class Frames : IDisposable
    {
        private readonly Stream stream;
        private readonly AesGcm cipher;
        private readonly CancellationToken token;
        private readonly byte[] aad;
        private readonly byte[] buffer = new byte[BlockSize];
        private readonly byte[] encrypted = new byte[BlockSize];
        private ulong counter;

        internal Frames(Stream stream, byte[] header, string sourceRelease, ReadOnlySpan<byte> recoverySecret, CancellationToken token)
        {
            this.stream = stream;
            this.token = token;
            aad = new byte[HeaderSize + 32 + 8 + 1];
            header.CopyTo(aad, 0);
            Convert.FromHexString(sourceRelease).CopyTo(aad, HeaderSize);
            Span<byte> key = stackalloc byte[32];
            try
            {
                HKDF.DeriveKey(HashAlgorithmName.SHA256, recoverySecret, key, header.AsSpan(24, 32), Domain);
                cipher = new AesGcm(key, TagSize);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }

        internal void WriteLength(long length)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, length);
            Write(Frame.Length, bytes);
        }

        internal long ReadLength()
        {
            Span<byte> bytes = stackalloc byte[8];
            Read(Frame.Length, bytes);
            return BinaryPrimitives.ReadInt64LittleEndian(bytes);
        }

        internal void WriteMetadata(Frame kind, byte[] bytes)
        {
            for (var offset = 0; offset < bytes.Length; offset += BlockSize)
                Write(kind, bytes.AsSpan(offset, Math.Min(BlockSize, bytes.Length - offset)));
        }

        internal byte[] ReadMetadata(Frame kind, int length)
        {
            var bytes = new byte[length];
            for (var offset = 0; offset < length; offset += BlockSize)
                Read(kind, bytes.AsSpan(offset, Math.Min(BlockSize, length - offset)));
            return bytes;
        }

        internal void WriteFile(Stream input, long length, string digest)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (length > 0)
            {
                token.ThrowIfCancellationRequested();
                var block = buffer.AsSpan(0, (int)Math.Min(length, BlockSize));
                input.ReadExactly(block);
                hash.AppendData(block);
                Write(Frame.File, block);
                length -= block.Length;
            }
            RequireDigest(hash, digest);
        }

        internal void ReadFile(Stream output, long length, string digest)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (length > 0)
            {
                var block = buffer.AsSpan(0, (int)Math.Min(length, BlockSize));
                Read(Frame.File, block);
                hash.AppendData(block);
                output.Write(block);
                length -= block.Length;
            }
            RequireDigest(hash, digest);
        }

        private static void RequireDigest(IncrementalHash hash, string digest)
        {
            if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(digest)))
                throw new InvalidDataException("传输内容与已认证清单不符。");
        }

        internal void Write(Frame kind, ReadOnlySpan<byte> plaintext)
        {
            Span<byte> nonce = stackalloc byte[12];
            Span<byte> tag = stackalloc byte[TagSize];
            Advance(kind, nonce);
            var ciphertext = encrypted.AsSpan(0, plaintext.Length);
            cipher.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            stream.Write(ciphertext);
            stream.Write(tag);
        }

        internal void Read(Frame kind, Span<byte> plaintext)
        {
            Span<byte> nonce = stackalloc byte[12];
            Span<byte> tag = stackalloc byte[TagSize];
            Advance(kind, nonce);
            var ciphertext = encrypted.AsSpan(0, plaintext.Length);
            stream.ReadExactly(ciphertext);
            stream.ReadExactly(tag);
            cipher.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        }

        private void Advance(Frame kind, Span<byte> nonce)
        {
            token.ThrowIfCancellationRequested();
            // 随机盐为每次传输派生独立的 AES 密钥，同一传输中序号永不复用。
            nonce.Clear();
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
            BinaryPrimitives.WriteUInt64BigEndian(aad.AsSpan(HeaderSize + 32, 8), counter);
            aad[^1] = (byte)kind;
            counter = checked(counter + 1);
        }

        public void Dispose()
        {
            cipher.Dispose();
            CryptographicOperations.ZeroMemory(buffer);
        }
    }
}
