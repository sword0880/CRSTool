namespace CRS.Installer.Core.Transactions;

public enum UpgradeRecoveryAction
{
    Status,
    RetryCandidate,
    RestorePrevious,
    ResumeConfirmed
}

public sealed record UpgradeRecoveryEvidence(
    string ActiveReleaseSha256,
    bool CandidatePackageVerified,
    bool PreviousPackageVerified,
    bool BackupManifestVerified,
    bool LiveDataMatchesBackup);

public sealed record UpgradeRecoveryDecision(bool Allowed, string Code, string Reason, string? ExpectedActiveReleaseSha256);

/// <summary>
/// Pure recovery policy copied from the existing PowerShell safety semantics.
/// It decides whether an action is permissible; it does not mutate files or start services.
/// </summary>
public static class UpgradeRecoveryPolicy
{
    /// <summary>只根据持久事务阶段提供可能动作；执行时仍需核验实际发行、快照与数据证据。</summary>
    public static string[] PotentialActions(WorkerUpgradeRecord record)
    {
        if (record.Stage is "Committed" or "RolledBack") return ["Status", "ResumeConfirmed"];
        var actions = new List<string> { "Status" };
        if (record.BackupManifestHash is not null && record.Stage != "RollingBack")
            actions.Add("RetryCandidate");
        if (!record.NewFactsPossible &&
            (record.BackupManifestHash is not null || record.Stage is not ("BackedUp" or "Staged" or "Switched")))
            actions.Add("RestorePrevious");
        return actions.ToArray();
    }

    public static UpgradeRecoveryDecision Evaluate(
        WorkerUpgradeRecord record,
        UpgradeRecoveryAction action,
        UpgradeRecoveryEvidence evidence)
    {
        var terminal = record.Stage is "Committed" or "RolledBack";
        var expectedActive = record.Stage == "RolledBack"
            ? record.PreviousReleaseHash
            : record.CandidateReleaseHash;

        if (action == UpgradeRecoveryAction.Status)
            return new(true, "STATUS_ONLY", "Status is read-only and does not infer or execute a recovery action.", expectedActive);

        if (action == UpgradeRecoveryAction.ResumeConfirmed)
        {
            if (!terminal)
                return Deny("TRANSACTION_UNRESOLVED", "Only Committed or RolledBack transactions may resume normal service.");
            if (!HashEquals(evidence.ActiveReleaseSha256, expectedActive))
                return Deny("ACTIVE_RELEASE_MISMATCH", "The active program does not match the already confirmed transaction generation.");
            if (record.Stage == "Committed" && !evidence.CandidatePackageVerified)
                return Deny("CANDIDATE_NOT_VERIFIED", "The committed candidate package could not be re-verified.");
            if (record.Stage == "RolledBack" && !evidence.PreviousPackageVerified)
                return Deny("PREVIOUS_NOT_VERIFIED", "The rolled-back previous package could not be re-verified.");
            return new(true, "RESUME_CONFIRMED", "The terminal generation and active release fingerprint agree.", expectedActive);
        }

        if (terminal)
            return Deny("TRANSACTION_TERMINAL", "A terminal transaction cannot be retried or rolled back; use ResumeConfirmed.");

        if (action == UpgradeRecoveryAction.RetryCandidate)
        {
            if (record.Stage == "RollingBack")
                return Deny("ROLLBACK_IN_PROGRESS", "Finish the interrupted rollback before another upgrade.");
            if (!evidence.BackupManifestVerified)
                return Deny("BACKUP_NOT_VERIFIED", "The original data snapshot must be verified before retrying the candidate.");
            if (!evidence.CandidatePackageVerified)
                return Deny("CANDIDATE_NOT_VERIFIED", "The candidate package and its release fingerprint must be verified.");
            return new(true, "RETRY_CANDIDATE", "Candidate retry is allowed only with a verified candidate and verified original snapshot.", record.CandidateReleaseHash);
        }

        if (action == UpgradeRecoveryAction.RestorePrevious)
        {
            if (record.NewFactsPossible)
                return Deny("NEW_FACTS_POSSIBLE", "The candidate may have written new facts; automatic rollback is prohibited.");
            if (!evidence.PreviousPackageVerified)
                return Deny("PREVIOUS_NOT_VERIFIED", "The previous program generation must be verified before restoring it.");
            if (record.BackupManifestHash is not null &&
                (!evidence.BackupManifestVerified || !evidence.LiveDataMatchesBackup))
                return Deny("LIVE_DATA_DIFFERS_FROM_BACKUP", "Live data must exactly match the verified stop-time snapshot before a safe code rollback.");
            if (record.BackupManifestHash is null && record.Stage is "BackedUp" or "Staged" or "Switched")
                return Deny("BACKUP_MISSING", "This transaction stage requires a verified snapshot before rollback.");
            return new(true, "RESTORE_PREVIOUS", "Only the program generation may be restored; the existing database is never overwritten.", record.PreviousReleaseHash);
        }

        return Deny("ACTION_UNKNOWN", "Unsupported recovery action.");

        static UpgradeRecoveryDecision Deny(string code, string reason) => new(false, code, reason, null);
    }

    private static bool HashEquals(string left, string right) =>
        left.Length == 64 && right.Length == 64 &&
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
