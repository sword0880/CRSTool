using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;

namespace CRS.DesktopClient.Services;

/// <summary>校验桌面发行签名并更新开始菜单快捷方式。</summary>
internal static class DesktopUpdateVerifier
{
    internal static async Task VerifyManifestAsync(
        string directory, string expectedPublisherSha256, CancellationToken cancellationToken)
    {
        if (!IsSha256(expectedPublisherSha256))
            throw new InvalidDataException("未配置有效的桌面发布者 SHA-256 指纹。");

        var manifestPath = Path.Combine(directory, "SHA256SUMS.txt");
        var signaturePath = manifestPath + ".p7s";
        var content = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        var signature = await File.ReadAllBytesAsync(signaturePath, cancellationToken).ConfigureAwait(false);
        if (content.Length is 0 or > 4 * 1024)
            throw new InvalidDataException("桌面发行校验清单长度无效。");

        var cms = new SignedCms(new ContentInfo(content), detached: true);
        cms.Decode(signature);
        cms.CheckSignature(verifySignatureOnly: true);
        if (cms.SignerInfos.Count != 1 || cms.SignerInfos[0].Certificate is not { } certificate ||
            !MatchesPublisher(certificate, expectedPublisherSha256))
            throw new InvalidDataException("桌面发行校验清单的签名者与受信发布者不匹配。");
    }

