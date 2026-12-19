using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Audibly.ReadAlong;

/// <summary>The language an EPUB declares for its text, used as the audio language for Read Along.</summary>
public static partial class EpubLanguage
{
    /// <summary>
    ///     The main language code of the first dc:language in the package document, such as "de" for "de-DE".
    ///     Null when the EPUB cannot be read or declares no usable language.
    /// </summary>
    public static Task<string?> ReadAsync(string epubPath, CancellationToken token = default) =>
        Task.Run(() =>
        {
            try
            {
                using var zip = ZipFile.OpenRead(epubPath);
                var opfPath = Load(zip, "META-INF/container.xml")?.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "rootfile")?.Attribute("full-path")?.Value;
                var declared = opfPath is null ? null : Load(zip, opfPath)?.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "language" && e.Parent?.Name.LocalName == "metadata")?.Value;
                return Main(declared);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or System.Xml.XmlException
                                          or UnauthorizedAccessException)
            {
                return null;
            }
        }, token);

    /// <summary>Whether two language tags share their main language, so "de" and "de-DE" are the same.</summary>
    public static bool Same(string? a, string? b) => Main(a) is { } left && left == Main(b);

    private static string? Main(string? tag)
    {
        var main = (tag ?? "").Trim().Replace('_', '-').Split('-')[0].ToLowerInvariant();
        // "und" means undetermined, "mul" several languages: neither names one to listen for
        return Code().IsMatch(main) && main is not ("und" or "mul" or "zxx" or "mis") ? main : null;
    }

    [GeneratedRegex("^[a-z]{2,3}$")]
    private static partial Regex Code();

    private static XDocument? Load(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path) ?? zip.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName, path, StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.Length > 20 * 1024 * 1024) return null;
        using var stream = entry.Open();
        return XDocument.Load(stream);
    }
}
