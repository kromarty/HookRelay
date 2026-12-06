namespace HookRelay.Infrastructure.Services;

public sealed record CursorPage<T>(IReadOnlyList<T> Items, string? NextCursor);

public sealed record ValidationFailure(IReadOnlyDictionary<string, string[]> Errors)
{
    public static ValidationFailure ForField(string field, string message) =>
        new(new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            [field] = [message]
        });
}
