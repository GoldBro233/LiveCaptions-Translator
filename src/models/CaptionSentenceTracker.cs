using System.Buffers;
using System.Text;

using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.models;

public sealed class CaptionSentenceTracker
{
    public const int SoftSplitMinTotalBytes = 90;
    public const int SoftSplitMinPrefixBytes = 45;
    public const int SoftSplitMinTailBytes = 20;
    public const int SoftSplitHardLimitBytes = 160;
    public const int SoftSplitHardPrefixBytes = 100;

    private static readonly SearchValues<char> ClauseSearch = SearchValues.Create(",，、;；—");
    private static readonly SearchValues<char> AsciiClauseSearch = SearchValues.Create(",;");
    private static readonly SearchValues<char> TrailingPunctSearch = SearchValues.Create(".?!。？！,，、;；—");

    private readonly List<TrackedSentence> previous = new();
    private readonly List<TrackedSentence> nextBuffer = new();
    private readonly List<(int Start, int Length)> ranges = new();
    private readonly List<string?> normCache = new();
    private long nextId = 1;

    public void Reset()
    {
        previous.Clear();
        nextId = 1;
    }

    public CaptionSnapshot Update(string text)
    {
        ranges.Clear();
        SplitRanges(text.AsSpan(), ranges);
        int count = ranges.Count;
        if (count == 0)
        {
            previous.Clear();
            return new CaptionSnapshot([], false);
        }

        normCache.Clear();
        for (int i = 0; i < count; i++) normCache.Add(null);

        int shift = 0;
        bool sourceReset = previous.Count > 0 && !TryFindAlignmentShift(text, out shift);

        var result = new CaptionSentence[count];
        nextBuffer.Clear();

        for (int i = 0; i < count; i++)
        {
            var (start, len) = ranges[i];
            ReadOnlySpan<char> span = text.AsSpan(start, len);
            int oldIndex = i + shift;
            bool isFinal = i < count - 1 || (len > 0 && EndsWithTerminalEos(span));

            if (!sourceReset && oldIndex >= 0 && oldIndex < previous.Count)
            {
                var old = previous[oldIndex];
                if (span.SequenceEqual(old.Text.AsSpan()))
                {
                    bool changed = old.IsFinal != isFinal;
                    var sentence = !changed && old.UnchangedSentence != null
                        ? old.UnchangedSentence
                        : new CaptionSentence(old.Id, old.Revision, old.Text, isFinal, changed);
                    result[i] = sentence;
                    nextBuffer.Add(new TrackedSentence(old.Id, old.Revision, old.Text, old.Normalized, isFinal, changed ? null : sentence));
                    continue;
                }
                int rev = old.Revision + 1;
                string currText = span.ToString();
                result[i] = new CaptionSentence(old.Id, rev, currText, isFinal, true);
                nextBuffer.Add(new TrackedSentence(old.Id, rev, currText, normCache[i], isFinal, null));
            }
            else
            {
                long id = nextId++;
                string currText = span.ToString();
                result[i] = new CaptionSentence(id, 1, currText, isFinal, true);
                nextBuffer.Add(new TrackedSentence(id, 1, currText, normCache[i], isFinal, null));
            }
        }

        previous.Clear();
        previous.AddRange(nextBuffer);
        return new CaptionSnapshot(result, sourceReset);
    }

    private bool TryFindAlignmentShift(string text, out int bestShift)
    {
        bestShift = 0;
        int bestScore = 0;
        int prevCount = previous.Count, currCount = ranges.Count;

        int anchorShift = int.MinValue;
        int probeLimit = Math.Min(currCount, 2);
        for (int ci = 0; ci < probeLimit && anchorShift == int.MinValue; ci++)
        {
            var (st, ln) = ranges[ci];
            ReadOnlySpan<char> cSpan = text.AsSpan(st, ln);
            for (int pi = 0; pi < prevCount; pi++)
            {
                if (cSpan.SequenceEqual(previous[pi].Text.AsSpan()))
                {
                    anchorShift = pi - ci;
                    EvalShift(text, anchorShift, ref bestShift, ref bestScore);
                    break;
                }
            }
        }

        int maxDist = Math.Max(prevCount - 1, currCount - 1);
        for (int dist = 0; dist <= maxDist; dist++)
        {
            if (dist < prevCount && dist != anchorShift) EvalShift(text, dist, ref bestShift, ref bestScore);
            if (dist > 0 && dist < currCount && -dist != anchorShift) EvalShift(text, -dist, ref bestShift, ref bestScore);
        }
        return bestScore > 0;
    }

