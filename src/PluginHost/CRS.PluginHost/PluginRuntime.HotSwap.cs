using System.IO;
using System.Reflection;
using CRS.Plugin.Abstractions;
using CRS.Plugin.Wpf;

namespace CRS.PluginHost;

public enum PluginHotSwapState { Activated, Deferred, RequiresRestart, Failed, NoPending }
public sealed record PluginHotSwapResult(PluginHotSwapState State, string Message)
{
    // Full exception for internal acceptance and diagnostics, not UI text.
    internal Exception? Failure { get; init; }
}

public sealed partial class PluginRuntime
{
    private readonly SemaphoreSlim hotSwapGate = new(1);
    // WPF may retain BAML/type caches. Do not claim unloading; cap generations even across lock/unlock.
    private static readonly Dictionary<string, int> HotSwapAttempts = new(StringComparer.Ordinal);
    private const int MaxHotSwapsPerProcess = 2;
    // Internal acceptance seam: production always calls the old plugin's real StopAsync.
    internal Func<IPluginSession, CancellationToken, Task> StopOldForHotSwapAsync { get; set; } =
        static (session, token) => session.StopAsync(token).AsTask();

    public async Task<PluginHotSwapResult> TryHotSwapAsync(string id, Func<bool> canSwitch, CancellationToken token = default)
    {
        if (stopped || cancelled || startup is not { IsCompletedSuccessfully: true }) return Deferred("插件宿主尚未就绪。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, runtimeLifetime.Token);
        await hotSwapGate.WaitAsync(linked.Token);
        try
        {
            if (stopped || cancelled || !canSwitch() || !IsEnabledForNextStart(id)) return Deferred("等待离开当前插件页面并完成操作。");
            if (desktopUpdates?.GetValueOrDefault(id) is not { } store || store.PendingForHotSwap() is not { } pending)
                return new(PluginHotSwapState.NoPending, "没有等待激活的插件版本。");
            var old = sessions.SingleOrDefault(item => item.Status.Id == id);
            if (old is null || old.Status.State != PluginState.Started)
                return Restart("插件当前未处于可热切换的运行状态。");
            var pageValidator = validatePage;
            if (pageValidator is null)
                return Restart("宿主未配置页面验证器，候选版本需要重启后应用。");
            var layout = new PluginStorageLayout(storageRoot, id);
            var hasStorageTransaction = layout.Coordinator.Read() is not null || layout.Coordinator.Active() is not null;
            int attempts;
            lock (HotSwapAttempts) attempts = HotSwapAttempts.GetValueOrDefault(id);
            PluginManifest manifest;
            var timer = new LoadTimer(this, id, "热切换校验与资格检查");
            try
            {
                manifest = await Task.Run(() => store.VerifyPendingForHotSwap(pending), linked.Token);
                var eligibility = PluginHotSwapPolicy.Evaluate(
                    old.Manifest,
                    manifest,
                    store.PendingSupportsHotSwap,
                    validatePage is not null,
                    hasStorageTransaction,
                    StableNativeDependencies(old, pending, store.PackageRoot),
                    attempts,
                    MaxHotSwapsPerProcess);
                timer.Next("热切换准备");
                if (!eligibility.IsEligible) return Restart(eligibility.Reason ?? "候选版本不满足热切换条件。");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            { timer.Next("",error); return Restart("候选程序集需要在新进程中核验：" + error.GetType().Name) with { Failure = error }; }
            // The user may navigate while package hashing runs. The shell disables the target menu
            // during the switch, and this second guard protects other callers as well.
            if (!canSwitch() || linked.IsCancellationRequested) return Deferred("等待插件空闲后热切换。");
            VerifiedPluginLoad? candidateLoad = null;
            IPluginSession? candidateSession = null;
            PublicHttpGateway? candidateHttp = null;
            CancellationTokenSource? candidateLifetime = null;
            var began = false;
            var oldStopping = false;
            var validating = true;
            try
            {
                store.BeginHotSwap(pending); began = true;
                lock (HotSwapAttempts) HotSwapAttempts[id] = HotSwapAttempts.GetValueOrDefault(id) + 1;
                timer.Next("热切换加载程序集");
                candidateLoad = new(store.PackageRoot, pending, manifest, sideBySide: true);
                timer.Next("热切换创建会话");
                candidateLifetime = CancellationTokenSource.CreateLinkedTokenSource(runtimeLifetime.Token);
                candidateHttp = new();
                candidateSession = candidateLoad.Entry.CreateSession(new PluginContext(id, new PluginJobs(candidateLifetime.Token),
                    layout.Paths(manifest.Version, "legacy", candidateLifetime.Token), candidateHttp,
                    new Diagnostics((_, _) => { }), manifest.RequestedCapabilities)
                    { PageSample = sample => ObservePage?.Invoke(id, validating, sample) });
                timer.Next("热切换启动会话");
                await candidateSession.StartAsync(candidateLifetime.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(15), linked.Token);
                timer.Next("热切换注册路由");
                if (candidateSession is not IPluginWpfSession wpf) throw new InvalidDataException("候选缺少 WPF 会话。");
                var pages = wpf.GetPages();
                if (pages.Count == 0 || pages.Any(p => string.IsNullOrWhiteSpace(p.RouteKey) || p.RouteKey.Contains(':')) ||
                    pages.Select(p => p.RouteKey).Distinct(StringComparer.Ordinal).Count() != pages.Count)
                    throw new InvalidDataException("候选导航路由无效。");
                var hosted = pages.Select(p => new HostedPage(id, p)).ToArray();
                timer.Next("热切换验证页面");
                foreach (var page in hosted) await pageValidator(page, linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                if (!canSwitch()) throw new InvalidOperationException("候选验证期间插件已不再空闲。");
                // Do not expose candidate routes or commit until old UI work is cancelled and stopped.
                timer.Next("停止旧会话");
                oldStopping = true;
                old.Lifetime.Cancel();
                using (var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                {
                    await StopOldForHotSwapAsync(old.Session, stopTimeout.Token).WaitAsync(stopTimeout.Token);
                    await old.Session.DisposeAsync().AsTask().WaitAsync(stopTimeout.Token);
                }
                timer.Next("热切换提交版本");
                var replacement = new Running(candidateSession, candidateLifetime, candidateHttp, old.Status, candidateLoad,
                    old.Lease, pending, manifest, store.PackageRoot);
                store.Confirm(pending, sideBySide: true);
                candidateLoad.RememberCommittedGeneration();
                sessions[sessions.IndexOf(old)] = replacement;
                Pages.RemoveAll(page => page.PluginId == id);
                if (!cancelled) Pages.AddRange(hosted);
                old.Status.Version = manifest.Version;
                old.Status.State = PluginState.Started; old.Status.Error = null; old.Status.Failure = null;
                old.Status.RecoveryMessage = $"{manifest.Version} 已热更新。";
                validating = false;
                timer.Next("");
                // Transfer the single storage lease to the replacement; the old CLR assembly stays resident.
                candidateSession = null; candidateLifetime = null; candidateHttp = null; candidateLoad = null;
                // The selection is committed and the replacement owns the lease. A later
                // wrapper-cleanup failure must never reject an already committed generation.
                try { old.Http.Dispose(); } catch { store.RequireRestart(); }
                try { old.Lifetime.Dispose(); } catch { store.RequireRestart(); }
                try { old.Load.Dispose(); } catch { store.RequireRestart(); }
                if (store.RestartRequired)
                    old.Status.RecoveryMessage += " 旧版本资源清理异常，建议重启 WPF。";
                return new(PluginHotSwapState.Activated, old.Status.RecoveryMessage);
            }
            catch (Exception error)
            {
                timer.Next("", error);
                // A candidate that fails validation must be stopped before we claim the old
                // generation is safe to keep. If candidate cleanup fails, both generations may
                // still own work/resources, so persist restart-required recovery instead.
                var candidateCleanupSucceeded = true;
                try { candidateLifetime?.Cancel(); }
                catch { candidateCleanupSucceeded = false; }
                if (candidateSession is not null)
                {
                    try
                    {
                        using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await candidateSession.StopAsync(cleanupTimeout.Token).AsTask().WaitAsync(cleanupTimeout.Token);
                        await candidateSession.DisposeAsync().AsTask().WaitAsync(cleanupTimeout.Token);
                        candidateSession = null;
                    }
                    catch { candidateCleanupSucceeded = false; }
                }
                // Once old shutdown starts, its in-memory session is no longer a safe rollback target.
                var safe = !oldStopping && candidateCleanupSucceeded;
                if (began)
                {
                    try { store.Reject(pending, canLoadPreviousInThisProcess: safe); }
                    catch { safe = false; store.RequireRestart(); }
                }
                else { safe = false; store.RequireRestart(); }
                if (!safe)
                {
                    Pages.RemoveAll(page => page.PluginId == id);
                    old.Status.State = PluginState.Failed; old.Status.Error = error.GetType().Name;
                    old.Status.RecoveryMessage = "热切换未完成，请重启 WPF 执行恢复。";
                    old.Status.Failure = error;
                    return Restart(old.Status.RecoveryMessage) with { Failure = error };
                }
                old.Status.RecoveryMessage = "候选启动失败，已保留旧版本：" + error.GetType().Name;
                return new(PluginHotSwapState.Failed, old.Status.RecoveryMessage) { Failure = error };
            }
            finally
            {
                // A timed-out stop may still be running; do not invoke StopAsync again.
                try { candidateHttp?.Dispose(); } catch { store.RequireRestart(); }
                try { candidateLifetime?.Dispose(); } catch { store.RequireRestart(); }
                try { candidateLoad?.Dispose(); } catch { store.RequireRestart(); }
            }

            PluginHotSwapResult Restart(string message) => new(PluginHotSwapState.RequiresRestart, message);
        }
        finally { hotSwapGate.Release(); }
        static PluginHotSwapResult Deferred(string message) => new(PluginHotSwapState.Deferred, message);
    }

    /// <summary>Immediately stops any currently running plugin whose exact active package has been revoked.</summary>
    public async Task<IReadOnlyList<string>> StopRevokedPluginsAsync(CancellationToken token = default)
    {
        if (stopped || cancelled || startup is not { IsCompletedSuccessfully: true }) return [];
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, runtimeLifetime.Token);
        await hotSwapGate.WaitAsync(linked.Token);
        try
        {
            var stoppedIds = new List<string>();
            foreach (var item in sessions.Where(item => item.Status.State == PluginState.Started).ToArray())
            {
                linked.Token.ThrowIfCancellationRequested();
                if (desktopUpdates?.GetValueOrDefault(item.Status.Id) is not { } store)
                    continue;
                var revocationInvalid = false;
                try
                {
                    if (!store.IsRevoked(item.Manifest.Version, item.PackageRoot, item.Package))
                        continue;
                }
                catch (Exception error) when (error is InvalidDataException or IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
                {
                    // An unreadable or corrupted revocation snapshot must not leave an active plugin running.
                    revocationInvalid = true;
                    store.RequireRestart();
                    item.Status.Failure = error;
                }

                Pages.RemoveAll(page => page.PluginId == item.Status.Id);
                item.Status.State = PluginState.Stopping;
                item.Status.Error = nameof(InvalidDataException);
                item.Status.RecoveryMessage = revocationInvalid
                    ? "管理员撤销清单缓存无法验证，正在停止插件。"
                    : "当前运行版本已被管理员撤销，正在停止插件。";
                try
                {
                    item.Lifetime.Cancel();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await item.Session.StopAsync(timeout.Token).AsTask().WaitAsync(timeout.Token);
                    await item.Session.DisposeAsync().AsTask().WaitAsync(timeout.Token);
                    sessions.Remove(item);
                    item.Http.Dispose();
                    item.Lifetime.Dispose();
                    item.Load.Dispose();
                    item.Lease.Dispose();
                    item.Status.State = PluginState.Failed;
                    item.Status.RecoveryMessage = revocationInvalid
                        ? "管理员撤销清单缓存无法验证，插件已停止。修复缓存并重启 WPF。"
                        : "当前版本已被管理员撤销，插件已停止。安装未撤销版本后重启 WPF。";
                    stoppedIds.Add(item.Status.Id);
                }
                catch (Exception error)
                {
                    store.RequireRestart();
                    item.Status.State = PluginState.Failed;
                    item.Status.Failure = error;
                    item.Status.RecoveryMessage = "插件版本已撤销，但停止过程未能确认完成；已取消插件任务并隐藏页面，请立即重启 WPF。";
                    stoppedIds.Add(item.Status.Id);
                }
            }
            return stoppedIds;
        }
        finally { hotSwapGate.Release(); }
    }

    private static bool StableNativeDependencies(Running old, TrustedPackage candidate, string root)
    {
        // A process-global native module may still be in use. Changed or newly introduced native
        // code is not eligible for this in-process path. Managed dependencies are checked separately.
        var directory = PackageVerifier.Resolve(root, candidate.Directory);
        foreach (var (relative, hash) in candidate.Sha256)
        {
            if (!relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            var path = PackageVerifier.Resolve(directory, relative);
            try { _ = AssemblyName.GetAssemblyName(path); continue; }
            catch (BadImageFormatException) { }
            if (old.Package.Sha256.TryGetValue(relative, out var previous) && string.Equals(previous, hash, StringComparison.OrdinalIgnoreCase)) continue;
            return false;
        }
        return true;
    }
}
