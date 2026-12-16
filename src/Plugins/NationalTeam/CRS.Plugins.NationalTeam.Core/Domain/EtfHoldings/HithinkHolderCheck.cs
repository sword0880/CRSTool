namespace CRS.Plugins.NationalTeamWatch.Domain;

public sealed record HithinkHolderRow(int Rank, string Name, DateOnly ReportDate, DateOnly PublishDate, decimal? Shares, decimal? Percent,
    decimal? ReviewedShares, string Check);

public sealed record HithinkHolderCheck(EtfKey Key, DateTimeOffset? CapturedAt, string? RequestId, IReadOnlyList<HithinkHolderRow> Rows,
    IReadOnlyList<string> MissingReviewedAccounts);
