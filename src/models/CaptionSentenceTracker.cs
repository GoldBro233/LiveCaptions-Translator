using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.models
{
    public sealed class CaptionSentenceTracker
    {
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
                return new CaptionSnapshot(Array.Empty<CaptionSentence>(), false);
            }

            bool sourceReset = false;
            int shift = 0;
            if (previous.Count > 0)
            {
                if (!TryFindAlignmentShift(current, out shift))
                    sourceReset = true;
            }

            var result = new List<CaptionSentence>(current.Count);
            var next = new List<TrackedSentence>(current.Count);

            for (int currentIndex = 0; currentIndex < current.Count; currentIndex++)
            {
                string currentText = current[currentIndex];
                TrackedSentence? old = null;
                if (!sourceReset && previous.Count > 0)
                {
                    int oldIndex = currentIndex + shift;
                    if (oldIndex >= 0 && oldIndex < previous.Count)
                        old = previous[oldIndex];
                }

                bool isFinal = currentIndex < current.Count - 1 ||
                    (currentText.Length > 0 && Array.IndexOf(TextUtil.PUNC_EOS, currentText[^1]) >= 0);

                long id = old?.Id ?? nextId++;
                bool textChanged = old == null || !string.Equals(old.Text, currentText, StringComparison.Ordinal);
                int revision = old == null ? 1 : (textChanged ? old.Revision + 1 : old.Revision);
                bool changed = textChanged || old!.IsFinal != isFinal;

                var sentence = new CaptionSentence(id, revision, currentText, isFinal, changed);
                result.Add(sentence);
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
                for (int currentIndex = 0; currentIndex < current.Count; currentIndex++)
                {
                    int oldIndex = currentIndex + shift;
                    if (oldIndex < 0 || oldIndex >= previous.Count)
                        continue;

                    score += ScorePair(previous[oldIndex].Text, current[currentIndex]);
                }

                if (score <= 0)
                    continue;

                if (score > bestScore ||
                    (score == bestScore && IsBetterTieBreak(shift, bestShift)))
                {
                    bestScore = score;
                    bestShift = shift;
                }
            }

            return bestScore > 0;
        }

        private static bool IsBetterTieBreak(int candidate, int currentBest)
        {
            if ((candidate >= 0) != (currentBest >= 0))
                return candidate >= 0;
            return Math.Abs(candidate) < Math.Abs(currentBest);
        }

        private static int ScorePair(string previousText, string currentText)
        {
            if (string.Equals(previousText, currentText, StringComparison.Ordinal))
                return 1000;

            string normalizedPrevious = NormalizeForMatch(previousText);
            string normalizedCurrent = NormalizeForMatch(currentText);
            if (normalizedPrevious.Length == 0 || normalizedCurrent.Length == 0)
                return 0;

            if (string.Equals(normalizedPrevious, normalizedCurrent, StringComparison.Ordinal))
                return 500;

            if (IsPrefixRelated(normalizedPrevious, normalizedCurrent) ||
                IsPrefixRelated(normalizedCurrent, normalizedPrevious))
            {
                int shared = Math.Min(normalizedPrevious.Length, normalizedCurrent.Length);
                int longest = Math.Max(normalizedPrevious.Length, normalizedCurrent.Length);
                return 150 + (int)((double)shared / longest * 100);
            }

            double similarity = TextUtil.Similarity(normalizedPrevious, normalizedCurrent);
            if (similarity >= TextUtil.SIM_THRESHOLD)
                return 100 + (int)(similarity * 100);

            return 0;
        }

        private static string NormalizeForMatch(string text)
        {
            return text.Trim().TrimEnd(TextUtil.PUNC_EOS).Trim().ToLowerInvariant();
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
            if (TextUtil.isCJChar(shorter[^1]) || TextUtil.isCJChar(nextChar) || !char.IsLetterOrDigit(nextChar))
                return true;

            return shorter.Length >= 3;
        }

        private static List<string> Split(string text)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(text))
                return result;

            var start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (Array.IndexOf(TextUtil.PUNC_EOS, text[i]) < 0)
                    continue;

                var sentence = text[start..(i + 1)].Trim();
                if (sentence.Length > 0)
                    result.Add(sentence);
                start = i + 1;
            }

            var remainder = text[start..].Trim();
            if (remainder.Length > 0)
                result.Add(remainder);
            return result;
        }

        private sealed record TrackedSentence(long Id, int Revision, string Text, bool IsFinal);
    }
}