    private void EvalShift(string text, int shift, ref int bestShift, ref int bestScore)
    {
        int start = Math.Max(0, -shift);
        int end = Math.Min(ranges.Count, previous.Count - shift);
        int overlap = end - start;
        if (overlap <= 0 || overlap * 1000 < bestScore) return;

        int score = 0;
        for (int i = start; i < end; i++)
        {
            int maxRemaining = (end - 1 - i) * 1000;
            score += ScorePair(text, i + shift, i, bestScore - score - maxRemaining);
            if (score + maxRemaining < bestScore) return;
        }
        if (score <= 0) return;

        if (score > bestScore || (score == bestScore &&
            ((shift >= 0) != (bestShift >= 0) ? shift >= 0 : Math.Abs(shift) < Math.Abs(bestShift))))
        {
            bestScore = score;
            bestShift = shift;
        }
    }

    private int ScorePair(string text, int prevIdx, int currIdx, int minNeeded)
    {
        var prev = previous[prevIdx];
        var (start, len) = ranges[currIdx];
        ReadOnlySpan<char> currSpan = text.AsSpan(start, len);
        if (currSpan.SequenceEqual(prev.Text.AsSpan())) return 1000;
        if (minNeeded > 500) return 0;

        string p = prev.Normalized ?? Normalize(prev.Text.AsSpan());
        if (prev.Normalized == null) previous[prevIdx] = prev with { Normalized = p };
        string c = normCache[currIdx] ??= Normalize(currSpan);

        if (p.Length == 0 || c.Length == 0) return 0;
        if (string.Equals(p, c, StringComparison.Ordinal)) return 500;
        if (minNeeded > 250) return 0;
        if (IsPrefixRelated(p, c) || IsPrefixRelated(c, p))
            return 150 + (int)((double)Math.Min(p.Length, c.Length) / Math.Max(p.Length, c.Length) * 100);
        if (minNeeded > 200) return 0;
        double sim = TextUtil.Similarity(p.AsSpan(), c.AsSpan(), TextUtil.SIM_THRESHOLD);
        return sim >= TextUtil.SIM_THRESHOLD ? 100 + (int)(sim * 100) : 0;
    }

    private static string Normalize(ReadOnlySpan<char> span)
    {
        span = span.Trim();
        while (span.Length > 0 && TrailingPunctSearch.Contains(span[^1])) span = span[..^1];
        span = span.Trim();
        return span.Length == 0 ? "" : span.ToString().ToLowerInvariant();
    }

    private static bool IsPrefixRelated(string shorter, string longer)
    {
        if (shorter.Length > longer.Length || !longer.StartsWith(shorter, StringComparison.Ordinal)) return false;
        if (shorter.Length == longer.Length) return true;
        if (shorter.Length == 1) return TextUtil.isCJChar(shorter[0]) || char.IsWhiteSpace(longer[1]);
        char nextChar = longer[shorter.Length];
        return TextUtil.isCJChar(shorter[^1]) || TextUtil.isCJChar(nextChar) || !char.IsLetterOrDigit(nextChar) || shorter.Length >= 3;
    }

