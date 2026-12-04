using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using CRS.IO;

namespace CRS.Worker.Service.Linux;

[SupportedOSPlatform("linux")]
internal static class SystemdRestoreCredential
{
    internal static async Task ProtectAsync(byte[] key, string path, CancellationToken token)
    {
        PhysicalPathGuard.RejectLinks(path);
        if (Path.Exists(path)) throw new IOException("目标服务凭据已存在。");
        var start = new ProcessStartInfo("/usr/bin/systemd-creds")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "--with-key=host", $"--name={LinuxWorkerHost.Credential}", "encrypt", "-", path })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("无法启动凭据封装程序。");
        try
        {
            var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
            var diagnostics = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await process.StandardInput.BaseStream.WriteAsync(key, token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            await Task.WhenAll(output, diagnostics);
            if (process.ExitCode != 0 || !File.Exists(path) || new FileInfo(path).Length == 0)
                throw new IOException("无法生成目标主机绑定的服务凭据。");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally { if (!process.HasExited) process.Kill(); }
    }
}
