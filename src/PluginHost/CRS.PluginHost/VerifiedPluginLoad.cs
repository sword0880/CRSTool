using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using CRS.Plugin.Abstractions;

namespace CRS.PluginHost;

/// <summary>
/// Loads a verified plugin package. Normal startup uses the default context; a hot-swap
/// candidate uses a dedicated non-collectible generation context so a new assembly identity
/// can coexist with the currently running generation. Shared plugin contracts stay in Default.
/// </summary>
internal sealed class VerifiedPluginLoad : IDisposable
{
    private readonly string directory;
    private readonly TrustedPackage package;
    private readonly AssemblyDependencyResolver resolver;
    private readonly PluginGenerationLoadContext? generationContext;
    private readonly bool usesDefaultResolvingHandlers;
    public ICrsPluginEntry Entry { get; }

    public VerifiedPluginLoad(string releaseRoot, TrustedPackage package, PluginManifest manifest, bool sideBySide = false)
    {
        this.package = package;
        directory = PackageVerifier.Resolve(releaseRoot, package.Directory);
        var entryPath = PackageVerifier.Resolve(directory, manifest.EntryAssembly);
        resolver = new AssemblyDependencyResolver(entryPath);

        Assembly assembly;
        if (sideBySide)
        {
            generationContext = new PluginGenerationLoadContext(resolver, directory, package);
            assembly = generationContext.LoadFromAssemblyPath(entryPath);
        }
        else
        {
            var identity = AssemblyName.GetAssemblyName(entryPath);
            var existing = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(x => string.Equals(x.GetName().Name, identity.Name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                // Default context cannot replace same-name business code in-process.
                if (existing.IsDynamic || existing.GetName().FullName != identity.FullName)
                    throw new InvalidDataException("业务程序集已加载，请在独立进程执行升级。");
                using var oldFile = File.OpenRead(existing.Location);
                using var newFile = File.OpenRead(entryPath);
                if (!SHA256.HashData(oldFile).SequenceEqual(SHA256.HashData(newFile)))
                    throw new InvalidDataException("同名业务代码不同，请重新启动或使用独立升级进程。");
            }

            AssemblyLoadContext.Default.Resolving += ResolveDefault;
            AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolveNativeDefault;
            usesDefaultResolvingHandlers = true;
            try { assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(entryPath); }
            catch { Dispose(); throw; }
        }

        Entry = Activator.CreateInstance(assembly.GetType(manifest.EntryType, true)!)
            as ICrsPluginEntry ?? throw new InvalidDataException("插件入口契约不匹配。");
    }

    private void VerifyResolved(string path)
    {
        var relative = Path.GetRelativePath(directory, path).Replace('\\', '/');
        if (!package.Sha256.ContainsKey(relative))
            throw new InvalidDataException("依赖不属于可信包文件清单。");
    }

    private Assembly? ResolveDefault(AssemblyLoadContext context, AssemblyName name)
    {
        var path = resolver.ResolveAssemblyToPath(name);
        if (path is null) return null;
        VerifyAssemblyIdentity(path, name);
        VerifyResolved(path);
        return context.LoadFromAssemblyPath(path);
    }

    private IntPtr ResolveNativeDefault(Assembly assembly, string name)
    {
        if (!assembly.Location.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero;
        var path = resolver.ResolveUnmanagedDllToPath(name);
        if (path is null) return IntPtr.Zero;
        VerifyResolved(path);
        return NativeLibrary.Load(path);
    }

    public void Dispose()
    {
        if (!usesDefaultResolvingHandlers) return;
        AssemblyLoadContext.Default.Resolving -= ResolveDefault;
        AssemblyLoadContext.Default.ResolvingUnmanagedDll -= ResolveNativeDefault;
    }

    private static void VerifyAssemblyIdentity(string path, AssemblyName requested)
    {
        var actual = AssemblyName.GetAssemblyName(path);
        if (actual.Version < requested.Version ||
            !(actual.GetPublicKeyToken() ?? []).SequenceEqual(requested.GetPublicKeyToken() ?? []))
            throw new InvalidDataException("插件依赖版本不兼容。");
    }

    /// <summary>
    /// A generation is intentionally non-collectible: WPF/BAML/resource caches can retain
    /// types beyond session disposal. The host caps generations per process and restarts to reclaim them.
    /// </summary>
    private sealed class PluginGenerationLoadContext(
        AssemblyDependencyResolver resolver,
        string directory,
        TrustedPackage package) : AssemblyLoadContext("CRS.PluginGeneration." + Guid.NewGuid().ToString("N"), isCollectible: false)
    {
        private static readonly HashSet<string> SharedContractAssemblies = new(StringComparer.OrdinalIgnoreCase)
        {
            "CRS.Plugin.Abstractions",
            "CRS.Plugin.Wpf",
            "CRS.Worker.Ipc"
        };

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name is { } name && SharedContractAssemblies.Contains(name))
                return Default.LoadFromAssemblyName(assemblyName);

            var path = resolver.ResolveAssemblyToPath(assemblyName);
            if (path is null) return null;
            VerifyAssemblyIdentity(path, assemblyName);
            VerifyPackagePath(path);
            // Development bundles may include byte-identical copies of host-owned UI libraries.
            // Never create a second WPF control/resource registration for those assemblies.
            var hostPath = Path.Combine(AppContext.BaseDirectory, Path.GetFileName(path));
            if (File.Exists(hostPath))
            {
                VerifyAssemblyIdentity(hostPath, assemblyName);
                using var host = File.OpenRead(hostPath);
                using var candidate = File.OpenRead(path);
                if (!SHA256.HashData(host).SequenceEqual(SHA256.HashData(candidate)))
                    throw new InvalidDataException("插件依赖与宿主共享组件不匹配：" + assemblyName.Name);
                PackageVerifier.EnsureLoadedAssemblyMatches(hostPath);
                return Default.LoadFromAssemblyPath(hostPath);
            }
            return LoadFromAssemblyPath(path);
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (path is null) return IntPtr.Zero;
            VerifyPackagePath(path);
            return LoadUnmanagedDllFromPath(path);
        }

        private void VerifyPackagePath(string path)
        {
            var relative = Path.GetRelativePath(directory, path).Replace('\\', '/');
            if (!package.Sha256.ContainsKey(relative))
                throw new InvalidDataException("依赖不属于可信包文件清单。");
        }
    }
}
