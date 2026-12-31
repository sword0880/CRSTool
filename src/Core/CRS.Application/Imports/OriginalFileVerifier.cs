using CRS.Application.Abstractions;
using System.Text.Json;

namespace CRS.Application;

/// <summary>只对比文件名与内容摘要，同时支持引用快照和完整快照。</summary>
internal sealed class OriginalFileVerifier(ICalculationEvidence evidence)
{
    internal void Verify(CalculationResult snapshot, IEnumerable<string> files, string? opening)
    {
        if (snapshot.InputRecoveryMode is not (InputRecoveryMode.ReimportOriginalFiles or InputRecoveryMode.CanonicalLocalSnapshot)
            || string.IsNullOrWhiteSpace(snapshot.CanonicalInputJson))
            throw new CrsException("当前计算没有可用于原始文件校验的输入摘要。");
        using var document = CanonicalInputReader.Read(snapshot);
        var expected = document.RootElement.GetProperty("files").EnumerateArray()
            .Select(e => (Name: e.GetProperty("name").GetString() ?? "", Sha: e.GetProperty("sha256").GetString() ?? ""))
            .OrderBy(v => v.Name, StringComparer.Ordinal).ThenBy(v => v.Sha, StringComparer.Ordinal).ToArray();
        var actualPaths = files.ToArray();
        var actual = actualPaths.Select(path => (Name: Path.GetFileName(path), Sha: evidence.FileHash(path)))
            .OrderBy(v => v.Name, StringComparer.Ordinal).ThenBy(v => v.Sha, StringComparer.Ordinal).ToArray();
        if (!expected.SequenceEqual(actual)) throw new CrsException("重新选择的活动报告与历史计算摘要不一致，请使用原始文件。");
        var expectedOpening = document.RootElement.GetProperty("opening");
        if (expectedOpening.ValueKind == JsonValueKind.Null)
        {
            if (opening is not null) throw new CrsException("历史计算未使用期初文件，不能额外加入期初来源。");
            return;
        }
        if (opening is null) throw new CrsException("历史计算使用了期初文件，请重新选择同一份文件。");
        var openingName = expectedOpening.GetProperty("name").GetString() ?? "";
        var openingSha = expectedOpening.GetProperty("sha256").GetString() ?? "";
        if (Path.GetFileName(opening) != openingName || evidence.FileHash(opening) != openingSha)
            throw new CrsException("重新选择的期初文件与历史计算摘要不一致，请使用原始 LOT 文件。");
    }
}
