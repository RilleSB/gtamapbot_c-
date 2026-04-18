namespace GtaMapTelegramBot.Models;

public sealed record GtaPoint(double X, double Y);

public sealed record GtaNamedPoint(string Name, double X, double Y);

public sealed record GtaSubcategoryDetails(
    string Slug,
    string Title,
    IReadOnlyList<GtaNamedPoint> Points);

public sealed record GtaGroupSummary(
    string Group,
    string Title,
    int PointCount);

public sealed record GtaGroupsSnapshot(
    IReadOnlyList<GtaGroupSummary> Groups,
    DateTimeOffset FetchedAtUtc,
    string SourceTimestampUtc);

public sealed record GtaGroupDetails(
    string Group,
    string Title,
    IReadOnlyList<GtaSubcategoryDetails> Subcategories,
    DateTimeOffset FetchedAtUtc,
    string SourceTimestampUtc)
{
    public IReadOnlyList<GtaPoint> Points =>
        Subcategories
            .SelectMany(sub => sub.Points)
            .Select(point => new GtaPoint(point.X, point.Y))
            .ToArray();
}
