using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;
using CRS.Installer.Windows.Installation;
using CRS.Worker.Service;
using Microsoft.Data.Sqlite;

internal static class WindowsInstallerAcceptance
{
    internal static async Task RunAsync(string[] args)
    {
        if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            throw new InvalidOperationException("Windows installer acceptance requires a disposable hosted runner.");

        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");
        var program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "Background");
        var policy = Path.Combine(data, "plugins", "crs.national-team", "data", "source-policy.db");
        if (args is ["interrupt", var package, var digest])
        {
            var coordinator = new UpgradeCoordinator(new WindowsUpgradePlatform(), new WorkerPackageVerifier(), point =>
            {
                if (point == "PreviousMoved")
                    Process.GetCurrentProcess().Kill();
            });
            await coordinator.UpgradeAsync(package, digest, program, data, TimeSpan.FromSeconds(300));
            throw new InvalidOperationException("Expected hard interruption before the candidate started.");
        }
        else if (args is ["seed"])
        {
            // The fixture is created after the isolated old Worker is stopped. Use its real DPAPI
            // envelope and plugin key derivation so the actual migration Runner can open the database.
            using var envelope = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data, "service-key.dpapi")));
            var master = ProtectedData.Unprotect(envelope.RootElement.GetProperty("ProtectedKey").GetBytesFromBase64(),
                "CRS.Background.Service/key/v1"u8.ToArray(), DataProtectionScope.LocalMachine);
            var key = new WorkerPluginContext("crs.national-team", data, master).OpenDataKey();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(policy)!);
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                    if (File.Exists(policy + suffix))
                        File.Move(policy + suffix, policy + suffix + ".acceptance-baseline");
                using var db = Open(policy, SqliteOpenMode.ReadWriteCreate, Convert.ToHexString(key));
                using var command = db.CreateCommand();
                command.CommandText = """
                    PRAGMA user_version=1;
                    CREATE TABLE source_policy(source TEXT PRIMARY KEY,next_utc TEXT NOT NULL,blocked_utc TEXT NOT NULL,failures INTEGER NOT NULL);
                    INSERT INTO source_policy VALUES('installer-acceptance','2030-01-01T00:00:00Z','2030-01-02T00:00:00Z',7);
                    """;
                command.ExecuteNonQuery();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(master);
                CryptographicOperations.ZeroMemory(key);
            }
        }
        else if (args is ["verify-migration", var operation, var originalDigest])
        {
            using var db = Open(policy, SqliteOpenMode.ReadOnly);
            using var command = db.CreateCommand();
            command.CommandText = "SELECT failures FROM source_policy WHERE source='installer-acceptance';";
            var retained = Path.Combine(data, "plugins", "crs.national-team", "storage-migrations",
                Guid.ParseExact(operation, "N").ToString("N"), "original", "data", "source-policy.db");
            if (Convert.ToInt32(command.ExecuteScalar()) != 7 || UpgradeFiles.Hash(retained) != originalDigest)
                throw new InvalidOperationException("The migration did not preserve the fixture row and the original encrypted database.");
        }
        else throw new ArgumentException("Unknown acceptance action.");
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode, string? password = null)
    {
        SQLitePCL.Batteries_V2.Init();
        var builder = new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false };
        if (password is not null)
            builder.Password = password;
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }
}
