using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CRS.Infrastructure;

internal static class RealSampleAcceptance
{
    /// <summary>从用户授权的本地原件验收人工期望值；只保存摘要和金额核对结果，不复制原始报表。</summary>
    public static void Run(string manifestPath,string output)
    {
        // 人工基准必须完整填写，不能让遗漏字段自动成为零值期望。
        var options=new JsonSerializerOptions { PropertyNameCaseInsensitive=true,RespectRequiredConstructorParameters=true,
            AllowDuplicateProperties=false, RespectNullableAnnotations=true, UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow };
        var manifest=JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(manifestPath),options) ?? throw new Exception("真实验收清单为空。");
        if (manifest.SourceKind is not ("real-anonymized" or "real-private") || string.IsNullOrWhiteSpace(manifest.OwnerAttestation)
            || manifest.OwnerAttestation.TrimStart().StartsWith("请替换", StringComparison.Ordinal)
            || manifest.Broker is not ("IBKR" or "FUTU") || manifest.Files is null || manifest.Files.Length==0 || manifest.Expected is null || manifest.Details is null
            || !manifest.ScopeConfirmed || new[] { manifest.OpeningZero, !string.IsNullOrWhiteSpace(manifest.OpeningPath),
                !string.IsNullOrWhiteSpace(manifest.CarryPath) }.Count(selected => selected) != 1)
            throw new Exception("真实验收需声明真实来源及隐私类别、样本授权、完整账户范围、期初依据及人工期望值。");
        var directory=Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        string Resolve(string path)=>Path.GetFullPath(path,directory);
        var files=manifest.Files.Select(Resolve).ToArray();
        var opening = string.IsNullOrWhiteSpace(manifest.OpeningPath) ? null : Resolve(manifest.OpeningPath);
        var carryPath = string.IsNullOrWhiteSpace(manifest.CarryPath) ? null : Resolve(manifest.CarryPath);
        var originals = files.Concat(new[] { opening, carryPath }.OfType<string>()).ToArray();
        var before = originals.Select(Hash).ToArray();
        var review = manifest.Review;
        var evidence = Resolve(review.WorkpaperPath);
        var evidenceDigest = Hash(evidence);
        review.VerifySources(before, evidenceDigest);
        var result=CalculationServices.Create(WorkerExchangeRateLoader.Load(manifest.Year),manifest.Broker,manifest.Year)
            .Calculate(files,manifest.Year,manifest.OpeningZero,manifest.ScopeConfirmed,
                opening, carryPath is null ? null : CarryFiles.Read(carryPath));
        if (!before.SequenceEqual(originals.Select(Hash)) || evidenceDigest != Hash(evidence)) throw new InvalidDataException("核验期间原件发生变化。");
        if (result.Issues.Any(i=>i.Code=="INCOMPLETE_PERIOD")) throw new Exception("真实样本未覆盖全年。");
        if (!result.Complete || result.Rates.Any(r => !r.SourceConfirmed || r.Provisional))
            throw new InvalidDataException("资料或汇率未核实，不能签认全年结果。");
        review.VerifyRows(result.CoveredAccounts.ToArray(), result.CashChecks.Select(c => c with { File = "" }).ToArray(),
            result.PnlChecks.ToArray());
        manifest.Details.Verify(RealAmountDetails.From(result));
        var actual=new Expected(result.ImportedTradeCount??-1,result.Matches.Count,result.CoveredAccounts.Count,
            result.Summary.DividendCny,result.Summary.InterestCny,result.Summary.GainCny,result.Summary.SupplementTax,
            result.CashChecks.Count,result.PnlChecks.Count,result.ReconciliationStatus.ToString(),result.Issues.Select(i=>i.Code).Distinct().Order().ToArray());
        var expected=manifest.Expected with { IssueCodes=manifest.Expected.IssueCodes.Distinct().Order().ToArray() };
        if (actual with { IssueCodes = expected.IssueCodes } != expected ||
            !actual.IssueCodes.SequenceEqual(expected.IssueCodes)) throw new Exception("真实样本与人工核对结果不一致；请独立核对期望值，禁止以程序结果替换人工基准。");
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output,"real-sample.json"),JsonSerializer.Serialize(new
        {
            sourceKind=manifest.SourceKind,provenance="owner-attested; source authenticity not automatically verified",
            manifest.Year,manifest.Broker,createdUtc=DateTimeOffset.UtcNow, actual,
            // 文件名可能含账户号码，只记录索引及摘要。
            originals=before.Take(files.Length).Select((sha256,index)=>new { index,sha256 }),
            openingSha256=opening is null ? null : before[^1],
            carrySha256=carryPath is null ? null : before[^1], detailsVerified=true, workpaperSha256=evidenceDigest, releaseApproved=false
        },new JsonSerializerOptions { WriteIndented=true }));
        Console.WriteLine("真实全年样本金额、账户数量和对账状态与人工期望值一致；来源真实性仍由样本提供方核实。");
        static string Hash(string path) { using var stream=File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
    }
    private sealed record Manifest(string SourceKind,string OwnerAttestation,int Year,string Broker,string[] Files,
        bool OpeningZero,bool ScopeConfirmed,string? OpeningPath,Expected Expected, RealAmountDetails Details, IndependentReview Review)
    {
        public string? CarryPath { get; init; }
        // 兼容旧验收清单字段，但不再读取其 JSON 汇率目录。
        public string? ConfigDirectory { get; init; }
    }
    private sealed record Expected(int TradeCount,int MatchCount,int AccountCount,decimal DividendCny,decimal InterestCny,
        decimal GainCny,decimal SupplementTax,int CashCheckCount,int PnlCheckCount,string ReconciliationStatus,string[] IssueCodes);
}

internal sealed record IndependentReview(string Reviewer, bool SignedOff, bool IndependentRates,
    string WorkpaperPath, string WorkpaperSha256, string[] SourceSha256,
    string[] Accounts, CashReconciliation[] Cash, PnlReconciliation[] Pnl)
{
    // 空文件也有合法摘要。即使清单逐字匹配，零字节文件也不能充当原件或独立底稿。
    private static readonly string EmptyFileSha256 = Convert.ToHexString(SHA256.HashData(ReadOnlySpan<byte>.Empty));

    internal void VerifySources(string[] sources, string workpaper)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        if (sources.Length == 0 || sources.Contains(EmptyFileSha256, comparer) || comparer.Equals(workpaper, EmptyFileSha256))
            throw new InvalidDataException("签认所需的原件或独立底稿为空。");
        if (!SignedOff || !IndependentRates || string.IsNullOrWhiteSpace(Reviewer) ||
            !comparer.Equals(WorkpaperSha256, workpaper) || sources.Contains(workpaper, comparer) ||
            sources.Distinct(comparer).Count() != sources.Length || !sources.SequenceEqual(SourceSha256, comparer))
            throw new InvalidDataException("缺少独立签认、汇率依据，或底稿与原件摘要不符。");
    }

    internal void VerifyRows(string[] accounts, CashReconciliation[] cash, PnlReconciliation[] pnl)
    {
        if (Accounts.Length == 0 || Accounts.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("缺少复核账户。");
        RealAmountDetails.Compare(Accounts, accounts, "账户范围");
        RealAmountDetails.Compare(Cash, cash, "现金对账");
        RealAmountDetails.Compare(Pnl, pnl, "损益对账");
    }
}
