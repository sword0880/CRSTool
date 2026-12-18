using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using CRS.DesktopClient.Services;

internal static class DesktopUpdateVerifierChecks
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("crs-desktop-verifier-");
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=CRS Desktop Test Publisher", rsa,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature, critical: true));
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        try
        {
            var manifest = System.Text.Encoding.ASCII.GetBytes("0123456789abcdef  desktop.zip\n");
            var content = new ContentInfo(manifest);
            var cms = new SignedCms(content, detached: true);
            cms.ComputeSignature(new CmsSigner(certificate), silent: true);
            await File.WriteAllBytesAsync(Path.Combine(root.FullName, "SHA256SUMS.txt"), manifest);
            await File.WriteAllBytesAsync(Path.Combine(root.FullName, "SHA256SUMS.txt.p7s"), cms.Encode());
            var publisher = Convert.ToHexString(SHA256.HashData(certificate.RawData));

            await DesktopUpdateVerifier.VerifyManifestAsync(root.FullName, publisher, default);
            try
            {
                await DesktopUpdateVerifier.VerifyManifestAsync(root.FullName, new string('0', 64), default);
                throw new Exception("桌面发行清单接受了错误的发布者指纹。");
            }
            catch (InvalidDataException) { }

            var unsignedExecutable = Path.Combine(root.FullName, "unsigned.exe");
            await File.WriteAllTextAsync(unsignedExecutable, "not a signed PE image");
            try
            {
                DesktopUpdateVerifier.VerifyExecutable(unsignedExecutable, publisher);
                throw new Exception("桌面发行接受了未签名的可执行文件。");
            }
            catch (InvalidDataException) { }
            catch (CryptographicException) { }

            var versionDirectory = Path.Combine(root.FullName, "1.0.9");
            Directory.CreateDirectory(versionDirectory);
            var executable = Path.Combine(versionDirectory, "CRS.Desktop.Wpf.exe");
            await File.WriteAllTextAsync(executable, "synthetic desktop executable");
            var programs = Path.Combine(root.FullName, "Programs");
            DesktopUpdateVerifier.UpdateStartMenuShortcut(executable, programs);
            if (!File.Exists(Path.Combine(programs, "小财牛 (CRSTool).lnk")))
                throw new Exception("C# 桌面更新器未创建开始菜单快捷方式。");
        }
        finally
        {
            root.Delete(recursive: true);
        }

        Console.WriteLine("桌面更新验证通过：CMS 发布者绑定、Authenticode 拒绝无签名文件及快捷方式创建。");
    }
}
