using System.ServiceProcess;
using System.Security.Principal;
using System.Text.Json;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Windows.Installation;

try
{
    var options = ParseArgs(args);
    switch (options.Command)
    {
        case "status": await ShowStatusAsync(options); break;
        case "verify": await VerifyPackageAsync(options); break;
        case "install": await InstallAsync(options); break;
        case "upgrade": case "recover": await UpgradeOrRecoverAsync(options); break;
        case "help": case "--help": case "-h": PrintHelp(); break;
        default: PrintHelp(); Environment.ExitCode = 2; break;
    }
}
catch (Exception ex)
{
    WriteJson(new { Success = false, Error = ex.Message, ExceptionType = ex.GetType().Name });
    Environment.ExitCode = 1;
}

static async Task ShowStatusAsync(Arguments options)
{
    var program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "Background");
    var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");
    string serviceStatus;
    try { using var service = new ServiceController("CRSBackgroundService"); serviceStatus = service.Status.ToString(); }
    catch (InvalidOperationException) { serviceStatus = "NotInstalled"; }

    var journal = await new LegacyUpgradeJournalReader().ReadAsync(data);
    var manifestPath = Path.Combine(program, "release.json");
    string? manifestHash = File.Exists(manifestPath)
        ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(manifestPath)))
        : null;
    WriteJson(new { Success = true, ReadOnly = true, ServiceName = "CRSBackgroundService",
        ServiceStatus = serviceStatus, ProgramDirectory = program, DataDirectory = data,
        InstalledManifestSha256 = manifestHash, UpgradeJournal = journal });
}

static async Task InstallAsync(Arguments options)
{
    if (!OperatingSystem.IsWindows())
        throw new PlatformNotSupportedException("Worker installation requires Windows.");
    using (var identity = WindowsIdentity.GetCurrent())
    {
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Run CRS.Installer.Windows.exe from an elevated Administrator session.");
    }

    var package = options.Positionals.FirstOrDefault() ?? throw new ArgumentException("install requires a package directory.");
    var expectedHash = options.Get("--manifest-sha256") ?? throw new ArgumentException("install requires --manifest-sha256 from a trusted source.");
    if (options.Get("--program") is not null || options.Get("--data") is not null) throw new ArgumentException("Production paths are fixed.");
    var program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "Background");
    var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");
    var journal = new JsonInstallationJournal(data);
    var log = new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl"));
    var coordinator = new FirstInstallCoordinator(new WorkerPackageVerifier(), journal,
        new WindowsFirstInstallPlatform(), log);
    var result = await coordinator.InstallAsync(package, expectedHash, program, data);
    WriteJson(new { Success = true, ReadOnly = false, Transaction = result });
}

static async Task UpgradeOrRecoverAsync(Arguments options)
{
    var program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "Background");
    var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");
    var recovery = options.Command == "recover";
    var action = UpgradeRecoveryAction.Status;
    if (recovery && (!Enum.TryParse(options.Positionals.SingleOrDefault() ?? "Status", true, out action) || !Enum.IsDefined(action)))
        throw new ArgumentException("Unknown recovery action.");
    var readOnly = recovery && action == UpgradeRecoveryAction.Status;
    if (!readOnly)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Run from an elevated Administrator session.");
    }
    var allowed = recovery ? new[] { "--startup-timeout-seconds" } :
        new[] { "--startup-timeout-seconds", "--manifest-sha256", "--plugin-update" };
    if (options.Values.Keys.Any(x => !allowed.Contains(x, StringComparer.OrdinalIgnoreCase)))
        throw new ArgumentException("Unknown option; production paths are fixed.");
    var timeout = TimeSpan.FromSeconds(int.Parse(options.Get("--startup-timeout-seconds") ?? "300"));
    var coordinator = new UpgradeCoordinator(new WindowsUpgradePlatform(), new WorkerPackageVerifier());
    var result = recovery
        ? await coordinator.RecoverAsync(program, data, action, timeout)
        : await coordinator.UpgradeAsync(options.Positionals.Single(), options.Get("--manifest-sha256") ??
            throw new ArgumentException("upgrade requires an independently trusted manifest digest."), program, data, timeout,
            options.Get("--plugin-update"));
    WriteJson(new { Success = true, ReadOnly = readOnly, Transaction = result });
}

static async Task VerifyPackageAsync(Arguments options)
{
    var package = options.Positionals.FirstOrDefault() ?? throw new ArgumentException("verify requires a package directory.");
    var expectedHash = options.Get("--manifest-sha256") ?? throw new ArgumentException("verify requires --manifest-sha256 from a trusted source.");
    var result = await new WorkerPackageVerifier().VerifyAsync(package, expectedHash);
    WriteJson(new { Success = result.IsValid, ReadOnly = true,
        IntegrityVerifiedAgainstTrustedManifestDigest = result.IsValid, PublisherAuthenticityVerified = false,
        result.PackageDirectory, result.ManifestSha256, result.Manifest, result.VerifiedFiles, result.Errors });
    if (!result.IsValid) Environment.ExitCode = 1;
}

static void PrintHelp() => Console.WriteLine("""
CRS Installer Windows
  CRS.Installer.Windows.exe status
  CRS.Installer.Windows.exe verify <package-directory> --manifest-sha256 <trusted-sha256>
  CRS.Installer.Windows.exe install <package-directory> --manifest-sha256 <trusted-sha256>
  CRS.Installer.Windows.exe upgrade <package-directory> --manifest-sha256 <trusted-sha256> [--plugin-update <id>]
  CRS.Installer.Windows.exe recover <Status|RetryCandidate|RestorePrevious|ResumeConfirmed>
status and verify are read-only. install performs a first-install transaction and refuses existing services or program directories.
The verify command checks integrity against an independently trusted release.json digest;
it does not verify publisher authenticity.
""");

static void WriteJson<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));

static Arguments ParseArgs(string[] args)
{
    if (args.Length == 0) return new Arguments("help", new Dictionary<string,string>(), []);
    var values = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
    var positional = new List<string>();
    for (var i=1;i<args.Length;i++)
    {
        if (args[i].StartsWith("--", StringComparison.Ordinal))
        {
            if (i+1>=args.Length || args[i+1].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"Missing value for {args[i]}.");
            values[args[i]]=args[++i];
        }
        else positional.Add(args[i]);
    }
    return new Arguments(args[0].ToLowerInvariant(),values,positional);
}

internal sealed record Arguments(string Command, Dictionary<string,string> Values, List<string> Positionals)
{
    public string? Get(string key) => Values.GetValueOrDefault(key);
}
