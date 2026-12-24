using CRS.Update.Contracts;
using System.Runtime.InteropServices;

namespace CRS.Installer.Windows.Services;

public sealed partial class WindowsServiceManager
{
    private const string AgentName = PluginActivationRequest.Service;
    private static string AgentPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "CRS", "WorkerInstaller", "CRS.Installer.Windows.exe");
    private static string AgentCommand => $"\"{AgentPath}\" --update-agent";

    internal static bool IsRunningWorker(uint processId)
    {
        using var worker = OpenServiceHandle(DefaultServiceName, ServiceQueryStatus);
        return processId != 0 && QueryServiceStatusEx(worker, 0, out var status, Marshal.SizeOf<ProcessStatus>(), out _) &&
            status.Status.CurrentState == 4 && status.ProcessId == processId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessStatus
    {
        public ServiceStatus Status;
        public uint ProcessId, Flags;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(SafeServiceHandle service, int level, out ProcessStatus status, int size, out int needed);

    // Called only under the deployment mutex. Never take over a foreign service registration.
    internal bool StopAgentForReplacement()
    {
        var state = GetRegistrationState(AgentName);
        if (state == WorkerServiceRegistrationState.Missing) return false;
        if (state == WorkerServiceRegistrationState.MarkedForDeletion)
        {
            WaitForDeletion(AgentName);
            return false;
        }
        VerifyService(AgentName, AgentCommand, "LocalSystem", false);
        if (state == WorkerServiceRegistrationState.Stopped) return false;
        StopAndWait(TimeSpan.FromSeconds(30), AgentName);
        return true;
    }

    internal void RemoveAgent()
    {
        StopAgentForReplacement();
        if (GetRegistrationState(AgentName) != WorkerServiceRegistrationState.Missing) Delete(AgentName);
    }

    internal void EnsureAgent()
    {
        EnsureNoReparsePoints(AgentPath);
        if (!File.Exists(AgentPath)) throw new FileNotFoundException("Missing installed update agent.", AgentPath);
        if (GetRegistrationState(AgentName) == WorkerServiceRegistrationState.Missing)
        {
            using var manager = OpenSCManager(null, null, ScManagerConnect | ScManagerCreateService);
            if (manager.IsInvalid) ThrowLastError("OpenSCManager");
            using var service = CreateService(manager, AgentName, "小财牛升级代理",
                ServiceChangeConfig | ServiceStart | DeleteAccess, ServiceWin32OwnProcess, ServiceAutoStart, ServiceErrorNormal,
                AgentCommand, null, IntPtr.Zero, null, "LocalSystem", null);
            if (service.IsInvalid) ThrowLastError("CreateService(CRSUpdateAgent)");
            try
            {
                ConfigureDelayedAutomaticStart(service);
                ConfigureFailureActions(service);
                ConfigureFailureActionsFlag(service);
            }
            catch { _ = DeleteService(service); throw; }
        }
        VerifyService(AgentName, AgentCommand, "LocalSystem", false);
        Enable(AgentName);
        StartAndWait(TimeSpan.FromSeconds(30), AgentName);
    }
}
