using System.Text;
using ModernPDF.DocumentModel;
using ModernPDF.Format;
using ModernPDF.Format.Files;
using ModernPDF.Format.Objects;
using ModernPDF.Primitives;
using System.Globalization;

namespace ModernPDF.Text;

/// <summary>
/// Extracts textual content from page content streams using a tokenizer-based operator scan.
/// </summary>
internal static class PdfTextExtractor
{
    /// <summary>
    /// Extracts text from every page in reading order.
    /// </summary>
    public static string ExtractAll(PdfFile file, PdfDocumentModel model)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(model);

        Dictionary<PdfObjectId, PdfIndirectObject> objectMap = BuildObjectMap(file.Objects);
        StringBuilder builder = new();

        for (int pageIndex = 0; pageIndex < model.Pages.Count; pageIndex++)
        {
            string pageText = ExtractPageCore(model.Pages[pageIndex], objectMap);
            if (pageText.Length == 0)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(pageText);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Extracts text from a specific page.
    /// </summary>
    public static string ExtractPage(PdfFile file, PdfDocumentModel model, int pageIndex)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, model.Pages.Count);

        Dictionary<PdfObjectId, PdfIndirectObject> objectMap = BuildObjectMap(file.Objects);
        return ExtractPageCore(model.Pages[pageIndex], objectMap);
    }

    private static string ExtractPageCore(PdfPageModel page, IReadOnlyDictionary<PdfObjectId, PdfIndirectObject> objectMap)
    {
        var maps = BuildToUnicodeMapsForPage(page.Resources, objectMap);
        List<PdfToken> tokens = [];
        foreach (PdfStreamObject stream in ResolveContentStreams(page.Contents, objectMap))
        {
            tokens.AddRange(PdfTokenizer.Tokenize(
                PdfFileReader.DecodeStreamDataForExtraction(stream, context: "Page content stream")));
        }

        return ExtractTextFromTokens(tokens, maps);
    }

    private static IEnumerable<PdfStreamObject> ResolveContentStreams(
        PdfObject? contents,
        IReadOnlyDictionary<PdfObjectId, PdfIndirectObject> objectMap)
    {
        if (contents is null)
        {
            yield break;
        }

        if (contents is PdfReferenceObject reference)
        {
            yield return ResolveReferencedStream(reference, objectMap);
            yield break;
        }

        if (contents is PdfArrayObject array)
        {
            foreach (PdfObject entry in array.Items)
            {
                if (entry is not PdfReferenceObject itemReference)
                {
                    throw new PdfFormatException("Page /Contents array must contain only references.");
                }

                yield return ResolveReferencedStream(itemReference, objectMap);
            }

            yield break;
        }

        throw new PdfFormatException("Page /Contents must be a reference or an array of references.");
    }

    private static PdfStreamObject ResolveReferencedStream(
        PdfReferenceObject reference,
        IReadOnlyDictionary<PdfObjectId, PdfIndirectObject> objectMap)
    {
        if (!objectMap.TryGetValue(reference.ObjectId, out PdfIndirectObject? indirectObject))
        {
            throw new PdfFormatException($"Missing /Contents stream object {reference.ObjectId}.");
        }

        return indirectObject.Value as PdfStreamObject
            ?? throw new PdfFormatException($"Referenced /Contents object {reference.ObjectId} is not a stream.");
    }

    internal static Dictionary<PdfObjectId, PdfIndirectObject> BuildObjectMap(IEnumerable<PdfIndirectObject> objects)
    {
        Dictionary<PdfObjectId, PdfIndirectObject> map = [];

        foreach (PdfIndirectObject item in objects)
        {
            map[item.ObjectId] = item;
        }

        return map;
    }

    private static string ExtractTextFromTokens(
        List<PdfToken> tokens,
        Dictionary<string, IReadOnlyDictionary<int, string>> toUnicodeByFont)
    {
        // This is intentionally operator-driven (Tf/Tj/TJ) rather than a full graphics-state interpreter.
        // It keeps extraction predictable for common text streams while remaining resilient to malformed content.
        StringBuilder builder = new();
        IReadOnlyDictionary<int, string>? activeToUnicode = null;
        int index = 0;

        while (index < tokens.Count)
        {
            PdfToken token = tokens[index];

            if (token.Kind == PdfTokenKind.Name
                && index + 2 < tokens.Count
                && IsNumberToken(tokens[index + 1])
                && tokens[index + 2].Kind == PdfTokenKind.Keyword
                && string.Equals(tokens[index + 2].Lexeme, "Tf", StringComparison.Ordinal))
            {
                activeToUnicode = toUnicodeByFont.TryGetValue(token.Lexeme, out IReadOnlyDictionary<int, string>? map)
                    ? map
                    : null;
                index += 3;
                continue;
            }

            if (IsTextStringToken(token)
                && index + 1 < tokens.Count
                && tokens[index + 1].Kind == PdfTokenKind.Keyword
                && IsSingleStringTextOperator(tokens[index + 1].Lexeme))
            {
                builder.Append(DecodeTextToken(ref token, activeToUnicode));
                index += 2;
                continue;
            }

            if (token.Kind == PdfTokenKind.StartArray)
            {
                List<string> strings = [];
                int depth = 1;
                index++;

                while (index < tokens.Count && depth > 0)
                {
                    PdfToken itemToken = tokens[index];

                    if (itemToken.Kind == PdfTokenKind.StartArray)
                    {
                        depth++;
                    }
                    else if (itemToken.Kind == PdfTokenKind.EndArray)
                    {
                        depth--;
                    }
                    else if (depth == 1 && IsTextStringToken(itemToken))
                    {
                        strings.Add(DecodeTextToken(ref itemToken, activeToUnicode));
                    }

                    index++;
                }

                if (depth != 0)
                {
                    throw new PdfFormatException("Unterminated array in content stream.");
                }

                if (index < tokens.Count
                    && tokens[index].Kind == PdfTokenKind.Keyword
                    && string.Equals(tokens[index].Lexeme, "TJ", StringComparison.Ordinal))
                {
                    foreach (string value in strings)
                    {
                        builder.Append(value);
                    }

                    index++;
                }

                continue;
            }

            index++;
        }

        return builder.ToString();
    }

    private static bool IsSingleStringTextOperator(string lexeme)
    {
        return string.Equals(lexeme, "Tj", StringComparison.Ordinal)
            || string.Equals(lexeme, "'", StringComparison.Ordinal)
            || string.Equals(lexeme, "\"", StringComparison.Ordinal);
    }

    internal static bool IsTextStringToken(PdfToken token)
    {
        return token.Kind is PdfTokenKind.String or PdfTokenKind.HexString;
    }

    private static bool IsNumberToken(PdfToken token)
    {
        return token.Kind is PdfTokenKind.Integer or PdfTokenKind.Real;
    }

    internal static string DecodeTextToken(ref PdfToken token, IReadOnlyDictionary<int, string>? cidToUnicode)
    {
        if (token.Kind == PdfTokenKind.String)
        {
            if (cidToUnicode is not IdentityCidMap)
            {
                return token.Lexeme;
            }

            // Literal and hex syntax encode the same CID bytes. Preserve the encoded
            // units for width calculation and hard redaction as well as extraction.
            token = new PdfToken(PdfTokenKind.HexString, Convert.ToHexString(Encoding.Latin1.GetBytes(token.Lexeme)));
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(token.Lexeme);
        }
        catch (FormatException)
        {
            return string.Empty;
        }

        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        if (cidToUnicode is not null && (bytes.Length & 1) == 0)
        {
            StringBuilder decoded = new();
            for (int offset = 0; offset < bytes.Length; offset += 2)
            {
                int cid = (bytes[offset] << 8) | bytes[offset + 1];
                if (cidToUnicode.TryGetValue(cid, out string? mapped))
                {
                    decoded.Append(mapped);
                }
                else
                {
                    decoded.Append((char)cid);
                }
            }

            return decoded.ToString();
        }

        if ((bytes.Length & 1) == 0)
        {
            return Encoding.BigEndianUnicode.GetString(bytes);
        }

        return Encoding.ASCII.GetString(bytes);
    }

    internal static Dictionary<string, IReadOnlyDictionary<int, string>> BuildToUnicodeMapsForPage(
        PdfObject? resourcesObject,
        IReadOnlyDictionary<PdfObjectId, PdfIndirectObject> objectMap)
    {
        if (!TryResolveDictionary(resourcesObject, objectMap, out PdfDictionaryObject? resolvedResources)
            || resolvedResources is null)
        {
            return new Dictionary<string, IReadOnlyDictionary<int, string>>(StringComparer.Ordinal);
        }

        if (!TryGetDictionaryEntry(resolvedResources, "Font", out PdfObject? fontObject)
            || !TryResolveDictionary(fontObject, objectMap, out PdfDictionaryObject? resolvedFonts)
            || resolvedFonts is null)
        {
            return new Dictionary<string, IReadOnlyDictionary<int, string>>(StringComparer.Ordinal);
        }

        Dictionary<string, IReadOnlyDictionary<int, string>> maps = new(StringComparer.Ordinal);
        foreach (PdfDictionaryEntry fontEntry in resolvedFonts.Entries)
        {
            if (!TryResolveDictionary(fontEntry.Value, objectMap, out PdfDictionaryObject? resolvedFontDictionary)
                || resolvedFontDictionary is null)
            {
                continue;
            }

            if (!TryGetDictionaryEntry(resolvedFontDictionary, "ToUnicode", out PdfObject? toUnicodeObject)
                || !TryResolveStream(toUnicodeObject, objectMap, out PdfStreamObject? resolvedToUnicodeStream)
                || resolvedToUnicodeStream is null)
            {
                continue;
            }

            byte[] decodedToUnicode = PdfFileReader.DecodeStreamDataForExtraction(
                resolvedToUnicodeStream,
                context: $"ToUnicode stream for font /{fontEntry.Key}");
            Dictionary<int, string> map = ParseToUnicodeMap(decodedToUnicode);
            maps[fontEntry.Key] = TryGetDictionaryEntry(resolvedFontDictionary, "Encoding", out PdfObject? encoding)
                && encoding is PdfNameObject { Value: "Identity-H" or "Identity-V" }
                ? new IdentityCidMap(map)
                : map;
        }

        return maps;
    }

    private sealed class IdentityCidMap(Dictionary<int, string> entries)
        : System.Collections.ObjectModel.ReadOnlyDictionary<int, string>(entries);

    private static Dictionary<int, string> ParseToUnicodeMap(ReadOnlySpan<byte> bytes)
    {
        IReadOnlyList<PdfToken> tokens = PdfTokenizer.Tokenize(bytes);
        Dictionary<int, string> map = [];

        for (int index = 0; index < tokens.Count; index++)
        {
            PdfToken token = tokens[index];
            if (token.Kind != PdfTokenKind.Keyword)
            {
                continue;
            }

            if (string.Equals(token.Lexeme, "beginbfchar", StringComparison.Ordinal))
            {
                ParseBfCharSection(tokens, map, ref index);
                continue;
            }

            if (string.Equals(token.Lexeme, "beginbfrange", StringComparison.Ordinal))
            {
                ParseBfRangeSection(tokens, map, ref index);
            }
        }

        return map;
    }

    private static void ParseBfCharSection(IReadOnlyList<PdfToken> tokens, Dictionary<int, string> map, ref int index)
    {
        index++;
        while (index < tokens.Count)
        {
            PdfToken token = tokens[index];
            if (token.Kind == PdfTokenKind.Keyword && string.Equals(token.Lexeme, "endbfchar", StringComparison.Ordinal))
            {
                return;
            }

            if (token.Kind == PdfTokenKind.HexString
                && index + 1 < tokens.Count
                && tokens[index + 1].Kind == PdfTokenKind.HexString
                && TryParseCid(token.Lexeme, out int cid))
            {
                map[cid] = DecodeToUnicodeHexString(tokens[index + 1].Lexeme);
                index += 2;
                continue;
            }

            index++;
        }
    }

    private static void ParseBfRangeSection(IReadOnlyList<PdfToken> tokens, Dictionary<int, string> map, ref int index)
    {
        index++;
        while (index < tokens.Count)
        {
            PdfToken token = tokens[index];
            if (token.Kind == PdfTokenKind.Keyword && string.Equals(token.Lexeme, "endbfrange", StringComparison.Ordinal))
            {
                return;
            }

            if (token.Kind == PdfTokenKind.HexString
                && index + 2 < tokens.Count
                && tokens[index + 1].Kind == PdfTokenKind.HexString
                && TryParseCid(token.Lexeme, out int startCid)
                && TryParseCid(tokens[index + 1].Lexeme, out int endCid)
                && startCid <= endCid)
            {
                PdfToken destination = tokens[index + 2];
                if (destination.Kind == PdfTokenKind.HexString)
                {
                    AddSequentialBfRangeMappings(map, startCid, endCid, destination.Lexeme);
                    index += 3;
                    continue;
                }

                if (destination.Kind == PdfTokenKind.StartArray)
                {
                    index = ParseBfRangeArrayMappings(tokens, map, index + 3, startCid, endCid);
                    continue;
                }
            }

            index++;
        }
    }

    private static int ParseBfRangeArrayMappings(
        IReadOnlyList<PdfToken> tokens,
        Dictionary<int, string> map,
        int index,
        int startCid,
        int endCid)
    {
        int cid = startCid;
        while (index < tokens.Count)
        {
            PdfToken token = tokens[index];
            if (token.Kind == PdfTokenKind.EndArray)
            {
                return index + 1;
            }

            if (token.Kind == PdfTokenKind.HexString && cid <= endCid)
            {
                map[cid] = DecodeToUnicodeHexString(token.Lexeme);
                cid++;
            }

            index++;
        }

        return index;
    }

    private static void AddSequentialBfRangeMappings(
        Dictionary<int, string> map,
        int startCid,
        int endCid,
        string destinationStartHex)
    {
        byte[] destinationBytes;
        try
        {
            destinationBytes = Convert.FromHexString(destinationStartHex);
        }
        catch (FormatException)
        {
            return;
        }

        if (destinationBytes.Length == 0)
        {
            return;
        }

        byte[] current = [.. destinationBytes];
        for (int cid = startCid; cid <= endCid; cid++)
        {
            map[cid] = DecodeToUnicodeBytes(current);
            IncrementBigEndian(current);
        }
    }

    private static bool TryParseCid(string hex, out int cid)
    {
        return int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out cid);
    }

    private static string DecodeToUnicodeHexString(string hex)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            return string.Empty;
        }

        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        return DecodeToUnicodeBytes(bytes);
    }

    private static string DecodeToUnicodeBytes(ReadOnlySpan<byte> bytes)
    {
        return (bytes.Length & 1) == 0
            ? Encoding.BigEndianUnicode.GetString(bytes)
            : Encoding.ASCII.GetString(bytes);
    }

    private static void IncrementBigEndian(byte[] bytes)
    {
        for (int index = bytes.Length - 1; index >= 0; index--)
        {
            if (bytes[index] < byte.MaxValue)
            {
                bytes[index]++;
                return;
            }

            bytes[index] = 0;
        }
    }

    private static bool TryGetDictionaryEntry(PdfDictionaryObject dictionary, string key, out PdfObject? value)
    {
        foreach (PdfDictionaryEntry entry in dictionary.Entries)
        {
            if (string.Equals(entry.Key, key, StringComparison.Ordinal))
            {
                value = entry.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static bool TryResolveDictionary(
        PdfObject? source,
        IReadOnlyDictionary<PdfObjectId, PdfIndirectObject> objectMap,
        out PdfDictionaryObject? dictionary)
    {
        dictionary = null;
        if (source is null)
        {
            return false;
        }

        if (!TryResolveObject(source, objectMap, out PdfObject? resolved))
        {
            return false;
        }

        dictionary = resolved as PdfDictionaryObject;
        return dictionary is not null;
    }

    private static bool TryResolveStream(
        PdfObject? source,
        IReadOnlyDictionary<PdfObjectId, PdfIndirectObject> objectMap,
        out PdfStreamObject? stream)
    {
        stream = null;
        if (source is null)
        {
            return false;
        }

        if (!TryResolveObject(source, objectMap, out PdfObject? resolved))
        {
            return false;
        }

        stream = resolved as PdfStreamObject;
        return stream is not null;
    }

    private static bool TryResolveObject(
        PdfObject source,
        IReadOnlyDictionary<PdfObjectId, PdfIndirectObject> objectMap,
        out PdfObject? resolved)
    {
        if (source is PdfReferenceObject reference)
        {
            if (!objectMap.TryGetValue(reference.ObjectId, out PdfIndirectObject? indirect))
            {
                resolved = null;
                return false;
            }

            resolved = indirect.Value;
            return true;
        }

        resolved = source;
        return true;
    }
}
