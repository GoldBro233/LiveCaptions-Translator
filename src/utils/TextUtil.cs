using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;

namespace LiveCaptionsTranslator.utils;

public static class TextUtil
{
    public static readonly char[] PUNC_EOS = ".?!。？！".ToCharArray();
    public static readonly char[] PUNC_COMMA = ",，、—\n".ToCharArray();
    internal static readonly SearchValues<char> EosSearch = SearchValues.Create(PUNC_EOS);
    private static readonly SearchValues<char> AllPuncSearch = SearchValues.Create([.. PUNC_EOS, .. PUNC_COMMA]);

    public const int MEDIUM_THRESHOLD = 40;
    public const int VERYLONG_THRESHOLD = 220;
    public const double SIM_THRESHOLD = 0.6;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int CharUtf8Bytes(char ch) =>
        ch < 0x80 ? 1 : ch < 0x800 ? 2 : char.IsHighSurrogate(ch) ? 4 : char.IsLowSurrogate(ch) ? 0 : 3;

    public static string ShortenDisplaySentence(string text, int maxByteLength)
    {
        if (text.Length * 3 < maxByteLength) return text;
        ReadOnlySpan<char> span = text.AsSpan();
        int bytes = Encoding.UTF8.GetByteCount(span);
        if (bytes < maxByteLength) return text;

        while (bytes >= maxByteLength)
        {
            int idx = span.IndexOfAny(AllPuncSearch);
            if (idx < 0 || idx + 1 >= span.Length) break;
            bytes -= Encoding.UTF8.GetByteCount(span[..(idx + 1)]);
            span = span[(idx + 1)..];
        }
        return span.Length == text.Length ? text : span.ToString();
    }

    public static string ReplaceNewlines(string text, int byteThreshold)
    {
        int nl = text.IndexOf('\n');
        if (nl < 0) return text;

        int maxCap = text.Length + 16;
        char[]? rented = maxCap > 512 ? ArrayPool<char>.Shared.Rent(maxCap) : null;
        Span<char> dst = rented != null ? rented : stackalloc char[512];
        int pos = 0;
        try
        {
            ReadOnlySpan<char> rem = text.AsSpan();
            while (true)
            {
                ReadOnlySpan<char> seg = (nl >= 0 ? rem[..nl] : rem).Trim();
                if (seg.Length > 0)
                {
                    if (pos + seg.Length + 4 > dst.Length)
                    {
                        var bigger = ArrayPool<char>.Shared.Rent((pos + seg.Length + 4) * 2);
                        dst[..pos].CopyTo(bigger);
                        if (rented != null) ArrayPool<char>.Shared.Return(rented);
                        rented = bigger;
                        dst = bigger;
                    }
                    seg.CopyTo(dst[pos..]);
                    pos += seg.Length;
                    if (nl >= 0)
                    {
                        bool cj = isCJChar(seg[^1]);
                        ReadOnlySpan<char> sep = Encoding.UTF8.GetByteCount(seg) >= byteThreshold
                            ? (cj ? "。" : ". ")
                            : (cj ? "——" : "—");
                        sep.CopyTo(dst[pos..]);
                        pos += sep.Length;
                    }
                }
                if (nl < 0) break;
                rem = rem[(nl + 1)..];
                nl = rem.IndexOf('\n');
            }
            return new string(dst[..pos]);
        }
        finally
        {
            if (rented != null) ArrayPool<char>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool isCJChar(char ch) =>
        ch is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF') or
              (>= '\u3000' and <= '\u30FF') or (>= '\u31F0' and <= '\u33FF');

    public static double Similarity(string a, string b) => Similarity(a.AsSpan(), b.AsSpan());

    internal static double Similarity(ReadOnlySpan<char> a, ReadOnlySpan<char> b, double minThreshold = 0.0)
    {
        if (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal))
            return 1.0;
        int maxLen = Math.Max(a.Length, b.Length);
        if (maxLen == 0) return 1.0;
        if (minThreshold > 0 && 1.0 - (double)Math.Abs(a.Length - b.Length) / maxLen < minThreshold)
            return 0.0;
        return 1.0 - (double)LevenshteinDistance(a, b) / maxLen;
    }

    public static int LevenshteinDistance(string a, string b) => LevenshteinDistance(a.AsSpan(), b.AsSpan());

    internal static int LevenshteinDistance(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        int prefix = a.CommonPrefixLength(b);
        a = a[prefix..];
        b = b[prefix..];
        while (a.Length > 0 && b.Length > 0 && a[^1] == b[^1])
        {
            a = a[..^1];
            b = b[..^1];
        }
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        if (a.Length > b.Length) { var tmp = a; a = b; b = tmp; }

        int lenA = a.Length, lenB = b.Length;
        int[]? rented = lenA >= 256 ? ArrayPool<int>.Shared.Rent(lenA + 1) : null;
        Span<int> row = rented != null ? rented.AsSpan(0, lenA + 1) : stackalloc int[lenA + 1];
        try
        {
            for (int i = 0; i <= lenA; i++) row[i] = i;
            for (int j = 1; j <= lenB; j++)
            {
                int prevDiag = row[0];
                row[0] = j;
                char bj = b[j - 1];
                for (int i = 1; i <= lenA; i++)
                {
                    int up = row[i];
                    int sub = prevDiag + (a[i - 1] == bj ? 0 : 1);
                    int ins = row[i - 1] + 1;
                    int del = up + 1;
                    row[i] = Math.Min(Math.Min(ins, del), sub);
                    prevDiag = up;
                }
            }
            return row[lenA];
        }
        finally
        {
            if (rented != null) ArrayPool<int>.Shared.Return(rented);
        }
    }

    public static string NormalizeUrl(string url)
    {
        string protocol = RegexPatterns.HttpPrefix().Match(url) is { Success: true } m ? m.Value : "";
        string rest = RegexPatterns.MultipleSlashes().Replace(url[protocol.Length..], "/").TrimEnd('/');
        return protocol + rest;
    }

    public static string NormalizeCaption(string text)
    {
        text = RegexPatterns.Acronym().Replace(text, "$1$2");
        text = RegexPatterns.AcronymWithWords().Replace(text, "$1 $2");
        text = RegexPatterns.PunctuationSpace().Replace(text, "$1 ");
        text = RegexPatterns.CJPunctuationSpace().Replace(text, "$1");
        return ReplaceNewlines(text, MEDIUM_THRESHOLD);
    }
}
