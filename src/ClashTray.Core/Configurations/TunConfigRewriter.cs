using static ClashTray.Core.YamlStructure;

namespace ClashTray.Core;

internal static class TunConfigRewriter
{
    internal static List<string> Rewrite(
        string[] source,
        YamlDocumentScope documentScope,
        bool enabled,
        string? managedStack,
        CancellationToken cancellationToken)
    {
        List<string> result = new(source.Length + 4);
        bool inTunBlock = false;
        int tunIndent = -1;
        int tunChildIndent = -1;
        bool tunHasEnable = false;
        bool tunHasStack = false;
        bool foundTunBlock = false;

        for (int index = 0; index < source.Length; index++)
        {
            if ((index & RuntimeConfigBuilder.CancellationCheckLineMask) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            string line = source[index];
            if (TryGetRootKey(line, out string? key) && key.Equals("tun", StringComparison.OrdinalIgnoreCase))
            {
                FinishTunBlock();

                EnsureSupportedTunRootValue(line);
                foundTunBlock = true;
                tunIndent = GetIndent(line);
                tunChildIndent = -1;
                inTunBlock = !TryOverrideInlineTun(
                    line,
                    enabled,
                    managedStack,
                    out string? inlineLine,
                    out tunHasEnable,
                    out tunHasStack);
                result.Add(inlineLine);
                continue;
            }

            if (inTunBlock && IsRootBoundary(line, tunIndent))
            {
                FinishTunBlock();
            }

            if (inTunBlock && tunChildIndent < 0 && IsTunChildContent(line, tunIndent))
            {
                tunChildIndent = GetIndent(line);
            }

            if (inTunBlock && IsTunPropertyLine(line, tunChildIndent, "enable"))
            {
                YamlNodeRange range = FindYamlNodeRange(source, index, "enable", cancellationToken);
                result.Add(ReplaceTunPropertyLine(line, "enable", enabled ? "true" : "false"));
                tunHasEnable = true;
                index = range.LastLine;
                continue;
            }

            if (inTunBlock
                && managedStack is not null
                && IsTunPropertyLine(line, tunChildIndent, "stack"))
            {
                YamlNodeRange range = FindYamlNodeRange(source, index, "stack", cancellationToken);
                result.Add(ReplaceTunPropertyLine(line, "stack", managedStack));
                tunHasStack = true;
                index = range.LastLine;
                continue;
            }

            result.Add(line);
        }

        FinishTunBlock();

        if (!foundTunBlock)
        {
            List<string> newTun = [string.Empty, new string(' ', documentScope.RootIndent) + "tun:", CreateTunPropertyLine(documentScope.RootIndent + 2, "enable", enabled ? "true" : "false")];
            if (managedStack is not null)
            {
                newTun.Add(CreateTunPropertyLine(documentScope.RootIndent + 2, "stack", managedStack));
            }

            RuntimeConfigBuilder.InsertBeforeDocumentEnd(result, newTun, documentScope);
        }

        return result;

        void FinishTunBlock()
        {
            if (!inTunBlock)
            {
                return;
            }

            AppendMissingTunProperties(
                result,
                GetTunChildIndent(tunIndent, tunChildIndent),
                enabled,
                tunHasEnable,
                managedStack,
                tunHasStack);
            inTunBlock = false;
        }
    }

    private static void AppendMissingTunProperties(
        List<string> result,
        int indent,
        bool enabled,
        bool hasEnable,
        string? managedStack,
        bool hasStack)
    {
        if (!hasEnable)
        {
            result.Add(CreateTunPropertyLine(indent, "enable", enabled ? "true" : "false"));
        }

        if (managedStack is not null && !hasStack)
        {
            result.Add(CreateTunPropertyLine(indent, "stack", managedStack));
        }
    }

    private static bool TryOverrideInlineTun(
        string line,
        bool enabled,
        string? managedStack,
        out string result,
        out bool hasEnable,
        out bool hasStack)
    {
        int keySeparator = FindYamlKeySeparator(line);
        int valueStart = keySeparator < 0 ? -1 : keySeparator + 1;
        while (valueStart >= 0 && valueStart < line.Length && char.IsWhiteSpace(line[valueStart]))
        {
            valueStart++;
        }

        if (valueStart < 0 || valueStart >= line.Length || line[valueStart] != '{')
        {
            result = line;
            hasEnable = false;
            hasStack = false;
            return false;
        }

        int valueEnd = FindMatchingFlowMapEnd(line, valueStart);
        if (valueEnd < 0)
        {
            throw new InvalidDataException("TUN inline mapping is not balanced; use a valid flow mapping or block mapping.");
        }

        string inlineValue = line[valueStart..(valueEnd + 1)];
        inlineValue = SetInlineScalar(
            inlineValue,
            "enable",
            enabled ? "true" : "false",
            out hasEnable);
        if (managedStack is not null)
        {
            inlineValue = SetInlineScalar(inlineValue, "stack", managedStack, out hasStack);
        }
        else
        {
            hasStack = FindInlineKeySeparator(inlineValue, "stack") >= 0;
        }

        result = line[..valueStart] + inlineValue + line[(valueEnd + 1)..];
        return true;
    }
    private static string SetInlineScalar(
        string inlineValue,
        string property,
        string value,
        out bool hasProperty)
    {
        int separator = FindInlineKeySeparator(inlineValue, property);
        if (separator >= 0)
        {
            int valueIndex = separator + 1;
            while (valueIndex < inlineValue.Length && char.IsWhiteSpace(inlineValue[valueIndex]))
            {
                valueIndex++;
            }

            int valueEndIndex = FindInlineEntryEnd(inlineValue, valueIndex);
            while (valueEndIndex > valueIndex && char.IsWhiteSpace(inlineValue[valueEndIndex - 1]))
            {
                valueEndIndex--;
            }

            hasProperty = true;
            return inlineValue[..valueIndex] + value + inlineValue[valueEndIndex..];
        }

        hasProperty = true;
        return inlineValue.Insert(1, $" {property}: {value},");
    }

    private static int FindInlineKeySeparator(string value, string expectedKey)
    {
        int position = 1;
        while (position < value.Length - 1)
        {
            while (position < value.Length && (char.IsWhiteSpace(value[position]) || value[position] == ','))
            {
                position++;
            }

            int entryEnd = FindInlineEntryEnd(value, position);
            if (entryEnd <= position)
            {
                break;
            }

            string entry = value[position..entryEnd];
            int separator = FindYamlKeySeparator(entry);
            if (separator <= 0)
            {
                break;
            }

            if (!YamlMappingKeyReader.TryDecode(entry[..separator].Trim(), out string key))
            {
                throw new InvalidDataException("TUN mapping contains an unsupported key; use simple scalar keys.");
            }
            if (key.Equals(expectedKey, StringComparison.OrdinalIgnoreCase))
            {
                return position + separator;
            }

            if (entryEnd >= value.Length || value[entryEnd] == '}')
            {
                break;
            }

            position = entryEnd + 1;
        }

        return -1;
    }

    private static bool IsTunPropertyLine(string line, int childIndent, string property)
    {
        if (childIndent < 0 || GetIndent(line) != childIndent)
        {
            return false;
        }

        string trimmed = line.TrimStart();
        if (trimmed.Length == 0 || trimmed.StartsWith('#'))
        {
            return false;
        }

        int separator = FindYamlKeySeparator(trimmed);
        return separator > 0
            && YamlMappingKeyReader.TryDecode(trimmed[..separator].Trim(), out string key)
            && key.Equals(property, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTunChildContent(string line, int tunIndent)
    {
        string trimmed = line.TrimStart();
        return trimmed.Length > 0
            && !trimmed.StartsWith('#')
            && GetIndent(line) > tunIndent;
    }

    private static int GetTunChildIndent(int tunIndent, int childIndent) =>
        childIndent > tunIndent ? childIndent : tunIndent + 2;

    private static string ReplaceTunPropertyLine(string line, string property, string value)
    {
        string replacement = CreateTunPropertyLine(GetIndent(line), property, value);
        int commentStart = FindInlineCommentStart(line);
        if (commentStart < 0)
        {
            return replacement;
        }

        int suffixStart = commentStart;
        while (suffixStart > 0 && char.IsWhiteSpace(line[suffixStart - 1]))
        {
            suffixStart--;
        }

        return replacement + line[suffixStart..];
    }

    private static bool IsRootBoundary(string line, int tunIndent)
    {
        string trimmed = line.TrimStart();
        return trimmed.Length > 0
            && !trimmed.StartsWith('#')
            && GetIndent(line) <= tunIndent;
    }

    private static void EnsureSupportedTunRootValue(string line)
    {
        string value = GetRootValue(line);
        if (value.Length == 0)
        {
            return;
        }

        if (value.StartsWith('*') || value.StartsWith('&'))
        {
            throw new InvalidDataException(
                "TUN anchor or alias values cannot be safely overridden; use a standalone block or inline mapping.");
        }

        if (value[0] == '{' && IsFlowCollectionBalanced(value))
        {
            return;
        }

        throw new InvalidDataException(
            "TUN must use a block mapping or a balanced inline mapping before its managed settings can be changed.");
    }

    private static string CreateTunPropertyLine(int indent, string property, string value) =>
        new string(' ', Math.Max(0, indent)) + $"{property}: {value}";
}
