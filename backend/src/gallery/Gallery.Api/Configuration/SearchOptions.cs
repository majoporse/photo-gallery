namespace Gallery.Api.Configuration;

public sealed class SearchOptions
{
    public const string SectionName = "Search";

    public int MaxQueryLength { get; init; } = 200;
}
