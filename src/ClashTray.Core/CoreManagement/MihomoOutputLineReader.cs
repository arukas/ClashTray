using System.Text;

namespace ClashTray.Core;

internal static class MihomoOutputLineReader
{
    private const int MaxLogLineCharacters = 64 * 1024;

    internal static Task DrainValidationOutputAsync(
        TextReader reader,
        MihomoValidationOutput output,
        CancellationToken cancellationToken) =>
        DrainOutputAsync(reader, isError: true, (line, _) => output.Add(line), cancellationToken);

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

// Keeps a small tail of the one-shot validation output so a rejected candidate
// can report why Mihomo refused it instead of a single generic sentence.
internal sealed class MihomoValidationOutput
{
    private const int MaxLines = 6;
    private const int MaxMessageCharacters = 512;
    private readonly Queue<string> _messages = new();

    public void Add(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        string message = line.Trim();
        if (message.Contains("level=", StringComparison.Ordinal)
            && !message.Contains("level=error", StringComparison.Ordinal)
            && !message.Contains("level=fatal", StringComparison.Ordinal))
        {
            return;
        }

        if (message.Contains("configuration file ", StringComparison.Ordinal)
            && (message.Contains("test failed", StringComparison.Ordinal)
                || message.Contains("test is successful", StringComparison.Ordinal)))
        {
            return;
        }

        const string marker = "msg=\"";
        int start = message.IndexOf(marker, StringComparison.Ordinal);
        if (start >= 0)
        {
            int valueStart = start + marker.Length;
            int end = message.LastIndexOf('"');
            if (end > valueStart)
            {
                message = message[valueStart..end];
            }
        }

        message = message.Trim();
        if (message.Length == 0)
        {
            return;
        }

        if (message.Length > MaxMessageCharacters)
        {
            message = message[..MaxMessageCharacters] + "…";
        }

        if (_messages.Count >= MaxLines)
        {
            _messages.Dequeue();
        }

        _messages.Enqueue(message);
    }

    public string? Describe() => _messages.Count == 0 ? null : string.Join("；", _messages);
}
