using CRS.Maintenance;
namespace CRS.Worker.Service;

public sealed partial class WorkerDataCleanup
{
    private void Phase(Operation operation,string phase,string message)
    {
        lock(stateGate)operation.Status=operation.Status with
        {
            Message=message,UpdatedAt=Now,
            Progress=(operation.Status.Progress??new(phase,null)) with{Phase=phase,CurrentItem=null}
        };
        CheckpointTask(operation);
    }
    private void CurrentItem(Operation operation,string path)
    {
        operation.Pacer?.Checkpoint();
        var relative=Path.GetRelativePath(root,path);
        lock(stateGate)operation.Status=operation.Status with
        {UpdatedAt=Now,Progress=(operation.Status.Progress??new("Scanning",null)) with{CurrentItem=relative}};
        CheckpointProgress(operation);
    }
    private void ScannedFile(Operation operation,FileInfo file)
    {
        operation.Pacer?.Checkpoint();
        var relative=Path.GetRelativePath(root,file.FullName);var length=file.Length;
        lock(stateGate)
        {
            var progress=operation.Status.Progress??new("Scanning",null);
            operation.Status=operation.Status with{UpdatedAt=Now,Progress=progress with
            {CurrentItem=relative,ScannedFiles=checked(progress.ScannedFiles+1),ScannedBytes=checked(progress.ScannedBytes+length)}};
        }
        CheckpointProgress(operation);
    }
    private void Verified(Operation operation,int bytes,bool completed=false)
    {
        operation.Pacer?.Checkpoint();
        lock(stateGate)
        {
            var progress=operation.Status.Progress??new("Verifying",null);
            operation.Status=operation.Status with{UpdatedAt=Now,Progress=progress with
            {VerifiedBytes=checked(progress.VerifiedBytes+bytes),VerifiedFiles=checked(progress.VerifiedFiles+(completed?1:0))}};
        }
        CheckpointProgress(operation);
    }
    private void CheckpointProgress(Operation operation)
    {
        if(operation.BackgroundTask&&System.Diagnostics.Stopwatch.GetElapsedTime(operation.LastTaskCheckpoint)>=TimeSpan.FromSeconds(15))
            CheckpointTask(operation);
    }
}
