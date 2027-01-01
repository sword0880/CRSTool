using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using CRS.Installer.Core.Transactions;

namespace CRS.DesktopClient.Services;

// 文件编号只在所属卷内唯一。校验、同卷改名和删除共用一个独占句柄，绝不按路径二次打开目标。
internal sealed record SetupIdentity(uint Volume,ulong FileId,long Size,long Modified,string Digest);
internal sealed class SetupFileLease : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        public uint Attributes,CreatedLow,CreatedHigh,ReadLow,ReadHigh,WriteLow,WriteHigh,Volume,
            SizeHigh,SizeLow,Links,IndexHigh,IndexLow;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern SafeFileHandle CreateFile(string name,uint access,uint share,IntPtr attributes,
        uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle,out Info info);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle,int type,byte[] data,uint size);

    private readonly SafeFileHandle handle;
    public SetupFileLease(string path)
    {
        UpgradeFiles.RejectLinks(path);
        // GENERIC_READ | DELETE，OPEN_EXISTING，FILE_FLAG_OPEN_REPARSE_POINT
        handle=CreateFile(path,0x80010000,0,IntPtr.Zero,3,0x00200000,IntPtr.Zero);
        if(handle.IsInvalid){handle.Dispose();throw new IOException("安装包被占用或访问受限。");}
    }

    internal static bool SingleLink(SafeFileHandle file)=>GetFileInformationByHandle(file,out var info)
        && info.Links==1 && (info.Attributes&0x410)==0;

    private Info Check()
    {
        if(!GetFileInformationByHandle(handle,out var info) || info.Links!=1 ||
            (info.Attributes & (uint)(FileAttributes.ReparsePoint|FileAttributes.Directory|FileAttributes.ReadOnly))!=0)
            throw new InvalidDataException("硬链接、重解析点或不可核实的文件。");
        return info;
    }

    public SetupIdentity Identify(CancellationToken token)
    {
        var info=Check();
        var length=((long)info.SizeHigh<<32)|info.SizeLow;
        if(length is <=0 or > 1073741824)throw new InvalidDataException("安装包大小异常。");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=new byte[65536];
        for(long offset=0;offset<length;)
        {
            token.ThrowIfCancellationRequested();
            var n=RandomAccess.Read(handle,buffer,offset);
            if(n==0)throw new EndOfStreamException();
            hash.AppendData(buffer,0,n);
            offset+=n;
        }
        Check();
        return new(info.Volume,((ulong)info.IndexHigh<<32)|info.IndexLow,length,
            ((long)info.WriteHigh<<32)|info.WriteLow,Convert.ToHexString(hash.GetHashAndReset()));
    }

    public void Isolate(string target)
    {
        var parent=Path.GetDirectoryName(target)!;
        UpgradeFiles.RejectLinks(parent);
        Directory.CreateDirectory(parent);
        UpgradeFiles.RejectLinks(parent);
        // 锁定目标目录并传递绝对路径。Win32 改名的 RootDirectory 留空，不允许覆盖。
        using var directory=CreateFile(parent,0x82,3,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
        if(directory.IsInvalid || !GetFileInformationByHandle(directory,out var dir) ||
            (dir.Attributes&0x410)!=0x10 || dir.Volume!=Check().Volume)throw new IOException("隔离目录不可用。");
        var name=System.Text.Encoding.Unicode.GetBytes(Path.GetFullPath(target));
        var sizeOffset=IntPtr.Size*2;
        var data=new byte[sizeOffset+4+name.Length+2];
        BitConverter.GetBytes(name.Length).CopyTo(data,sizeOffset);
        name.CopyTo(data,sizeOffset+4);
        if(!SetFileInformationByHandle(handle,3,data,(uint)data.Length))throw new IOException($"无法隔离安装包，系统代码 {Marshal.GetLastWin32Error()}。");
        GC.KeepAlive(directory);
    }

    public void Retire()
    {
        Check();
        if(!SetFileInformationByHandle(handle,4,[1,0,0,0],4))throw new IOException("隔离包回收未完成。");
    }
    public void Dispose()=>handle.Dispose();
}
