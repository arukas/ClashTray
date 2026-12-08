namespace ClashTray.Core.Tests;

[TestClass]
public sealed class BoundedStreamCopyTests
{
    [TestMethod]
    public async Task EveryChunkSizeHonorsTheLimitAndConsumesAtMostOneExcessByte()
    {
        foreach (int limit in new[] { 0, 1, 17, 1024, 16_383, 16_384, 16_385 })
        {
            foreach (int length in new[] { Math.Max(0, limit - 1), limit, limit + 1, limit + 19 })
            {
                byte[] payload = Enumerable.Range(0, length).Select(i => (byte)(i % 251)).ToArray();
                foreach (int chunk in new[] { 1, 17, 16_384, 32_768 })
                {
                    using ChunkedStream input = new(payload, chunk);
                    using MemoryStream output = new();
                    if (length <= limit)
                    {
                        await BoundedStreamCopy.CopyAsync(input, output, limit, "limit", CancellationToken.None);
                        CollectionAssert.AreEqual(payload, output.ToArray());
                    }
                    else
                    {
                        InvalidDataException error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                            BoundedStreamCopy.CopyAsync(input, output, limit, "limit", CancellationToken.None));
                        Assert.AreEqual("limit", error.Message);
                        Assert.AreEqual(limit + 1L, input.Position);
                        Assert.IsTrue(output.Length <= limit);
                    }
                }
            }
        }
    }

    private sealed class ChunkedStream(byte[] bytes, int chunk) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunk)], cancellationToken);
    }
}
