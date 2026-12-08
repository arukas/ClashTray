using System.Buffers;

namespace ClashTray.Core;

internal static class BoundedStreamCopy
{
    internal static async Task<byte[]> ReadBytesAsync(
        Stream source, long limit, string limitMessage, CancellationToken cancellationToken)
    {
        using MemoryStream output = new();
        await CopyAsync(source, output, limit, limitMessage, cancellationToken).ConfigureAwait(false);
        return output.ToArray();
    }

    internal static async Task CopyAsync(
        Stream source, Stream output, long limit, string limitMessage, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            long remaining = limit;
            while (true)
            {
                int request = remaining >= buffer.Length ? buffer.Length : (int)remaining + 1;
                int count = await source.ReadAsync(buffer.AsMemory(0, request), cancellationToken).ConfigureAwait(false);
                if (count == 0) { return; }
                if (count > remaining) { throw new InvalidDataException(limitMessage); }
                await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                remaining -= count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
