using System.Text;

namespace ClashTray.Core;

internal static class ServiceMessageReader
{
    // Each end consumes one message per connection. The final read may include characters after its newline.
    public static async Task<string?> ReadLineAsync(StreamReader reader, int maximumCharacters, CancellationToken cancellationToken)
    {
        StringBuilder builder = new();
        char[] buffer = new char[1024];
        while (true)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (count == 0) { return builder.Length == 0 ? null : builder.ToString().TrimEnd('\r'); }
            ReadOnlySpan<char> part = buffer.AsSpan(0, count);
            int newline = part.IndexOf('\n');
            if (newline >= 0) { part = part[..newline]; }
            if (part.Length > maximumCharacters - builder.Length)
            {
                throw new InvalidDataException("Service message exceeded the size limit.");
            }
            builder.Append(part);
            if (newline >= 0) { return builder.ToString().TrimEnd('\r'); }
        }
    }
}
