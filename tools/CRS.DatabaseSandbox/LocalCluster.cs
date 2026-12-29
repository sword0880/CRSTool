using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Dapper;
using Npgsql;

/// <summary>每次创建独占实例。进程不接受外部数据库、凭据或数据目录。</summary>
internal sealed class LocalCluster : IDisposable
{
    internal string Root {get;}=Directory.CreateTempSubdirectory("crs-sandbox-").FullName;
    private string Data=>Path.Combine(Root,"cluster");
    private string Bin=>Path.Combine(AppContext.BaseDirectory,"postgres","bin");
    private bool initialized;
    private readonly NpgsqlConnectionStringBuilder options=new()
    {
        Host="127.0.0.1",Username="crstest",Database="postgres",Pooling=false,Timeout=5,
        SslMode=SslMode.Disable,RequireAuth="ScramSHA256",Password=Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
    };
    internal NpgsqlConnection Connect()=>new(options.ConnectionString);

    internal void Start()
    {
        using(var socket=new TcpListener(IPAddress.Loopback,0))
        {
            socket.Start();
            options.Port=((IPEndPoint)socket.LocalEndpoint).Port;
        }
        var file=Path.Combine(Root,"initial");
        try
        {
            File.WriteAllText(file,options.Password);
            Run("initdb","-D",Data,"-U",options.Username!,"-E","UTF8","--locale=C",
                "--auth=scram-sha-256","--pwfile="+file,"--no-sync");
            initialized=true;
        }
        finally {File.Delete(file);}
        Run("pg_ctl","-D",Data,"-l",Path.Combine(Root,"postgres.log"),"-o",
            $"-h 127.0.0.1 -p {options.Port} -c max_connections=16 -c shared_buffers=16MB","-w","start");
        var name="crs_isolated_"+Guid.NewGuid().ToString("N");
        using var admin=Connect();
        if(!Path.GetFullPath(admin.ExecuteScalar<string>("SHOW data_directory")!).Equals(Data,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException();
        admin.Execute("CREATE DATABASE "+name,commandTimeout:120);
        options.Database=name;
    }

    private void Run(string program,params string[] args)
    {
        var start=new ProcessStartInfo(Path.Combine(Bin,program+".exe"))
        {
            WorkingDirectory=Root,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true
        };
        foreach(var arg in args)start.ArgumentList.Add(arg);
        foreach(var key in start.Environment.Keys.Where(k=>k.StartsWith("PG",StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        using var process=Process.Start(start)??throw new InvalidOperationException();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.Close();
        if(!process.WaitForExit(program=="initdb"?210000:120000))
        {
            process.Kill(true);
            process.WaitForExit();
            throw new TimeoutException();
        }
        if(process.ExitCode!=0)throw new InvalidOperationException(program);
    }

    public void Dispose()
    {
        // initdb 被取消时会留下引导进程的 pid 文件，此时尚未执行 pg_ctl start。
        if(initialized && File.Exists(Path.Combine(Data,"postmaster.pid")))Run("pg_ctl","-D",Data,"-m","fast","-w","stop");
        if(!initialized || !File.Exists(Path.Combine(Data,"postmaster.pid")))Directory.Delete(Root,true);
    }
}