    private static void SplitRanges(ReadOnlySpan<char> full, List<(int Start, int Length)> output)
    {
        int offset = 0, end = full.Length;
        while (offset < end && char.IsWhiteSpace(full[offset])) offset++;
        while (end > offset && char.IsWhiteSpace(full[end - 1])) end--;
        while (offset < end)
        {
            int search = offset;
            int segEnd = end;
            while (search < end)
            {
                int relEos = full[search..end].IndexOfAny(TextUtil.EosSearch);
                if (relEos < 0) break;
                int eosIdx = search + relEos;
                int clusterEnd = eosIdx + 1;
                while (clusterEnd < end && TextUtil.EosSearch.Contains(full[clusterEnd]))
                    clusterEnd++;

                if (IsSentenceBoundary(full, offset, eosIdx, clusterEnd, end))
                {
                    segEnd = clusterEnd;
                    break;
                }
                search = clusterEnd;
            }
            AppendTrimmedWithSoftSplits(full, offset, segEnd, output);
            offset = segEnd;
            while (offset < end && char.IsWhiteSpace(full[offset])) offset++;
        }
    }

    private static bool EndsWithTerminalEos(ReadOnlySpan<char> span)
    {
        if (span.Length == 0 || !TextUtil.EosSearch.Contains(span[^1])) return false;
        if (span[^1] != '.') return true;
        int eosIdx = span.Length - 1;
        if (eosIdx > 0 && span[eosIdx - 1] == '.') return true; // ellipsis at end
        return !IsNonTerminalAbbreviation(span, 0, eosIdx, hasFollowingText: false, nextNonWs: '\0');
    }

    private static bool IsSentenceBoundary(ReadOnlySpan<char> full, int segStart, int eosIdx, int clusterEnd, int end)
    {
        if (full[eosIdx] != '.') return true;

        // Multi-dot ellipsis ("...", ".."): treat as hesitation pause if followed by lowercase word
        if (clusterEnd - eosIdx >= 2)
        {
            int next = clusterEnd;
            while (next < end && char.IsWhiteSpace(full[next])) next++;
            return next >= end || !char.IsLower(full[next]);
        }

        if (clusterEnd < end && !char.IsWhiteSpace(full[clusterEnd]))
        {
            // Decimals (3.14, .5), version numbers (v2.0), domains/paths (github.com, e.g.)
            if (char.IsDigit(full[clusterEnd])) return false;
            if (eosIdx > segStart && char.IsAsciiLetterOrDigit(full[eosIdx - 1]) && char.IsAsciiLetterOrDigit(full[clusterEnd]))
                return false;
        }

        int nextIdx = clusterEnd;
        while (nextIdx < end && char.IsWhiteSpace(full[nextIdx])) nextIdx++;
        char nextNonWs = nextIdx < end ? full[nextIdx] : '\0';
        return !IsNonTerminalAbbreviation(full, segStart, eosIdx, nextIdx < end, nextNonWs);
    }

