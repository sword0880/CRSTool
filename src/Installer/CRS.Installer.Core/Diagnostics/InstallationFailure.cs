using System.ComponentModel;

namespace CRS.Installer.Core.Diagnostics;

/// <summary>Shared CLI failure representation; preserves the legacy JSON property names.</summary>
public sealed record InstallationFailure(bool Success, string Error, string ExceptionType, int? NativeErrorCode)
{
    public static InstallationFailure From(Exception error) =>
        new(false, error.Message, error.GetType().Name, (error as Win32Exception)?.NativeErrorCode);
}
