namespace Gallery.Api.Configuration;

public sealed class SearchOptions
{
    public const string SectionName = "Search";

    public int MaxQueryLength { get; init; } = 200;
    public int PermitLimit { get; init; } = 30;
    public int WindowSeconds { get; init; } = 60;
}
