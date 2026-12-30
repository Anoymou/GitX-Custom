using System.Text;

namespace GitX.Client;

public enum TextFileEncoding
{
    Utf8,
    Utf8Bom,
    Utf16Le,
    Utf16Be,
    Gb18030
}

public enum LineEndingStyle
{
    Lf,
    CrLf,
    Cr,
    Mixed
}

public sealed record DecodedText(
    string Text,
    TextFileEncoding Encoding,
    LineEndingStyle LineEnding,
    bool HasTrailingNewline);

public static class TextEncodingHelper
{
    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding LenientUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: false);
    private static readonly UnicodeEncoding Utf16LeWithBom = new(bigEndian: false, byteOrderMark: true);
    private static readonly UnicodeEncoding Utf16BeWithBom = new(bigEndian: true, byteOrderMark: true);

    static TextEncodingHelper()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static string DisplayName(TextFileEncoding encoding) => encoding switch
    {
        TextFileEncoding.Utf8 => "UTF-8",
        TextFileEncoding.Utf8Bom => "UTF-8 BOM",
        TextFileEncoding.Utf16Le => "UTF-16 LE",
        TextFileEncoding.Utf16Be => "UTF-16 BE",
        TextFileEncoding.Gb18030 => "GB18030",
        _ => "UTF-8"
    };

    public static string DisplayName(LineEndingStyle style) => style switch
    {
        LineEndingStyle.Lf => "LF",
        LineEndingStyle.CrLf => "CRLF",
        LineEndingStyle.Cr => "CR",
        LineEndingStyle.Mixed => "Mixed",
        _ => "LF"
    };

    public static bool IsBinary(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return false;
        // UTF-16 BOM text files naturally contain zero bytes in ASCII characters.
        if (data.Length >= 2 && ((data[0] == 0xFF && data[1] == 0xFE) || (data[0] == 0xFE && data[1] == 0xFF)))
            return false;

        int probeLength = Math.Min(8192, data.Length);
        int suspicious = 0;
        for (int i = 0; i < probeLength; i++)
        {
            byte b = data[i];
            if (b == 0) return true;
            if (b < 0x08 || (b >= 0x0E && b <= 0x1F && b != 0x1B))
                suspicious++;
        }
        return suspicious * 10 > probeLength;
    }

    public static TextFileEncoding DetectEncoding(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            return TextFileEncoding.Utf8Bom;
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            return TextFileEncoding.Utf16Le;
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
            return TextFileEncoding.Utf16Be;

        try
        {
            _ = StrictUtf8NoBom.GetString(data);
            return TextFileEncoding.Utf8;
        }
        catch (DecoderFallbackException)
        {
            return TextFileEncoding.Gb18030;
        }
    }

    public static LineEndingStyle DetectLineEnding(string text)
    {
        int crlf = 0, lf = 0, cr = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    crlf++;
                    i++;
                }
                else
                {
                    cr++;
                }
            }
            else if (c == '\n')
            {
                lf++;
            }
        }

        int kinds = (crlf > 0 ? 1 : 0) + (lf > 0 ? 1 : 0) + (cr > 0 ? 1 : 0);
        if (kinds == 0) return LineEndingStyle.Lf;
        if (kinds > 1) return LineEndingStyle.Mixed;
        if (crlf > 0) return LineEndingStyle.CrLf;
        if (cr > 0) return LineEndingStyle.Cr;
        return LineEndingStyle.Lf;
    }

    public static DecodedText Decode(byte[] data, TextFileEncoding? forceEncoding = null)
    {
        var encoding = forceEncoding ?? DetectEncoding(data);
        string text;
        switch (encoding)
        {
            case TextFileEncoding.Utf8Bom:
                text = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF
                    ? LenientUtf8NoBom.GetString(data, 3, data.Length - 3)
                    : LenientUtf8NoBom.GetString(data);
                break;
            case TextFileEncoding.Utf16Le:
                text = data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE
                    ? Utf16LeWithBom.GetString(data, 2, data.Length - 2)
                    : Utf16LeWithBom.GetString(data);
                break;
            case TextFileEncoding.Utf16Be:
                text = data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF
                    ? Utf16BeWithBom.GetString(data, 2, data.Length - 2)
                    : Utf16BeWithBom.GetString(data);
                break;
            case TextFileEncoding.Gb18030:
                text = Encoding.GetEncoding(54936).GetString(data);
                break;
            default:
                text = LenientUtf8NoBom.GetString(data);
                break;
        }

        var lineEnding = DetectLineEnding(text);
        bool trailing = text.EndsWith('\n') || text.EndsWith('\r');
        return new DecodedText(text, encoding, lineEnding, trailing);
    }

    public static string NormalizeLineEndings(string text, LineEndingStyle target)
    {
        if (target == LineEndingStyle.Mixed || text.Length == 0) return text;
        string sep = target switch
        {
            LineEndingStyle.CrLf => "\r\n",
            LineEndingStyle.Cr => "\r",
            _ => "\n"
        };

        var sb = new StringBuilder(text.Length + 16);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                sb.Append(sep);
            }
            else if (c == '\n')
            {
                sb.Append(sep);
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    public static byte[] Encode(string text, TextFileEncoding encoding, LineEndingStyle lineEnding)
    {
        var normalized = NormalizeLineEndings(text, lineEnding);
        return encoding switch
        {
            TextFileEncoding.Utf8 => LenientUtf8NoBom.GetBytes(normalized),
            TextFileEncoding.Utf8Bom => Prepend(Utf8WithBom.GetPreamble(), LenientUtf8NoBom.GetBytes(normalized)),
            TextFileEncoding.Utf16Le => Prepend(Utf16LeWithBom.GetPreamble(), Utf16LeWithBom.GetBytes(normalized)),
            TextFileEncoding.Utf16Be => Prepend(Utf16BeWithBom.GetPreamble(), Utf16BeWithBom.GetBytes(normalized)),
            TextFileEncoding.Gb18030 => Encoding.GetEncoding(54936).GetBytes(normalized),
            _ => LenientUtf8NoBom.GetBytes(normalized)
        };
    }

    private static byte[] Prepend(byte[] prefix, byte[] body)
    {
        var result = new byte[prefix.Length + body.Length];
        Buffer.BlockCopy(prefix, 0, result, 0, prefix.Length);
        Buffer.BlockCopy(body, 0, result, prefix.Length, body.Length);
        return result;
    }
}
