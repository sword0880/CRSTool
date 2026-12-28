using System.Diagnostics;
using System.IO;
using System.Text;

namespace CRS.DesktopClient.Services;

/// <summary>仅允许启动受保护安装目录中的独立测试工具。通道不传设置、文件路径或凭据。</summary>
internal sealed class DatabaseSandbox
{
    private readonly Process child;
    private readonly CancellationTokenSource stop=new();
    private bool closed;
    internal DatabaseSandbox()
    {
        var folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"CRS","DatabaseSandbox","1");
        var program=Path.Combine(folder,"CRS.DatabaseSandbox.exe");
        if(!File.Exists(program))throw new FileNotFoundException();
        child=Process.Start(new ProcessStartInfo(program,"--isolated")
        {
            WorkingDirectory=folder,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,StandardOutputEncoding=new UTF8Encoding(false)
        })??throw new InvalidOperationException();
    }

    internal async Task<string> ReceiveAsync(string? test=null)
    {
        if(test!=null)
        {
            if(test is not ("ledger" or "watch" or "national"))throw new ArgumentException(nameof(test));
            await child.StandardInput.WriteLineAsync(test);
        }
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        return await child.StandardOutput.ReadLineAsync(deadline.Token)??throw new EndOfStreamException();
    }

    internal async Task<bool> CloseAsync()
    {
        if(closed)return false;
        closed=true;
        try
        {
            stop.Cancel();
            child.StandardInput.Close(); // 关闭管道触发独立进程的 finally，等待实例停止和临时目录清理。
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3)).ConfigureAwait(false);
            return child.ExitCode==0;
        }
        catch(Exception){return false;}
        finally{child.Dispose();stop.Dispose();}
    }
}
