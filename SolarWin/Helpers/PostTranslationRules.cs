using System.Text;
using SolarWin.Services;

namespace SolarWin.Helpers;

/// <summary>
/// Pure WinUI-free rules for detecting English posts, checking AI configuration,
/// and building clean translation prompts. Safe to run on background prep threads
/// and linked directly into <c>SolarWin.Tests</c>.
/// </summary>
public static class PostTranslationRules
{
    public const string DefaultTargetLanguage = "简体中文";

    public static bool IsAiConfigured(string? apiUrl, string? apiKey, string? modelName)
        => !string.IsNullOrWhiteSpace(apiUrl)
           && !string.IsNullOrWhiteSpace(apiKey)
           && !string.IsNullOrWhiteSpace(modelName);

    public static string CombineTitleAndBody(string? title, string? content)
    {
        var t = string.IsNullOrWhiteSpace(title) ? string.Empty : title.Trim();
        var c = string.IsNullOrWhiteSpace(content) ? string.Empty : content.Trim();
        if (t.Length == 0)
        {
            return c;
        }

        if (c.Length == 0)
        {
            return t;
        }

        return string.Concat(t, "\n\n", c);
    }

    public static bool IsTranslatableEnglishPost(
        string? title,
        string? content,
        string? forwardedContent = null,
        string? languageHint = null)
    {
        var primary = CombineTitleAndBody(title, content);
        if (primary.Length > 0 && IsLikelyEnglishText(primary.AsSpan(), languageHint))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(forwardedContent)
            && IsLikelyEnglishText(forwardedContent.AsSpan(), languageHint: null))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Builds the source text sent to the AI translator for an eligible post.
    /// Returns <see cref="string.Empty"/> when neither the post nor its quoted post is English.
    /// </summary>
    public static string BuildTranslationSourceText(
        string? title,
        string? content,
        string? forwardedAuthor = null,
        string? forwardedContent = null,
        string? languageHint = null)
    {
        var primary = CombineTitleAndBody(title, content);
        var forwarded = string.IsNullOrWhiteSpace(forwardedContent) ? string.Empty : forwardedContent.Trim();

        var primaryIsEnglish = primary.Length > 0 && IsLikelyEnglishText(primary.AsSpan(), languageHint);
        var forwardedIsEnglish = forwarded.Length > 0 && IsLikelyEnglishText(forwarded.AsSpan(), languageHint: null);

        if (!primaryIsEnglish && !forwardedIsEnglish)
        {
            return string.Empty;
        }

        var authorLabel = string.IsNullOrWhiteSpace(forwardedAuthor)
            ? "转发内容"
            : $"转发自 {forwardedAuthor.Trim()}";

        if (primaryIsEnglish && forwardedIsEnglish)
        {
            var sb = new StringBuilder(primary.Length + forwarded.Length + authorLabel.Length + 12);
            sb.Append(primary);
            sb.Append("\n\n[");
            sb.Append(authorLabel);
            sb.Append("]\n");
            sb.Append(forwarded);
            return sb.ToString();
        }

        if (primaryIsEnglish)
        {
            return primary;
        }

        // Only the forwarded/quoted post is English.
        if (primary.Length == 0)
        {
            return forwarded;
        }

        return $"[{authorLabel}]\n{forwarded}";
    }

    public static IReadOnlyList<AiChatTurn> BuildTranslationMessages(
        string sourceText,
        string targetLanguage = DefaultTargetLanguage)
    {
        var lang = string.IsNullOrWhiteSpace(targetLanguage) ? DefaultTargetLanguage : targetLanguage.Trim();
        var systemPrompt =
            $"你是一个精准、自然的社交媒体帖子翻译助手。请将用户提供的英文帖子内容翻译为地道、流畅的{lang}。" +
            "要求：1. 直接输出译文正文，不要输出“译文：”、解释、前言或额外总结；" +
            "2. 保留原有的段落换行、代码块、URL 链接、@用户名、#话题标签与技术专有名词；" +
            "3. 若包含 [转发自 ...] 标记，请保留该引用层级并翻译其内容。";

        return (AiChatTurn[])
        [
            new AiChatTurn { Role = "system", Content = systemPrompt },
            new AiChatTurn { Role = "user", Content = sourceText.Trim() },
        ];
    }