    private static bool IsNonTerminalAbbreviation(
        ReadOnlySpan<char> full, int segStart, int eosIdx, bool hasFollowingText, char nextNonWs)
    {
        if (eosIdx <= segStart) return false;

        // Dotted Latin abbreviations: e.g., i.e.
        if (eosIdx - segStart >= 3 && full[eosIdx - 2] == '.')
        {
            int start3 = eosIdx - 3;
            bool boundary = start3 == segStart || !char.IsLetterOrDigit(full[start3 - 1]);
            if (boundary)
            {
                var abbr3 = full[start3..eosIdx];
                if (abbr3.Equals("e.g", StringComparison.OrdinalIgnoreCase) ||
                    abbr3.Equals("i.e", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        int wordStart = eosIdx;
        while (wordStart > segStart && char.IsAsciiLetter(full[wordStart - 1])) wordStart--;
        int wordLen = eosIdx - wordStart;
        if (wordLen is < 2 or > 6) return false;
        if (wordStart > segStart && char.IsLetterOrDigit(full[wordStart - 1])) return false;

        var word = full[wordStart..eosIdx];
        // Titles / prefixes that are always followed by a name or number
        if (word.Equals("Mr", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("Mrs", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("Ms", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("Dr", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("Prof", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("Sr", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("Jr", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("St", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("vs", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("Fig", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("No", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("Rev", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("Vol", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("Eq", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("approx", StringComparison.OrdinalIgnoreCase))
            return true;

        // "etc." / "Inc." / "Ltd." can end a sentence before a capitalized new sentence,
        // but stay mid-sentence if followed by lowercase/comma.
        if (hasFollowingText && !char.IsUpper(nextNonWs) &&
            (word.Equals("etc", StringComparison.OrdinalIgnoreCase) ||
             word.Equals("Inc", StringComparison.OrdinalIgnoreCase) ||
             word.Equals("Ltd", StringComparison.OrdinalIgnoreCase) ||
             word.Equals("Corp", StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    private static void AppendTrimmedWithSoftSplits(ReadOnlySpan<char> full, int start, int end, List<(int Start, int Length)> output)
    {
        while (start < end && char.IsWhiteSpace(full[start])) start++;
        while (end > start && char.IsWhiteSpace(full[end - 1])) end--;
        if (start >= end) return;
        if ((end - start) * 3 < SoftSplitMinTotalBytes) { output.Add((start, end - start)); return; }

        ReadOnlySpan<char> rem = full[start..end];
        bool isAscii = Ascii.IsValid(rem);
        int totalBytes = isAscii ? rem.Length : Encoding.UTF8.GetByteCount(rem);
        while (totalBytes >= SoftSplitMinTotalBytes)
        {
            int split = isAscii
                ? FindAsciiSplitIndex(rem, SoftSplitMinPrefixBytes, hardBoundary: false)
                : FindSplitIndex(rem, totalBytes, SoftSplitMinPrefixBytes, hardBoundary: false);
            if (split < 0 && totalBytes >= SoftSplitHardLimitBytes)
                split = isAscii
                    ? FindAsciiSplitIndex(rem, SoftSplitHardPrefixBytes, hardBoundary: true)
                    : FindSplitIndex(rem, totalBytes, SoftSplitHardPrefixBytes, hardBoundary: true);
            if (split < 0) break;

            int pEnd = start + split, tStart = start + split;
            while (pEnd > start && char.IsWhiteSpace(full[pEnd - 1])) pEnd--;
            while (tStart < end && char.IsWhiteSpace(full[tStart])) tStart++;
            if (pEnd <= start || tStart >= end) break;

            output.Add((start, pEnd - start));
            start = tStart;
            rem = full[start..end];
            totalBytes = isAscii ? rem.Length : Encoding.UTF8.GetByteCount(rem);
        }
        if (start < end) output.Add((start, end - start));
    }

    private static int FindAsciiSplitIndex(ReadOnlySpan<char> text, int minPrefixBytes, bool hardBoundary)
    {
        int searchStart = minPrefixBytes - 1;
        int maxIdx = text.Length - SoftSplitMinTailBytes;
        if (searchStart >= maxIdx) return -1;
        if (!hardBoundary)
        {
            int rel = text[searchStart..maxIdx].IndexOfAny(AsciiClauseSearch);
            if (rel < 0) return -1;
            int pos = searchStart + rel + 1;
            return text[pos..].Trim().Length >= SoftSplitMinTailBytes ? pos : -1;
        }
        for (int i = searchStart; i < maxIdx; i++)
            if (char.IsWhiteSpace(text[i]) && text[i..].Trim().Length >= SoftSplitMinTailBytes) return i;
        return -1;
    }

    private static int FindSplitIndex(ReadOnlySpan<char> text, int totalBytes, int minPrefixBytes, bool hardBoundary)
    {
        int prefixBytes = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            prefixBytes += TextUtil.CharUtf8Bytes(ch);
            if (prefixBytes < minPrefixBytes) continue;
            if (!(hardBoundary ? char.IsWhiteSpace(ch) || TextUtil.isCJChar(ch) : ClauseSearch.Contains(ch))) continue;
            if (totalBytes - prefixBytes < SoftSplitMinTailBytes) break;
            int pos = hardBoundary && char.IsWhiteSpace(ch) ? i : i + 1;
            if (Encoding.UTF8.GetByteCount(text[pos..].Trim()) >= SoftSplitMinTailBytes) return pos;
        }
        return -1;
    }

    private record struct TrackedSentence(long Id, int Revision, string Text, string? Normalized, bool IsFinal, CaptionSentence? UnchangedSentence);
}