    internal static void VerifyExecutable(string executablePath, string expectedPublisherSha256)
    {
        if (!IsSha256(expectedPublisherSha256))
            throw new InvalidDataException("未配置有效的桌面发布者 SHA-256 指纹。");
        if (!File.Exists(executablePath))
            throw new FileNotFoundException("桌面发行缺少可执行文件。", executablePath);

        var fileInfo = new WinTrustFileInfo(executablePath);
        var fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);
            var data = new WinTrustData(fileInfoPtr);
            try
            {
                var result = WinVerifyTrust(IntPtr.Zero, in WinTrustActionGenericVerifyV2, ref data);
                if (result != 0)
                    throw new InvalidDataException($"桌面程序 Authenticode 信任验证失败（0x{result:X8}）。");
                using var certificate = ReadVerifiedSigner(data.StateData);
                if (!MatchesPublisher(certificate, expectedPublisherSha256))
                    throw new InvalidDataException("桌面程序签名者与受信发布者不匹配。");
            }
            finally
            {
                if (data.StateData != IntPtr.Zero)
                {
                    data.StateAction = WinTrustStateActionClose;
                    _ = WinVerifyTrust(IntPtr.Zero, in WinTrustActionGenericVerifyV2, ref data);
                }
            }
        }
        catch (CryptographicException error)
        {
            throw new InvalidDataException("桌面程序缺少有效的 Authenticode 签名。", error);
        }
        finally
        {
            Marshal.DestroyStructure<WinTrustFileInfo>(fileInfoPtr);
            Marshal.FreeHGlobal(fileInfoPtr);
        }
    }

    internal static void UpdateStartMenuShortcut(string executablePath, string programsDirectory)
        => WriteShortcut(executablePath,programsDirectory,null);

    internal static void RestoreStartMenuShortcut(string previous,string programs,string failed)
        => WriteShortcut(previous,programs,failed);

    private static void WriteShortcut(string executablePath,string programsDirectory,string? failed)
    {
        // Shell 会把 Windows 8.3 别名展开为长路径，回退请求也须按同一规则规范化。
        if (failed != null)
        {
            if (!Path.IsPathFullyQualified(failed)) throw new InvalidDataException("回退目标必须是绝对路径。");
            failed = Path.GetFullPath(failed);
        }
        var executable = Path.GetFullPath(executablePath);
        var directory = Path.GetDirectoryName(executable)
            ?? throw new InvalidDataException("桌面程序路径无效。");
        if (!File.Exists(executable))
            throw new FileNotFoundException("无法创建快捷方式：桌面程序不存在。", executable);

        var programs = Path.GetFullPath(programsDirectory);
        Directory.CreateDirectory(programs);
        var shortcutPath = Path.Combine(programs, "小财牛 (CRSTool).lnk");
        using var gate = new FileStream(Path.Combine(programs,"CRS.Desktop.shortcut.lock"),
            FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);
        if (failed is not null && !File.Exists(shortcutPath)) throw new InvalidOperationException("用户快捷方式已移除。");
        var temporaryPath = Path.Combine(programs, $"{Guid.NewGuid():N}.lnk");
        try
        {
            if (File.Exists(shortcutPath))
            {
                var existingTarget = ReadShortcutTarget(shortcutPath);
                var existingAssembly = Path.ChangeExtension(existingTarget, ".dll");
                var nextAssembly = Path.ChangeExtension(executable, ".dll");
                if (failed is not null && !string.Equals(existingTarget,failed,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("用户快捷方式已变化。");
                if (failed is null && File.Exists(existingAssembly) && File.Exists(nextAssembly) &&
                    Version.TryParse(FileVersionInfo.GetVersionInfo(existingAssembly).ProductVersion?.Split('+')[0], out var current) &&
                    Version.TryParse(FileVersionInfo.GetVersionInfo(nextAssembly).ProductVersion?.Split('+')[0], out var next) &&
                    current > next)
                    throw new InvalidOperationException("开始菜单已指向较新版本，已取消切换。");
            }

            SaveShortcut(temporaryPath, executable, directory);
            // 先用全新的 COM 对象回读临时文件，防止无效目标或工作目录替换现有入口。
            if (!string.Equals(ReadShortcutTarget(temporaryPath, directory), executable, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("新快捷方式未通过目标核验。");

            if (failed is not null &&
                !string.Equals(ReadShortcutTarget(shortcutPath),failed,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("用户快捷方式在回退期间已变化。");
            if (File.Exists(shortcutPath))
                File.Replace(temporaryPath, shortcutPath, null, ignoreMetadataErrors: true);
            else
                File.Move(temporaryPath, shortcutPath);
            if (failed is not null &&
                !string.Equals(ReadShortcutTarget(shortcutPath),executable,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("用户快捷方式回退未通过核验。");
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    // 读写均使用 IShellLinkW，避免 WScript 自动化属性受系统代码页影响。
    // 必须按 Windows 接口的原始虚表顺序声明所有前置方法。
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig]
        int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder path,
            int capacity, IntPtr findData, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription(IntPtr name, int capacity);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder path, int capacity);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments(IntPtr arguments, int capacity);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out ushort hotkey);
        void SetHotkey(ushort hotkey);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation(IntPtr path, int capacity, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    private static IShellLinkW CreateLink()
    {
        var type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"), true)!;
        return (IShellLinkW)(Activator.CreateInstance(type) ?? throw new InvalidOperationException("无法创建快捷方式组件。"));
    }

    private static void SaveShortcut(string path, string executable, string directory)
    {
        var link = CreateLink();
        try
        {
            link.SetPath(executable);
            link.SetWorkingDirectory(directory);
            ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(path, true);
        }
        finally { ReleaseCom(link); }
    }

    private static string ReadShortcutTarget(string path, string? expectedDirectory = null)
    {
        var link = CreateLink();
        try
        {
            ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Load(path, 0);
            if (expectedDirectory != null)
            {
                var folder = new System.Text.StringBuilder(32768);
                link.GetWorkingDirectory(folder, folder.Capacity);
                if (!Path.IsPathFullyQualified(folder.ToString()) ||
                    !string.Equals(Path.GetFullPath(folder.ToString()), expectedDirectory, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("新快捷方式未通过工作目录核验。");
            }
            var target = new System.Text.StringBuilder(32768);
            // 读取原始目标，禁止 Shell 跟踪已移动的程序并自行重新定位。
            var hr = link.GetPath(target, target.Capacity, IntPtr.Zero, 0x4);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            if (hr != 0 || target.Length == 0)
                throw new InvalidDataException("无法确定开始菜单快捷方式的原始目标。");
            var raw = target.ToString();
            if (!Path.IsPathFullyQualified(raw)) throw new InvalidDataException("快捷方式目标必须是绝对路径。");
            return Path.GetFullPath(raw);
        }
        finally { ReleaseCom(link); }
    }

    private static bool MatchesPublisher(X509Certificate2 certificate, string expected) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData))
            .Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    private static void ReleaseCom(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.FinalReleaseComObject(value);
    }

    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
    private const uint WinTrustStateActionVerify = 1;
    private const uint WinTrustStateActionClose = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        internal uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] internal string FilePath;
        internal IntPtr FileHandle;
        internal IntPtr KnownSubject;

        internal WinTrustFileInfo(string filePath)
        {
            Size = (uint)Marshal.SizeOf<WinTrustFileInfo>();
            FilePath = filePath;
            FileHandle = IntPtr.Zero;
            KnownSubject = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustData
    {
        internal uint Size;
        internal IntPtr PolicyCallbackData;
        internal IntPtr SipClientData;
        internal uint UiChoice;
        internal uint RevocationChecks;
        internal uint UnionChoice;
        internal IntPtr FileInfo;
        internal uint StateAction;
        internal IntPtr StateData;
        internal string? UrlReference;
        internal uint ProviderFlags;
        internal uint UiContext;
        internal IntPtr SignatureSettings;

        internal WinTrustData(IntPtr fileInfo)
        {
            Size = (uint)Marshal.SizeOf<WinTrustData>();
            PolicyCallbackData = IntPtr.Zero;
            SipClientData = IntPtr.Zero;
            UiChoice = 2; // WTD_UI_NONE
            RevocationChecks = 0;
            UnionChoice = 1; // WTD_CHOICE_FILE
            FileInfo = fileInfo;
            StateAction = WinTrustStateActionVerify;
            StateData = IntPtr.Zero;
            UrlReference = null;
            ProviderFlags = 0x80; // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
            UiContext = 0;
            SignatureSettings = IntPtr.Zero;
        }
    }

    // 从同一次 WinTrust 验证返回的状态读取签名者。
    private static X509Certificate2 ReadVerifiedSigner(IntPtr state)
    {
        var provider = WTHelperProvDataFromStateData(state);
        var signer = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        var leaf = signer == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signer, 0);
        if (leaf == IntPtr.Zero)
            throw new InvalidDataException("Windows 未返回已验证的 Authenticode 签名证书。");
        var context = Marshal.PtrToStructure<ProviderCertificate>(leaf).Context;
        if (context == IntPtr.Zero)
            throw new InvalidDataException("Windows 返回的证书上下文为空。");
        var cert = Marshal.PtrToStructure<CertificateContext>(context);
        if (cert.Encoded == IntPtr.Zero || cert.Length is <= 0 or > 1024 * 1024)
            throw new InvalidDataException("Authenticode 签名证书长度无效。");
        var bytes = new byte[cert.Length];
        Marshal.Copy(cert.Encoded, bytes, 0, bytes.Length);
        return X509CertificateLoader.LoadCertificate(bytes);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertificate
    {
        internal uint Size;
        internal IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CertificateContext
    {
        internal uint Encoding;
        internal IntPtr Encoded;
        internal int Length;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signerIndex,
        [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint certificateIndex);

    [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true, SetLastError = true)]
    private static extern int WinVerifyTrust(IntPtr window, in Guid actionId, ref WinTrustData trustData);
}
