namespace HookRelay.Api.Contracts;

public sealed record PagedResponse<T>(IReadOnlyList<T> Items, string? NextCursor);

