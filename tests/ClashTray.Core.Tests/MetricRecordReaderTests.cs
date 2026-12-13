using System.Text;
using System.Text.Json;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class MetricRecordReaderTests
{
    [TestMethod]
    public async Task FirstRecordIsIndependentOfChunkingAndLaterBufferReuse()
    {
        int[] sizes = [0, 1, 490, 510, 511, 512, 513, 1023, 4096];
        int[] chunks = [1, 2, 7, 511, 512, 513, 4096];
        string[] endings = ["\n", "\r\n"];
        IEnumerable<(int, int, string)> cases =
            from length in sizes from block in chunks from ending in endings
            select (length, block, ending);
        foreach ((int size, int chunk, string newline) in cases)
        {
            string payload = new string('x', size) + "流量";
            string line = $"{{\"name\":\"{payload}\",\"up\":0}}{newline}";
            int limit = Encoding.UTF8.GetByteCount(line) - 1;
            string input = " \r\n\t\n" + line + "invalid\n";
            using JsonDocument first = await ReadAsync(input, chunk, limit);
            MihomoStreamException error = await Assert.ThrowsExactlyAsync<MihomoStreamException>(
                () => ReadAsync(input, chunk, limit - 1));
            Assert.AreEqual(MihomoStreamFailureKind.RecordTooLarge, error.Kind);
            using JsonDocument later = await ReadAsync("{\"up\":999}\n", chunk, limit);
            Assert.AreEqual(999, later.RootElement.GetProperty("up").GetInt32());
            Assert.AreEqual(payload, first.RootElement.GetProperty("name").GetString());
            Assert.AreEqual(0, first.RootElement.GetProperty("up").GetInt32());
        }
    }

    private static async Task<JsonDocument> ReadAsync(string input, int chunk, int limit)
    {
        using StreamContent content = new(new ChunkStream(Encoding.UTF8.GetBytes(input), chunk));
        return await MetricRecordReader.ReadAsync(content, "/traffic", limit, CancellationToken.None);
    }

    private sealed class ChunkStream(byte[] bytes, int chunk) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(chunk, buffer.Length)], cancellationToken);
    }
}
