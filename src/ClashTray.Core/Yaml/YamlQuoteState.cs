namespace ClashTray.Core;

/// <summary>Tracks quoting while locating punctuation in a single-line YAML value.</summary>
internal struct YamlQuoteState
{
    private char _quote;
    private bool _escaped;

    public readonly bool IsOpen => _quote != '\0';

    public bool Consume(string value, ref int index)
    {
        char current = value[index];
        if (_quote == '"')
        {
            if (_escaped) { _escaped = false; }
            else if (current == '\\') { _escaped = true; }
            else if (current == '"') { _quote = '\0'; }
            return true;
        }

        if (_quote == '\'')
        {
            if (current == '\'')
            {
                if (index + 1 < value.Length && value[index + 1] == '\'') { index++; }
                else { _quote = '\0'; }
            }
            return true;
        }

        if (current is not ('"' or '\'')) { return false; }
        _quote = current;
        return true;
    }
}
