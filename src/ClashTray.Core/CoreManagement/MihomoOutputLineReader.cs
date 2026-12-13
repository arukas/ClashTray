using System.Text;

namespace ClashTray.Core;

internal static class MihomoOutputLineReader
{
    private const int MaxLogLineCharacters = 64 * 1024;

    internal static async Task DrainValidationOutputAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        char[] buffer = new char[8 * 1024];
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken) > 0)
        {
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031",
        Justification = "Report read failures from redirected process output after bounded pipe cleanup.")]
    internal static async Task DrainOutputAsync(
        TextReader reader,
        bool isError,
        Action<string, bool> logLine,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(logLine);
        try
        {
            await DrainLinesAsync(reader, isError, logLine, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            logLine(
                $"[ClashTray] Mihomo 输出读取中断：{ErrorSanitizer.Sanitize(exception)}",
                true);
        }
    }

    private static async Task DrainLinesAsync(
        TextReader reader, bool isError, Action<string, bool> logLine, CancellationToken cancellationToken)
    {
        char[] buffer = new char[4096];
        StringBuilder pending = new();
        bool truncated = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (count == 0)
            {
                EmitPending();
                return;
            }

            ReadOnlySpan<char> remaining = buffer.AsSpan(0, count);
            while (!remaining.IsEmpty && !cancellationToken.IsCancellationRequested)
            {
                int newline = remaining.IndexOf('\n');
                ReadOnlySpan<char> part = newline < 0 ? remaining : remaining[..newline];
                if (newline >= 0 && pending.Length == 0)
                {
                    part = part.TrimEnd('\r');
                    if (!part.IsWhiteSpace()) { logLine(part.ToString(), isError); }
                    remaining = remaining[(newline + 1)..];
                    continue;
                }

                int retained = Math.Min(part.Length, MaxLogLineCharacters - pending.Length);
                pending.Append(part[..retained]);
                truncated |= retained != part.Length;
                if (newline < 0)
                {
                    break;
                }

                EmitPending();
                remaining = remaining[(newline + 1)..];
            }
        }

        void EmitPending()
        {
            while (pending.Length > 0 && pending[^1] == '\r') { pending.Length--; }
            if (truncated)
            {
                if (pending.Length > 0 && char.IsHighSurrogate(pending[^1])) { pending.Length--; }
                pending.Append(" … [日志行已截断]");
            }
            string line = pending.ToString();
            if (!string.IsNullOrWhiteSpace(line)) { logLine(line, isError); }
            pending.Clear();
            truncated = false;
        }
    }
}
