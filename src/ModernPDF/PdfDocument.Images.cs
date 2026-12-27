using System.Globalization;
using System.Numerics;
using ModernPDF.Format;
using ModernPDF.Format.Files;
using ModernPDF.Format.Objects;

namespace ModernPDF;

/// <summary>One image XObject invocation. Transform maps the PDF unit square
/// to unrotated page user space. Data is still encoded with Filters in decode order.</summary>
public sealed record PdfPageImage(int PageIndex, string Name, int Width, int Height,
    int BitsPerComponent, string? ColorSpace, IReadOnlyList<string> Filters,
    Matrix3x2 Transform, ReadOnlyMemory<byte> Data, bool HasCustomDecoding, bool IsOnlyPageContent);

public sealed partial class PdfDocument
{
    /// <summary>Extract painted image XObjects in document order, retaining repeated placements.</summary>
    public IEnumerable<PdfPageImage> ExtractImages() =>
        Enumerable.Range(0, PageCount).SelectMany(ExtractImages);

    /// <summary>Extract image XObjects on one page, including nested forms. Inline image
    /// data is unsupported. This does not apply clipping, transparency or page rotation.</summary>
    public IReadOnlyList<PdfPageImage> ExtractImages(int pageIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, PageCount);
        var page = _model.Pages[pageIndex];
        var resources = ResolveEffectiveResourcesDictionary(page);
        var result = new List<PdfPageImage>();
        var tokens = new List<PdfToken>();
        foreach (var id in EnumerateContentStreamReferences(page.Contents))
        {
            var stream = RequireStreamObject(id, "Page contents");
            tokens.AddRange(PdfTokenizer.Tokenize(PdfFileReader.DecodeStreamDataForExtraction(stream, "Page contents")));
        }
        bool simple = tokens.Count(t => t.Kind == PdfTokenKind.Keyword && t.Lexeme == "Do") == 1 &&
            tokens.All(t => t.Kind != PdfTokenKind.Keyword || t.Lexeme is "q" or "Q" or "cm" or "Do");
        Visit(tokens, resources, Matrix3x2.Identity, 0);
        return result;

        PdfObject? Entry(PdfDictionaryObject dictionary, string key) =>
            TryGetDictionaryEntry(dictionary, key, out var item) && TryResolveObject(item!, out var value) ? value : null;

        int Number(PdfDictionaryObject dictionary, string name) =>
            Entry(dictionary, name) is PdfNumberObject n ? checked((int)n.Value) : 0;

        void Visit(IReadOnlyList<PdfToken> content, PdfDictionaryObject scope, Matrix3x2 transform, int depth)
        {
            if (depth > 32) throw new PdfFormatException("Excessive nesting of PDF forms.");
            var stack = new Stack<Matrix3x2>();
            for (var i = 0; i < content.Count; i++)
            {
                if (content[i].Kind != PdfTokenKind.Keyword) continue;
                switch (content[i].Lexeme)
                {
                    case "BI": throw new NotSupportedException("Inline image extraction is unsupported.");
                    case "q": stack.Push(transform); break;
                    case "Q":
                        if (!stack.TryPop(out transform)) throw new PdfFormatException("Unbalanced Q.");
                        break;
                    case "cm" when i >= 6:
                        float N(int offset) => float.Parse(content[i - offset].Lexeme, CultureInfo.InvariantCulture);
                        transform = new Matrix3x2(N(6), N(5), N(4), N(3), N(2), N(1)) * transform;
                        break;
                    case "Do" when i >= 1:
                        var name = content[i - 1].Lexeme;
                        if (Entry(scope, "XObject") is not PdfDictionaryObject objects ||
                            Entry(objects, name) is not PdfStreamObject stream)
                            throw new PdfFormatException("Unresolved XObject.");
                        var d = stream.Dictionary;
                        if (Entry(d, "Subtype") is PdfNameObject { Value: "Form" })
                        {
                            var matrix = Matrix3x2.Identity;
                            if (Entry(d, "Matrix") is PdfArrayObject array && array.Items.Count == 6)
                            {
                                float M(int index) => array.Items[index] is PdfNumberObject n
                                    ? (float)n.Value : throw new PdfFormatException("Invalid form matrix.");
                                matrix = new(M(0), M(1), M(2), M(3), M(4), M(5));
                            }
                            Visit(PdfTokenizer.Tokenize(PdfFileReader.DecodeStreamDataForExtraction(stream, "Form")),
                                Entry(d, "Resources") as PdfDictionaryObject ?? scope, matrix * transform, depth + 1);
                        }
                        else if (Entry(d, "Subtype") is PdfNameObject { Value: "Image" })
                        {
                            result.Add(new(pageIndex, name, Number(d, "Width"), Number(d, "Height"),
                                Number(d, "BitsPerComponent"), (Entry(d, "ColorSpace") as PdfNameObject)?.Value,
                                GetContentStreamFilterNames(d), transform, stream.Data.ToArray(),
                                Entry(d, "Decode") != null || Entry(d, "DecodeParms") != null ||
                                Entry(d, "SMask") != null || Entry(d, "Mask") != null || Entry(d, "ImageMask") != null, simple && depth == 0));
                        }
                        break;
                }
            }
        }
    }
}
