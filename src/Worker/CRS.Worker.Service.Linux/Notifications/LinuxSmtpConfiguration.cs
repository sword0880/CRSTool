using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CRS.Notifications;
using MimeKit;

namespace CRS.Worker.Service.Linux;

internal sealed class LinuxSmtpConfiguration
{
    internal const string CredentialName = "crs-worker-trial.smtp";
    private const int MaximumBytes = 16384;
    private static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public required bool Enabled { get; init; }
    public string Host { get; init; } = "";
    public int Port { get; init; } = 587;
    public string Security { get; init; } = "StartTls";
    public string From { get; init; } = "";
    public string[] Recipients { get; init; } = [];
    public string UserName { get; init; } = "";
    public string Password { get; init; } = "";

    internal static async Task<LinuxSmtpConfiguration> ReadAsync(Stream input, CancellationToken token)
    {
        var buffer = new byte[MaximumBytes + 1];
        try
        {
            var length = await input.ReadAtLeastAsync(buffer, buffer.Length, false, token);
            if (length == buffer.Length) throw new InvalidDataException("SMTP 凭据长度超限。");
            var config = JsonSerializer.Deserialize<LinuxSmtpConfiguration>(buffer.AsSpan(0, length), Json) ??
                throw new InvalidDataException("SMTP 凭据为空。");
            config.Validate();
            return config;
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    internal EmailSettings Settings() => new(Enabled, Host, Port, Security, From,
        Recipients.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), UserName, Password.Length != 0);

    private void Validate()
    {
        if (Host is null || Security is not ("StartTls" or "SslOnConnect") || Port is < 1 or > 65535 ||
            From is null || Recipients is null || UserName is null || Password is null ||
            Host.Length > 253 || Host.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            UserName.Length > 256 || UserName.Any(char.IsControl) || Password.Length > 2048 || Password.Any(char.IsControl) ||
            Recipients.Length > 10 || Recipients.Any(recipient => !IsAddress(recipient)) || From.Length > 0 && !IsAddress(From) ||
            Enabled && (Uri.CheckHostName(Host) == UriHostNameType.Unknown || From.Length == 0 || Recipients.Length == 0 ||
                (UserName.Length == 0) != (Password.Length == 0)))
            throw new InvalidDataException("SMTP 凭据字段无效。");
    }

    private static bool IsAddress(string? value) => value is { Length: > 0 and <= 254 } && !value.Any(char.IsControl) &&
        MailboxAddress.TryParse(value, out var address) && address.Address == value;
}