    /// <summary>
    /// Fast zero-allocation heuristic that identifies predominantly English prose while
    /// ignoring fenced/inline code blocks, URLs, @mentions, #hashtags, and :shortcode: stickers.
    /// </summary>
    public static bool IsLikelyEnglishText(ReadOnlySpan<char> text, string? languageHint = null)
    {
        text = text.Trim();
        if (text.IsEmpty)
        {
            return false;
        }

        var asciiLetters = 0;
        var cjkOrEastAsian = 0;
        var otherScriptLetters = 0;
        var englishWords = 0;
        var currentWordLetters = 0;

        void EndWord()
        {
            if (currentWordLetters >= 2)
            {
                englishWords++;
            }

            currentWordLetters = 0;
        }

        var i = 0;
        while (i < text.Length)
        {
            // 1. Skip fenced code block ```...```
            if (i + 2 < text.Length && text[i] == '`' && text[i + 1] == '`' && text[i + 2] == '`')
            {
                EndWord();
                i += 3;
                var close = text[i..].IndexOf("```".AsSpan(), StringComparison.Ordinal);
                if (close < 0)
                {
                    break;
                }

                i += close + 3;
                continue;
            }

            // 2. Skip single-line inline code span `...`
            if (text[i] == '`')
            {
                var rest = text[(i + 1)..];
                var close = -1;
                for (var k = 0; k < rest.Length; k++)
                {
                    if (rest[k] is '\r' or '\n')
                    {
                        break;
                    }

                    if (rest[k] == '`')
                    {
                        close = k;
                        break;
                    }
                }

                if (close >= 0)
                {
                    EndWord();
                    i += close + 2;
                    continue;
                }
            }

            // 3. Skip URLs (http://, https://, www.)
            if ((i == 0 || !IsAsciiSlugChar(text[i - 1])) && StartsWithUrl(text[i..]))
            {
                EndWord();
                while (i < text.Length && !char.IsWhiteSpace(text[i]))
                {
                    i++;
                }

                continue;
            }

            // 4. Skip @mentions and #hashtags at token start
            if (text[i] is '@' or '#'
                && (i == 0 || char.IsWhiteSpace(text[i - 1]) || char.IsPunctuation(text[i - 1]))
                && i + 1 < text.Length
                && IsAsciiSlugChar(text[i + 1]))
            {
                EndWord();
                i++;
                while (i < text.Length && IsAsciiSlugChar(text[i]))
                {
                    i++;
                }

                continue;
            }

            // 5. Skip :pack+sticker: / :emoji_shortcode: tokens
            if (text[i] == ':'
                && i + 2 < text.Length
                && IsAsciiStickerChar(text[i + 1]))
            {
                var rest = text[(i + 1)..];
                var colonIdx = -1;
                var limit = Math.Min(rest.Length, 48);
                for (var k = 0; k < limit; k++)
                {
                    if (rest[k] == ':')
                    {
                        colonIdx = k;
                        break;
                    }

                    if (!IsAsciiStickerChar(rest[k]))
                    {
                        break;
                    }
                }

                if (colonIdx >= 1)
                {
                    EndWord();
                    i += colonIdx + 2;
                    continue;
                }
            }

            var c = text[i];
            if (IsAsciiLetter(c))
            {
                asciiLetters++;
                currentWordLetters++;
            }
            else if (c is '\'' or '\u2019'
                     && currentWordLetters > 0
                     && i + 1 < text.Length
                     && IsAsciiLetter(text[i + 1]))
            {
                // Keep contractions (don't, it's, we'll) in the same word.
            }
            else
            {
                EndWord();
                if (IsEastAsianChar(c))
                {
                    cjkOrEastAsian++;
                }
                else if (char.IsLetter(c) && !IsExtendedLatinChar(c))
                {
                    otherScriptLetters++;
                }
            }

            i++;
        }

        EndWord();

        var hasEnHint = IsEnglishLanguageTag(languageHint);
        if (englishWords == 0)
        {
            return false;
        }

        if (asciiLetters < (hasEnHint ? 3 : 4))
        {
            return false;
        }

        if (englishWords == 1 && asciiLetters < 5 && !hasEnHint)
        {
            return false;
        }

        if (asciiLetters <= otherScriptLetters * 2)
        {
            return false;
        }

        if (cjkOrEastAsian == 0)
        {
            return true;
        }

        return englishWords >= 3 && asciiLetters >= cjkOrEastAsian * 4;
    }

    public static bool IsEnglishLanguageTag(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return false;
        }

        var span = language.AsSpan().Trim();
        if (span.Equals("en", StringComparison.OrdinalIgnoreCase)
            || span.Equals("eng", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return span.Length >= 3
               && span[..2].Equals("en", StringComparison.OrdinalIgnoreCase)
               && span[2] is '-' or '_';
    }

    private static bool StartsWithUrl(ReadOnlySpan<char> slice)
        => slice.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
           || slice.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
           || slice.StartsWith("www.", StringComparison.OrdinalIgnoreCase);

    private static bool IsAsciiLetter(char c)
        => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');

    private static bool IsAsciiSlugChar(char c)
        => IsAsciiLetter(c) || c is (>= '0' and <= '9') or '_' or '-' or '.';

    private static bool IsAsciiStickerChar(char c)
        => IsAsciiSlugChar(c) || c == '+';

    private static bool IsExtendedLatinChar(char c)
        => c is (>= '\u00C0' and <= '\u024F') or (>= '\u1E00' and <= '\u1EFF');

    private static bool IsEastAsianChar(char c)
        => c is (>= '\u4E00' and <= '\u9FFF')   // CJK Unified Ideographs
            or (>= '\u3400' and <= '\u4DBF')    // CJK Extension A
            or (>= '\uF900' and <= '\uFAFF')    // CJK Compatibility Ideographs
            or (>= '\u3040' and <= '\u30FF')    // Hiragana + Katakana
            or (>= '\u31F0' and <= '\u31FF')    // Katakana Phonetic Extensions
            or (>= '\uAC00' and <= '\uD7AF')    // Hangul Syllables
            or (>= '\u1100' and <= '\u11FF')    // Hangul Jamo
            or (>= '\u3130' and <= '\u318F')    // Hangul Compatibility Jamo
            or (>= '\u3100' and <= '\u312F');   // Bopomofo
}
