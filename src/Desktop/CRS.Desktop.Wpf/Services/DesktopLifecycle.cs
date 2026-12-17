namespace CRS.DesktopClient.Services;

/// <summary>
/// Owns the desktop process lifecycle. Window lifetime, vault authentication and process exit
/// are separate transitions; UI code must never infer process exit from a window being closed.
/// All transitions are atomic so Windows session/power events may safely arrive more than once.
/// </summary>
public enum DesktopLifecycleState
{
    Starting,
    Locked,
    Authenticating,
    Active,
    Locking,
    Exiting,
    Updating
}

public sealed class DesktopLifecycle
{
    private readonly object sync = new();
    private DesktopLifecycleState state = DesktopLifecycleState.Starting;

    public DesktopLifecycleState State { get { lock(sync) return state; } }

    public bool TryBeginAuthentication()
    {
        lock(sync)
        {
            if(state is not (DesktopLifecycleState.Starting or DesktopLifecycleState.Locked)) return false;
            state=DesktopLifecycleState.Authenticating;
            return true;
        }
    }

    public bool CompleteAuthentication(bool authenticated)
    {
        lock(sync)
        {
            if(state!=DesktopLifecycleState.Authenticating) return false;
            state=authenticated ? DesktopLifecycleState.Active : DesktopLifecycleState.Locked;
            return true;
        }
    }

    public bool TryBeginLock()
    {
        lock(sync)
        {
            if(state!=DesktopLifecycleState.Active) return false;
            state=DesktopLifecycleState.Locking;
            return true;
        }
    }

    public bool CompleteLock()
    {
        lock(sync)
        {
            if(state!=DesktopLifecycleState.Locking) return false;
            state=DesktopLifecycleState.Locked;
            return true;
        }
    }

    public bool TryBeginExit()
    {
        lock(sync)
        {
            if(state is DesktopLifecycleState.Exiting or DesktopLifecycleState.Updating) return false;
            state=DesktopLifecycleState.Exiting;
            return true;
        }
    }

    public bool TryBeginUpdate()
    {
        lock(sync)
        {
            if(state!=DesktopLifecycleState.Active) return false;
            state=DesktopLifecycleState.Updating;
            return true;
        }
    }
}
