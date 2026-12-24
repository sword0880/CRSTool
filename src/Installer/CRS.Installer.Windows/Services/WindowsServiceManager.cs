using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32.SafeHandles;

namespace CRS.Installer.Windows.Services;

/// <summary>
/// Narrow SCM adapter for the CRS Worker service. The class deliberately exposes
/// explicit create/start/stop operations; callers must own the installation transaction.
/// </summary>
public enum WorkerServiceRegistrationState
{
    Missing,
    MarkedForDeletion,
    Stopped,
    StartPending,
    StopPending,
    Running,
    ContinuePending,
    PausePending,
    Paused
}

public sealed partial class WindowsServiceManager
{
    public const string DefaultServiceName = "CRSBackgroundService";
    private const uint ScManagerConnect = 0x0001;
    private const uint ScManagerCreateService = 0x0002;
    private const uint ServiceQueryConfig = 0x0001;
    private const uint ServiceDisabled = 0x00000004;
    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const uint DeleteAccess = 0x00010000;
    private const uint ServiceAutoStart = 0x00000002;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceStop = 0x0020;
    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceErrorNormal = 0x00000001;
    private const uint ServiceConfigFailureActions = 2;
    private const uint ServiceConfigDelayedAutoStart = 3;
    private const uint ServiceConfigSidInfo = 5;
    private const uint ServiceConfigFailureActionsFlag = 4;
    private const uint ServiceSidTypeUnrestricted = 1;
    private const uint ScActionRestart = 1;
    private const uint ScActionNone = 0;
    private const uint ServiceControlStop = 1;

