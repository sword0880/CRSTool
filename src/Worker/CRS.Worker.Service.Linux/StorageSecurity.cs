namespace CRS.Worker.Service;

// 根目录权限由 Linux 宿主校验。共用代码打开可变状态时再次拒绝文件或父级链接。
internal static class StorageSecurity
{
    internal static void RejectLinks(string path) => CRS.IO.PhysicalPathGuard.RejectLinks(path);
}
