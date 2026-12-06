using System.Text;

using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.models
{
    public sealed class CaptionSentenceTracker
    {
        public const int SoftSplitMinTotalBytes = 90;
        public const int SoftSplitMinPrefixBytes = 45;
        public const int SoftSplitMinTailBytes = 20;
        public const int SoftSplitHardLimitBytes = 160;
        public const int SoftSplitHardPrefixBytes = 100;

        private static readonly char[] ClausePunctuation = ",，、;；—".ToCharArray();
        private static readonly char[] TrailingMatchPunctuation = ".?!。？！,，、;；—".ToCharArray();

        private readonly List<TrackedSentence> previous = new();
        private long nextId = 1;

        public void Reset()
        {
            previous.Clear();
            nextId = 1;
        }

        public CaptionSnapshot Update(string text)
        {
            var current = Split(text);
            if (current.Count == 0)
            {
                previous.Clear();
                return new CaptionSnapshot([], false);
            }

            int shift = 0;
            bool sourceReset = previous.Count > 0 && !TryFindAlignmentShift(current, out shift);

            var result = new List<CaptionSentence>(current.Count);
            var next = new List<TrackedSentence>(current.Count);

            for (int i = 0; i < current.Count; i++)
            {
                string currentText = current[i];
                int oldIndex = i + shift;
                TrackedSentence? old = !sourceReset && oldIndex >= 0 && oldIndex < previous.Count ? previous[oldIndex] : null;

                bool isFinal = i < current.Count - 1 ||
                    (currentText.Length > 0 && Array.IndexOf(TextUtil.PUNC_EOS, currentText[^1]) >= 0);
                long id = old?.Id ?? nextId++;
                bool textChanged = old == null || !string.Equals(old.Text, currentText, StringComparison.Ordinal);
                int revision = old == null ? 1 : (textChanged ? old.Revision + 1 : old.Revision);

                result.Add(new CaptionSentence(id, revision, currentText, isFinal, textChanged || old!.IsFinal != isFinal));
                next.Add(new TrackedSentence(id, revision, currentText, isFinal));
            }

            previous.Clear();
            previous.AddRange(next);
            return new CaptionSnapshot(result, sourceReset);
        }

        private bool TryFindAlignmentShift(IReadOnlyList<string> current, out int bestShift)
        {
            bestShift = 0;
            int bestScore = 0;

            for (int shift = -current.Count + 1; shift < previous.Count; shift++)
            {
                int score = 0;
                for (int i = 0; i < current.Count; i++)
                {
                    int oldIndex = i + shift;
                    if (oldIndex >= 0 && oldIndex < previous.Count)
                        score += ScorePair(previous[oldIndex].Text, current[i]);
                }
                if (score <= 0)
                    continue;
                if (score > bestScore || (score == bestScore &&
                    ((shift >= 0) != (bestShift >= 0) ? shift >= 0 : Math.Abs(shift) < Math.Abs(bestShift))))
                {
                    bestScore = score;
                    bestShift = shift;
                }
            }
            return bestScore > 0;
        }

        private static int ScorePair(string prev, string curr)
        {
            if (string.Equals(prev, curr, StringComparison.Ordinal))
                return 1000;
            string p = prev.Trim().TrimEnd(TrailingMatchPunctuation).Trim().ToLowerInvariant();
            string c = curr.Trim().TrimEnd(TrailingMatchPunctuation).Trim().ToLowerInvariant();
            if (p.Length == 0 || c.Length == 0)
                return 0;
            if (string.Equals(p, c, StringComparison.Ordinal))
                return 500;
            if (IsPrefixRelated(p, c) || IsPrefixRelated(c, p))
                return 150 + (int)((double)Math.Min(p.Length, c.Length) / Math.Max(p.Length, c.Length) * 100);
            double sim = TextUtil.Similarity(p, c);
            return sim >= TextUtil.SIM_THRESHOLD ? 100 + (int)(sim * 100) : 0;
        }

        private static bool IsPrefixRelated(string shorter, string longer)
        {
            if (shorter.Length > longer.Length || !longer.StartsWith(shorter, StringComparison.Ordinal))
                return false;
            if (shorter.Length == longer.Length)
                return true;
            if (shorter.Length == 1)
                return TextUtil.isCJChar(shorter[0]) || char.IsWhiteSpace(longer[1]);
            char nextChar = longer[shorter.Length];
            return TextUtil.isCJChar(shorter[^1]) || TextUtil.isCJChar(nextChar) || !char.IsLetterOrDigit(nextChar) || shorter.Length >= 3;
        }

        private static List<string> Split(string text)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(text))
                return result;

            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (Array.IndexOf(TextUtil.PUNC_EOS, text[i]) < 0)
                    continue;
                AppendWithSoftSplits(text[start..(i + 1)].Trim(), result);
                start = i + 1;
            }
            AppendWithSoftSplits(text[start..].Trim(), result);
            return result;
        }

        private static void AppendWithSoftSplits(string remaining, List<string> output)
        {
            while (Encoding.UTF8.GetByteCount(remaining) >= SoftSplitMinTotalBytes)
            {
                int split = FindSplitIndex(remaining, SoftSplitMinPrefixBytes, hardBoundary: false);
                if (split < 0 && Encoding.UTF8.GetByteCount(remaining) >= SoftSplitHardLimitBytes)
                    split = FindSplitIndex(remaining, SoftSplitHardPrefixBytes, hardBoundary: true);
                if (split < 0)
                    break;

                string prefix = remaining[..split].Trim();
                string tail = remaining[split..].Trim();
                if (prefix.Length == 0 || tail.Length == 0)
                    break;
                output.Add(prefix);
                remaining = tail;
            }
            if (remaining.Length > 0)
                output.Add(remaining);
        }

        private static int FindSplitIndex(string text, int minPrefixBytes, bool hardBoundary)
        {
            int totalBytes = Encoding.UTF8.GetByteCount(text);
            int prefixBytes = 0;
            for (int i = 0; i < text.Length; i++)
            {
                prefixBytes += Encoding.UTF8.GetByteCount(text, i, 1);
                if (prefixBytes < minPrefixBytes)
                    continue;
                bool match = hardBoundary
                    ? char.IsWhiteSpace(text[i]) || TextUtil.isCJChar(text[i])
                    : Array.IndexOf(ClausePunctuation, text[i]) >= 0;
                if (!match)
                    continue;
                if (totalBytes - prefixBytes < SoftSplitMinTailBytes)
                    break;

                int pos = hardBoundary && char.IsWhiteSpace(text[i]) ? i : i + 1;
                if (Encoding.UTF8.GetByteCount(text[pos..].Trim()) >= SoftSplitMinTailBytes)
                    return pos;
            }
            return -1;
        }

        private sealed record TrackedSentence(long Id, int Revision, string Text, bool IsFinal);
    }
}
