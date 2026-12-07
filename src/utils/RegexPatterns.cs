using System.Text.RegularExpressions;

namespace LiveCaptionsTranslator.utils;

public static partial class RegexPatterns
{
    [GeneratedRegex(@"([A-Z])\s*\.\s*([A-Z])(?![A-Za-z]+)")]
    public static partial Regex Acronym();

    [GeneratedRegex(@"([A-Z])\s*\.\s*([A-Z])(?=[A-Za-z]+)")]
    public static partial Regex AcronymWithWords();

    [GeneratedRegex(@"\s*([!?]+|\.{2,}|(?<!\.)\.(?!\.|[a-z0-9])|(?<![A-Za-z0-9])\.(?!\.)|,(?!\d)|(?<!\d),)\s*")]
    public static partial Regex PunctuationSpace();

    [GeneratedRegex(@"\s*([。！？，、])\s*")]
    public static partial Regex CJPunctuationSpace();

    [GeneratedRegex(@"^\[.+\] ")]
    public static partial Regex NoticePrefix();

    [GeneratedRegex(@"^(https?:\/\/)")]
    public static partial Regex HttpPrefix();

    [GeneratedRegex(@"\/{2,}")]
    public static partial Regex MultipleSlashes();

    [GeneratedRegex(@"(?s)<think>.*?<\/think>")]
    public static partial Regex ModelThinking();

    [GeneratedRegex(@"[^0-9.]")]
    public static partial Regex VersionNumber();
}
