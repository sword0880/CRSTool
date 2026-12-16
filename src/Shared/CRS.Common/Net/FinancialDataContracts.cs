namespace CRS.Common.Net;

public sealed record FinancialDataSettings(bool Enabled, bool HasKey, long Revision, string Status, DateTimeOffset? LastSuccess);
public sealed record FinancialDataEdit(bool Enabled, long Revision, string? ApiKey, bool ClearKey = false)
{
    public override string ToString() => $"FinancialDataEdit {{ Enabled={Enabled}, Revision={Revision} }}";
}
public sealed record FinancialDataRequest(string Kind, string Code, DateOnly? From = null, DateOnly? To = null);
public sealed record FinancialDataReply(string Status, byte[]? Response = null);

public interface IFinancialDataGateway
{
    Task<FinancialDataSettings> ReadSettingsAsync(CancellationToken token);
    Task<FinancialDataReply> FetchAsync(FinancialDataRequest request, CancellationToken token);
}
