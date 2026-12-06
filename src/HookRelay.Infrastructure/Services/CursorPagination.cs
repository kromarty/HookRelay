using System.Buffers.Text;

namespace HookRelay.Infrastructure.Services;

public static class CursorPagination
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public static bool IsValidLimit(int limit) => limit is >= 1 and <= MaxLimit;

    public static string EncodeCursor(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        return Base64Url.EncodeToString(bytes);
    }

    public static bool TryDecodeCursor(string? cursor, out Guid id)
    {
        id = Guid.Empty;
        if (string.IsNullOrWhiteSpace(cursor) || cursor.Length > 32 || !Base64Url.IsValid(cursor))
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[24];
        if (!Base64Url.TryDecodeFromChars(cursor, bytes, out var bytesWritten) || bytesWritten != 16)
        {
            return false;
        }

        id = new Guid(bytes[..16], bigEndian: true);
        return id != Guid.Empty;
    }
}