    public void Install(string executablePath, string serviceName = DefaultServiceName)
    {
        EnsureWindows();
        var binary = Path.GetFullPath(executablePath);
        var allowedRoot = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "Background"));
        var relative = Path.GetRelativePath(allowedRoot, binary);
        if (relative is "." or ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative))
            throw new InvalidOperationException("Worker service executable must be inside Program Files\\CRS\\Background.");
        EnsureNoReparsePoints(binary);
        if (!File.Exists(binary))
            throw new FileNotFoundException("Worker service executable was not found.", binary);

        if (GetRegistrationState(serviceName) == WorkerServiceRegistrationState.MarkedForDeletion)
            WaitForDeletion(serviceName);

        using var manager = OpenSCManager(null, null, ScManagerConnect | ScManagerCreateService);
        if (manager.IsInvalid)
            ThrowLastError("OpenSCManager");

        // LocalService 使用空密码。未配置加载顺序组时无需返回标签。
        using var service = CreateService(
            manager, serviceName, "小财牛后台服务",
            ServiceQueryConfig | ServiceQueryStatus | ServiceStart | ServiceStop | ServiceChangeConfig | DeleteAccess,
            ServiceWin32OwnProcess, ServiceAutoStart, ServiceErrorNormal,
            "\"" + binary + "\"", null, IntPtr.Zero, null, "NT AUTHORITY\\LocalService", string.Empty);

        if (service.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == 1073) // ERROR_SERVICE_EXISTS
                throw new InvalidOperationException($"Windows service '{serviceName}' already exists; refusing to overwrite its registration.");
            throw new Win32Exception(error, "CreateService failed.");
        }

        try
        {
            ConfigureDelayedAutomaticStart(service);
            ConfigureServiceSid(service);
            ConfigureFailureActions(service);
            ConfigureFailureActionsFlag(service);
        }
        catch
        {
            // The service has not been started. Mark the incomplete registration for deletion.
            _ = DeleteService(service);
            throw;
        }
    }

    public void Start(string serviceName = DefaultServiceName)
    {
        using var service = OpenServiceHandle(serviceName, ServiceStart | ServiceQueryStatus);
        if (!StartServiceNative(service, 0, IntPtr.Zero))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != 1056) // ERROR_SERVICE_ALREADY_RUNNING
                throw new Win32Exception(error, "StartService failed.");
        }
    }

    public void StartAndWait(TimeSpan timeout, string serviceName = DefaultServiceName)
    {
        Start(serviceName);
        WaitForStatus(ServiceControllerStatus.Running, timeout, serviceName);
    }

    public void StopAndWait(TimeSpan timeout, string serviceName = DefaultServiceName)
    {
        Stop(serviceName);
        WaitForStatus(ServiceControllerStatus.Stopped, timeout, serviceName);
    }

    public void WaitForStatus(ServiceControllerStatus target, TimeSpan timeout, string serviceName = DefaultServiceName)
    {
        EnsureWindows();
        using var controller = new ServiceController(serviceName);
        controller.WaitForStatus(target, timeout);
    }

    public void Disable(string serviceName = DefaultServiceName)
    {
        using var service = OpenServiceHandle(serviceName, ServiceChangeConfig);
        if (!ChangeServiceConfig(service, ServiceNoChange, ServiceDisabled, ServiceNoChange,
            null, null, IntPtr.Zero, null, null, null, null))
            ThrowLastError("ChangeServiceConfig(disabled)");
    }

    public void Enable(string serviceName = DefaultServiceName)
    {
        using var service = OpenServiceHandle(serviceName, ServiceChangeConfig);
        if (!ChangeServiceConfig(service, ServiceNoChange, ServiceAutoStart, ServiceNoChange,
            null, null, IntPtr.Zero, null, null, null, null)) ThrowLastError("ChangeServiceConfig(auto)");
        ConfigureDelayedAutomaticStart(service);
    }

    public void VerifyRegistration(string executablePath, string serviceName = DefaultServiceName, bool requireAutomatic = true)
        => VerifyService(serviceName, string.Concat('"', Path.GetFullPath(executablePath), '"'), "NT AUTHORITY\\LocalService", requireAutomatic);

    private static void VerifyService(string serviceName, string expectedBinary, string expectedAccount, bool requireAutomatic)
    {
        using var service = OpenServiceHandle(serviceName, ServiceQueryConfig);
        if (!QueryServiceConfig(service, IntPtr.Zero, 0, out var required) &&
            Marshal.GetLastWin32Error() != 122) // ERROR_INSUFFICIENT_BUFFER
            ThrowLastError("QueryServiceConfig(size)");
        var buffer = Marshal.AllocHGlobal(checked((int)required));
        try
        {
            if (!QueryServiceConfig(service, buffer, required, out _))
                ThrowLastError("QueryServiceConfig");
            var config = Marshal.PtrToStructure<QueryServiceConfigNative>(buffer);
            var binary = Marshal.PtrToStringUni(config.BinaryPathName) ?? string.Empty;
            var account = Marshal.PtrToStringUni(config.ServiceStartName) ?? string.Empty;
            if (config.ServiceType != ServiceWin32OwnProcess ||
                !string.Equals(binary, expectedBinary, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(account, expectedAccount, StringComparison.OrdinalIgnoreCase) ||
                (requireAutomatic ? config.StartType != ServiceAutoStart : config.StartType != ServiceAutoStart && config.StartType != ServiceDisabled))
                throw new InvalidOperationException($"{serviceName} registration does not match the expected executable, {expectedAccount} identity, or automatic start policy.");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void RepairRegistration(string executablePath)
    {
        VerifyRegistration(executablePath, requireAutomatic: false);
        // ChangeServiceConfig2 requires SERVICE_START as well as SERVICE_CHANGE_CONFIG
        // when the failure actions include SC_ACTION_RESTART. Request only those rights.
        using var service = OpenServiceHandle(DefaultServiceName, ServiceChangeConfig | ServiceStart);
        ConfigureServiceSid(service);
        ConfigureFailureActions(service);
        ConfigureFailureActionsFlag(service);
    }

    public void Stop(string serviceName = DefaultServiceName)
    {
        using var service = OpenServiceHandle(serviceName, ServiceStop | ServiceQueryStatus);
        if (!ControlService(service, ServiceControlStop, out _))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != 1062) // ERROR_SERVICE_NOT_ACTIVE
                throw new Win32Exception(error, "ControlService(STOP) failed.");
        }
    }

    /// <summary>Marks a service for deletion and waits for SCM to remove its registration.</summary>
    public void Delete(string serviceName = DefaultServiceName)
    {
        try
        {
            using var service = OpenServiceHandle(serviceName, DeleteAccess);
            if (!DeleteService(service))
            {
                var error = Marshal.GetLastWin32Error();
                if (error is not (1060 or 1072))
                    throw new Win32Exception(error, "DeleteService failed.");
            }
        }
        catch (Win32Exception error) when (error.NativeErrorCode is 1060 or 1072)
        {
            // Already absent or another owner has marked it for deletion.
        }
        // The deletion handle MUST be closed before polling, otherwise it can keep
        // the registration alive itself.
        WaitForDeletion(serviceName);
    }

    public void WaitForDeletion(string serviceName = DefaultServiceName)
    {
        var timeout = TimeSpan.FromSeconds(30);
        var elapsed = Stopwatch.StartNew();
        WorkerServiceRegistrationState? previous = null;
        while (true)
        {
            var state = GetRegistrationState(serviceName);
            if (state != previous)
            {
                Console.Error.WriteLine($"SCM deletion: '{serviceName}', state={state}, elapsed={elapsed.Elapsed.TotalSeconds:F1}s");
                previous = state;
            }
            if (state == WorkerServiceRegistrationState.Missing)
                return;
            if (elapsed.Elapsed >= timeout)
                throw new System.TimeoutException($"SCM deletion timed out after {timeout.TotalSeconds}s for '{serviceName}'; last state={state}. Stop the service and release all outstanding service handles before retrying.");
            Thread.Sleep(250);
        }
    }

    /// <summary>Reads the SCM registration state using short-lived native handles and exact Win32 error codes.</summary>
    public WorkerServiceRegistrationState GetRegistrationState(string serviceName = DefaultServiceName)
    {
        EnsureWindows();
        using var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager.IsInvalid)
            ThrowLastError("OpenSCManager");
        using var service = OpenService(manager, serviceName, ServiceQueryStatus);
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            return error switch
            {
                1060 => WorkerServiceRegistrationState.Missing,
                1072 => WorkerServiceRegistrationState.MarkedForDeletion,
                _ => throw new Win32Exception(error, "OpenService failed.")
            };
        }
        if (!QueryServiceStatus(service, out var status))
            ThrowLastError("QueryServiceStatus");
        return status.CurrentState switch
        {
            1 => WorkerServiceRegistrationState.Stopped,
            2 => WorkerServiceRegistrationState.StartPending,
            3 => WorkerServiceRegistrationState.StopPending,
            4 => WorkerServiceRegistrationState.Running,
            5 => WorkerServiceRegistrationState.ContinuePending,
            6 => WorkerServiceRegistrationState.PausePending,
            7 => WorkerServiceRegistrationState.Paused,
            _ => throw new InvalidOperationException($"Unknown SCM state for service '{serviceName}': {status.CurrentState}.")
        };
    }

    public bool Exists(string serviceName = DefaultServiceName)
    {
        var state = GetRegistrationState(serviceName);
        if (state == WorkerServiceRegistrationState.MarkedForDeletion)
        {
            WaitForDeletion(serviceName);
            return false;
        }
        return state != WorkerServiceRegistrationState.Missing;
    }

    private static SafeServiceHandle OpenServiceHandle(string serviceName, uint access)
    {
        EnsureWindows();
        using var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager.IsInvalid)
            ThrowLastError("OpenSCManager");
        var service = OpenService(manager, serviceName, access);
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            service.Dispose();
            throw new Win32Exception(error, "OpenService failed.");
        }
        return service;
    }

    private static void ConfigureDelayedAutomaticStart(SafeServiceHandle service)
    {
        var value = new ServiceDelayedAutoStartInfo { DelayedAutoStart = 1 };
        SetConfig(service, ServiceConfigDelayedAutoStart, ref value, "ChangeServiceConfig2(delayed auto start)");
    }

    private static void ConfigureServiceSid(SafeServiceHandle service)
    {
        var value = new ServiceSidInfo { ServiceSidType = ServiceSidTypeUnrestricted };
        SetConfig(service, ServiceConfigSidInfo, ref value, "ChangeServiceConfig2(service SID)");
    }

    private static void ConfigureFailureActions(SafeServiceHandle service)
    {
        var actions = new[]
        {
            new ScAction { Type = ScActionRestart, Delay = 60_000 },
            new ScAction { Type = ScActionRestart, Delay = 300_000 },
            new ScAction { Type = ScActionNone, Delay = 0 }
        };
        var actionSize = Marshal.SizeOf<ScAction>();
        var actionPointer = Marshal.AllocHGlobal(actionSize * actions.Length);
        var rebootMessage = IntPtr.Zero;
        var command = IntPtr.Zero;
        try
        {
            for (var index = 0; index < actions.Length; index++)
                Marshal.StructureToPtr(actions[index], IntPtr.Add(actionPointer, index * actionSize), false);
            var value = new ServiceFailureActions
            {
                ResetPeriod = 86_400,
                RebootMessage = rebootMessage,
                Command = command,
                ActionCount = (uint)actions.Length,
                Actions = actionPointer
            };
            SetConfig(service, ServiceConfigFailureActions, ref value, "ChangeServiceConfig2(failure actions)");
        }
        finally
        {
            Marshal.FreeHGlobal(actionPointer);
        }
    }

    private static void ConfigureFailureActionsFlag(SafeServiceHandle service)
    {
        var value = new ServiceFailureActionsFlag { FailureActionsOnNonCrashFailures = 1 };
        SetConfig(service, ServiceConfigFailureActionsFlag, ref value, "ChangeServiceConfig2(failure actions flag)");
    }

    private static void SetConfig<T>(SafeServiceHandle service, uint level, ref T value, string operation) where T : struct
    {
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<T>());
        try
        {
            Marshal.StructureToPtr(value, pointer, false);
            if (!ChangeServiceConfig2(service, level, pointer))
                ThrowLastError(operation);
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    private static void EnsureNoReparsePoints(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Worker service executable path must not contain reparse points.");
            }
            current = Path.GetDirectoryName(current);
        }
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows Service Control Manager is available only on Windows.");
    }

    private static void ThrowLastError(string operation) =>
        throw new Win32Exception(Marshal.GetLastWin32Error(), operation + " failed.");

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryServiceConfigNative
    {
        public uint ServiceType;
        public uint StartType;
        public uint ErrorControl;
        public IntPtr BinaryPathName;
        public IntPtr LoadOrderGroup;
        public uint TagId;
        public IntPtr Dependencies;
        public IntPtr ServiceStartName;
        public IntPtr DisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceDelayedAutoStartInfo { public int DelayedAutoStart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceSidInfo { public uint ServiceSidType; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceFailureActionsFlag { public int FailureActionsOnNonCrashFailures; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScAction { public uint Type; public uint Delay; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceFailureActions
    {
        public uint ResetPeriod;
        public IntPtr RebootMessage;
        public IntPtr Command;
        public uint ActionCount;
        public IntPtr Actions;
    }

    private sealed class SafeServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private SafeServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeServiceHandle OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeServiceHandle CreateService(SafeServiceHandle manager, string serviceName,
        string displayName, uint desiredAccess, uint serviceType, uint startType, uint errorControl,
        string binaryPathName, string? loadOrderGroup, IntPtr tagId, string? dependencies,
        string? serviceStartName, string? password);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeServiceHandle OpenService(SafeServiceHandle manager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig(SafeServiceHandle service, uint serviceType, uint startType,
        uint errorControl, string? binaryPathName, string? loadOrderGroup, IntPtr tagId,
        string? dependencies, string? serviceStartName, string? password, string? displayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfig(SafeServiceHandle service, IntPtr config, uint bufferSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2(SafeServiceHandle service, uint infoLevel, IntPtr info);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(SafeServiceHandle service);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartService(SafeServiceHandle service, uint argumentCount, IntPtr arguments);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(SafeServiceHandle service, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(SafeServiceHandle service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    private static bool StartServiceNative(SafeServiceHandle service, uint count, IntPtr args) =>
        StartService(service, count, args);
}
