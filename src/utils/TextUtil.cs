using System.Text;

namespace LiveCaptionsTranslator.utils
{
    public static class TextUtil
    {
        public static readonly char[] PUNC_EOS = ".?!。？！".ToCharArray();
        public static readonly char[] PUNC_COMMA = ",，、—\n".ToCharArray();
        private static readonly char[] PUNC_ALL = [.. PUNC_EOS, .. PUNC_COMMA];

        public const int MEDIUM_THRESHOLD = 40;
        public const int VERYLONG_THRESHOLD = 220;
        public const double SIM_THRESHOLD = 0.6;

        public static string ShortenDisplaySentence(string text, int maxByteLength)
        {
            while (Encoding.UTF8.GetByteCount(text) >= maxByteLength)
            {
                int idx = text.IndexOfAny(PUNC_ALL);
                if (idx < 0 || idx + 1 >= text.Length)
                    break;
                text = text[(idx + 1)..];
            }
            return text;
        }

        public static string ReplaceNewlines(string text, int byteThreshold)
        {
            string[] splits = text.Split('\n');
            for (int i = 0; i < splits.Length; i++)
            {
                splits[i] = splits[i].Trim();
                if (i == splits.Length - 1 || splits[i].Length == 0)
                    continue;
                bool cj = isCJChar(splits[i][^1]);
                splits[i] += Encoding.UTF8.GetByteCount(splits[i]) >= byteThreshold
                    ? (cj ? "。" : ". ")
                    : (cj ? "——" : "—");
            }
            return string.Concat(splits);
        }

        public static bool isCJChar(char ch) =>
            ch is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF') or
                  (>= '\u3000' and <= '\u30FF') or (>= '\u31F0' and <= '\u33FF');

        public static double Similarity(string a, string b)
        {
            if (a.StartsWith(b) || b.StartsWith(a))
                return 1.0;
            int maxLen = Math.Max(a.Length, b.Length);
            return maxLen == 0 ? 1.0 : 1.0 - (double)LevenshteinDistance(a, b) / maxLen;
        }

        public static int LevenshteinDistance(string a, string b)
        {
            if (string.IsNullOrEmpty(a))
                return b?.Length ?? 0;
            if (string.IsNullOrEmpty(b))
                return a.Length;
            if (a.Length > b.Length)
                (b, a) = (a, b);

            int[] prev = Enumerable.Range(0, a.Length + 1).ToArray();
            int[] curr = new int[a.Length + 1];
            for (int j = 1; j <= b.Length; j++)
            {
                curr[0] = j;
                for (int i = 1; i <= a.Length; i++)
                    curr[i] = Math.Min(Math.Min(curr[i - 1] + 1, prev[i] + 1), prev[i - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                (curr, prev) = (prev, curr);
            }
            return prev[a.Length];
        }

        public static string NormalizeUrl(string url)
        {
            string protocol = RegexPatterns.HttpPrefix().Match(url) is { Success: true } m ? m.Value : "";
            string rest = RegexPatterns.MultipleSlashes().Replace(url[protocol.Length..], "/").TrimEnd('/');
            return protocol + rest;
        }
    }
}
