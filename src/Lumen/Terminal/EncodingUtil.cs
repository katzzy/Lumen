using System.Text;

namespace Lumen.Terminal;

public static class EncodingUtil
{
    private static readonly UTF8Encoding Utf8 = new(false);

    static EncodingUtil()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static Encoding Resolve(string? name) =>
        TryResolve(name, out var encoding) ? encoding : Utf8;

    /// <summary>
    /// Resolves a stored encoding name. Returns false for a name this build does
    /// not know, so the caller can persist the fallback instead of silently
    /// displaying everything as UTF-8.
    /// </summary>
    public static bool TryResolve(string? name, out Encoding encoding)
    {
        var value = (name ?? "").Trim().ToLowerInvariant();
        encoding = Utf8;
        switch (value)
        {
            case "":
            case "utf-8":
            case "utf8":
                return true;

            case "gbk":
            case "gb2312":
            case "cp936":
            case "936":
                return TryGetCodePage(936, out encoding);

            case "gb18030":
                // 54936, not 936: the four-byte sequences are lost otherwise.
                return TryGetCodePage(54936, out encoding);

            case "ascii":
            case "us-ascii":
                encoding = Encoding.ASCII;
                return true;

            case "latin1":
            case "iso-8859-1":
                return TryGetCodePage(28591, out encoding);

            default:
                return false;
        }
    }

    private static bool TryGetCodePage(int codepage, out Encoding encoding)
    {
        try
        {
            encoding = Encoding.GetEncoding(codepage);
            return true;
        }
        catch (Exception ex)
        {
            App.LogError("encoding", ex);
            encoding = Utf8;
            return false;
        }
    }
}
