using System.Buffers;
using System.Text.Json;

namespace ClashTray.Core;

/// <summary>Reads the first complete nonblank JSON line from a live metric stream.</summary>
internal static class MetricRecordReader
{
    internal static async Task<JsonDocument> ReadAsync(HttpContent content, string path, int limit, CancellationToken cancellationToken)
    {
        await using Stream input = await content.ReadAsStreamAsync(cancellationToken);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(512);
        int used = 0;
        bool received = false;
        try
        {
            while (true)
            {
                if (used == buffer.Length)
                {
                    byte[] larger = ArrayPool<byte>.Shared.Rent(checked(used + 1));
                    buffer.CopyTo(larger, 0);
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                    buffer = larger;
                }

                int read = await input.ReadAsync(buffer.AsMemory(used), cancellationToken);
                if (read == 0)
                {
                    throw received
                        ? new MihomoStreamException(path, MihomoStreamFailureKind.DisconnectedBeforeRecord, $"Mihomo {path} 在首条完整 JSON 行之前断开连接。")
                        : new MihomoStreamException(path, MihomoStreamFailureKind.EmptyResponse, $"Mihomo {path} 返回空响应。");
                }

                received = true;
                int end = used + read;
                int start = 0;
                int scan = used;
                while (true)
                {
                    int newline = Array.IndexOf(buffer, (byte)'\n', scan, end - scan);
                    int length = (newline < 0 ? end : newline) - start;
                    if (length > limit)
                    {
                        throw new MihomoStreamException(path, MihomoStreamFailureKind.RecordTooLarge,
                            $"Mihomo {path} 单条指标记录超过 {limit} 字节限制。");
                    }
                    if (newline < 0)
                    {
                        if (start != 0) { buffer.AsSpan(start, length).CopyTo(buffer); }
                        used = length;
                        break;
                    }
                    if (buffer.AsSpan(start, length).ContainsAnyExcept((byte)' ', (byte)'\t', (byte)'\r'))
                    {
                        // JsonDocument borrows its input. Only the complete record escapes the pool.
                        return JsonDocument.Parse(buffer.AsSpan(start, length).ToArray());
                    }
                    start = scan = newline + 1;
                }
            }
        }
        catch (JsonException exception)
        {
            throw new MihomoStreamException(path, MihomoStreamFailureKind.InvalidJson,
                $"Mihomo {path} 首条指标记录不是有效 JSON。", exception);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
