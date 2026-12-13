using System.Numerics;
using System.Runtime.InteropServices;
using SolarWin.Helpers;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class SimdHotPathTests
{
    #region 1. MessageTextScanner

    [Fact]
    public void MessageTextScannerFastRejectsPlainMessagesWithColons()
    {
        Assert.Empty(MessageTextScanner.ExtractStickerPlaceholders("会议时间 12:30，注意: 别迟到"));
        Assert.Null(MessageTextScanner.ExtractFirstWebUrl("今天天气不错 12:30 吃午饭"));
        Assert.Empty(MessageTextScanner.FindFencedCodeBlocks("普通消息没有代码块", 8));
    }

    [Fact]
    public void MessageTextScannerExtractsAndStripsStickersIgnoringCodeBlocks()
    {
        const string text = "你好 :pack+hi: :PACK+HI: ```md\n:inside+code:\n``` :cat+wave:";
        var stickers = MessageTextScanner.ExtractStickerPlaceholders(text);
        Assert.Equal([":pack+hi:", ":cat+wave:"], stickers);

        var stripped = MessageTextScanner.StripStickerPlaceholders(text);
        Assert.DoesNotContain(":pack+hi:", stripped, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(":cat+wave:", stripped, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(":inside+code:", stripped, StringComparison.Ordinal);
    }

    [Fact]
    public void MessageTextScannerExtractsFirstUrlOutsideCodeBlocksAndTrimsPunctuation()
    {
        const string text = "```txt\nhttps://ignored.example/in-code\n```\n看这里 (HTTPS://example.com/path?a=1), 谢谢！";
        var url = MessageTextScanner.ExtractFirstWebUrl(text);
        Assert.Equal("https://example.com/path?a=1", url);
    }

    [Fact]
    public void MessageTextScannerCapsFencedCodeBlocks()
    {
        var text = string.Join("\n", Enumerable.Range(0, 5).Select(i => $"```cs\nvar x = {i};\n```"));
        var blocks = MessageTextScanner.FindFencedCodeBlocks(text, maxBlocks: 3);
        Assert.Equal(3, blocks.Count);
        Assert.Equal("cs", blocks[0].Language);
        Assert.Equal("var x = 0;", blocks[0].Code);
        Assert.Equal("var x = 2;", blocks[2].Code);
    }

    #endregion

    #region 2. CodeHighlighting SIMD Span Lexer

    [Fact]
    public void CodeHighlightingHandlesCommentsStringsEscapesNumbersAndKeywords()
    {
        const string code = """
            public async void Test() {
                var s1 = "a\"b\\";
                var s2 = 'x\'y';
                var s3 = `tmpl`;
                var hex = 0x1aF0;
                var flt = 3.14;
                var bad1 = foo42;
                var bad2 = 42px;
                var bad3 = variable;
                /* block
                   comment */
                # hash comment
                RETURN true; // line comment
            }
            """;

        var normalizedCode = code.Replace("\r\n", "\n");
        var spans = CodeHighlighting.Tokenize(normalizedCode, CancellationToken.None);
        var tokens = spans.Select(s => (Text: normalizedCode.Substring(s.Start, s.Length), s.Color)).ToList();

        Assert.Contains(("public", CodeHighlighting.Kind.Keyword), tokens);
        Assert.Contains(("async", CodeHighlighting.Kind.Keyword), tokens);
        Assert.Contains(("void", CodeHighlighting.Kind.Keyword), tokens);
        Assert.Contains(("\"a\\\"b\\\\\"", CodeHighlighting.Kind.String), tokens);
        Assert.Contains(("'x\\'y'", CodeHighlighting.Kind.String), tokens);
        Assert.Contains(("`tmpl`", CodeHighlighting.Kind.String), tokens);
        Assert.Contains(("0x1aF0", CodeHighlighting.Kind.Number), tokens);
        Assert.Contains(("3.14", CodeHighlighting.Kind.Number), tokens);
        Assert.Contains(("/* block\n       comment */", CodeHighlighting.Kind.Comment), tokens);
        Assert.Contains(("# hash comment", CodeHighlighting.Kind.Comment), tokens);
        Assert.Contains(("RETURN", CodeHighlighting.Kind.Keyword), tokens);
        Assert.Contains(("true", CodeHighlighting.Kind.Keyword), tokens);
        Assert.Contains(("// line comment", CodeHighlighting.Kind.Comment), tokens);

        Assert.DoesNotContain(tokens, t => t.Text is "42" or "foo42" or "42px" or "variable");
    }

    [Fact]
    public void CodeHighlightingRespectsUnicodeWordBoundariesAndUnterminatedLiterals()
    {
        const string code = "中文var var中文 \"unclosed\n/* unclosed\nreturn 99;";
        var spans = CodeHighlighting.Tokenize(code, CancellationToken.None);
        var tokens = spans.Select(s => (Text: code.Substring(s.Start, s.Length), s.Color)).ToList();

        Assert.DoesNotContain(tokens, t => t.Text == "var");
        Assert.Contains(("return", CodeHighlighting.Kind.Keyword), tokens);
        Assert.Contains(("99", CodeHighlighting.Kind.Number), tokens);
    }

    #endregion

    #region 3. LocalTextTokenizer Multi-Char Stopwords & Span Emission

    [Fact]
    public void TokenizerSplitsMultiCharAndSingleCharCjkStopwordsInSinglePass()
    {
        var tokenizer = new LocalTextTokenizer(["的", "了", "因为", "所以", "我们", "因为所以"]);
        var input = "因为我们测试的向量化算法所以运行了非常流畅";

        var listTokens = tokenizer.Tokenize(input).ToList();
        var spanTokens = new List<string>();
        tokenizer.TokenizeTo(input, span => spanTokens.Add(span.ToString()));

        Assert.Equal(listTokens, spanTokens);
        Assert.DoesNotContain("因为", listTokens);
        Assert.DoesNotContain("所以", listTokens);
        Assert.DoesNotContain("我们", listTokens);
        Assert.Contains("测试", listTokens);
        Assert.Contains("向量化算法", listTokens);
        Assert.Contains("运行", listTokens);
        Assert.Contains("非常流畅", listTokens);
    }

    [Fact]
    public void TokenizerMatchesLongestOverlappingMultiCharStopword()
    {
        var tokenizer = new LocalTextTokenizer(["因为", "因为所以"]);
        var tokens = tokenizer.Tokenize("前置因为所以后置").ToList();
        Assert.Equal(["前置", "后置"], tokens);
    }

    #endregion

    #region 4. SimdBoxHitTest

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(29)]
    public void SimdBoxHitTestMatchesScalarOracleAndPrefersTopmostBox(int count)
    {
        var lefts = new float[count];
        var tops = new float[count];
        var rights = new float[count];
        var bottoms = new float[count];

        for (var i = 0; i < count; i++)
        {
            // Overlapping staircase so many points hit multiple boxes across vector boundaries.
            lefts[i] = i * 5f;
            tops[i] = i * 3f;
            rights[i] = i * 5f + 30f;
            bottoms[i] = i * 3f + 20f;
        }

        for (var qx = -5f; qx <= count * 5f + 35f; qx += 4.5f)
        {
            for (var qy = -5f; qy <= count * 3f + 25f; qy += 6.5f)
            {
                var expected = -1;
                for (var i = count - 1; i >= 0; i--)
                {
                    if (qx >= lefts[i] && qx <= rights[i] && qy >= tops[i] && qy <= bottoms[i])
                    {
                        expected = i;
                        break;
                    }
                }

                var actual = SimdBoxHitTest.FindTopmostContaining(qx, qy, lefts, tops, rights, bottoms, count);
                Assert.Equal(expected, actual);
            }
        }
    }

    #endregion

    #region 5. PcmAudioSimd & HtmlMetadataParser

    [Fact]
    public void AttenuatePcm16MatchesScalarWithinOneLsbAcrossVectorAndTail()
    {
        var sampleCount = Vector<short>.Count * 5 + 3;
        var input = new short[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            input[i] = i switch
            {
                0 => short.MinValue,
                1 => short.MaxValue,
                2 => 0,
                _ => (short)((i * 3917) % 65535 - 32768),
            };
        }

        var srcBytes = MemoryMarshal.AsBytes(input.AsSpan());
        var dstBytes = new byte[srcBytes.Length];
        PcmAudioSimd.AttenuatePcm16BySixth(srcBytes, dstBytes);

        var output = MemoryMarshal.Cast<byte, short>(dstBytes.AsSpan());
        for (var i = 0; i < sampleCount; i++)
        {
            var expected = (short)(input[i] / 6);
            Assert.InRange(output[i], expected - 1, expected + 1);
        }
    }

    [Fact]
    public void ComputeRmsLevelPcm16IsOverflowFreeAndAccurate()
    {
        Assert.Equal(0f, PcmAudioSimd.ComputeRmsLevelPcm16([]));

        var silent = new short[1024];
        Assert.Equal(0f, PcmAudioSimd.ComputeRmsLevelPcm16(silent));

        // 10,000 samples of short.MinValue would overflow 32-bit int accumulators,
        // proving 64-bit SIMD widening stays exact.
        var fullScale = new short[10_000];
        Array.Fill(fullScale, short.MinValue);
        Assert.InRange(PcmAudioSimd.ComputeRmsLevelPcm16(fullScale), 0.999f, 1.0f);

        var halfScale = new short[963]; // non-multiple of vector width
        Array.Fill(halfScale, (short)16384);
        Assert.InRange(PcmAudioSimd.ComputeRmsLevelPcm16(halfScale), 0.499f, 0.501f);
    }

    [Fact]
    public void ShouldSkipStaticFrameRespectsDiffAndKeepAlive()
    {
        var frameA = new byte[64 * 1024];
        var frameB = new byte[64 * 1024];
        Array.Fill(frameA, (byte)0x5A);
        Array.Fill(frameB, (byte)0x5A);

        Assert.False(PcmAudioSimd.ShouldSkipStaticFrame(frameA, frameB, hasPreviousFrame: false, 100, 0, 1000));
        Assert.True(PcmAudioSimd.ShouldSkipStaticFrame(frameA, frameB, hasPreviousFrame: true, 500, 100, 1000));
        Assert.False(PcmAudioSimd.ShouldSkipStaticFrame(frameA, frameB, hasPreviousFrame: true, 1100, 100, 1000));

        frameB[^1] = 0x5B;
        Assert.False(PcmAudioSimd.ShouldSkipStaticFrame(frameA, frameB, hasPreviousFrame: true, 500, 100, 1000));
    }

    [Fact]
    public void HtmlMetadataParserSlicesHeadIgnoresCommentsAndBodyAndHandlesQuotedAngleBrackets()
    {
        const string html = """
            <!doctype html>
            <html>
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width" />
              <!-- <meta property="og:title" content="Commented Out" /> -->
              <meta property="og:title" content="Solar &amp; WinUI &gt; Fast" />
              <meta name='description' content="A > B   <b>desc</b>" />
              <meta property="og:site_name" content="SolarNet" />
              <meta property="og:image" content="/cover.png" />
              <title>Fallback Title</title>
            </head>
            <body>
              <meta property="og:title" content="Body Override Must Be Ignored" />
              <p>Huge body content...</p>
            </body>
            </html>
            """;

        var parsed = HtmlMetadataParser.Parse(html);
        Assert.Equal("Solar & WinUI > Fast", parsed.Title);
        Assert.Equal("A > B desc", parsed.Description);
        Assert.Equal("SolarNet", parsed.SiteName);
        Assert.Equal("/cover.png", parsed.ImageUrl);
    }

    [Fact]
    public void HtmlMetadataParserFallsBackToHtmlTitleWhenNoOgMeta()
    {
        const string html = "<html><head><title>  Hello\r\n  World &amp; Co  </title></head><body></body></html>";
        var parsed = HtmlMetadataParser.Parse(html);
        Assert.Equal("Hello World & Co", parsed.Title);
        Assert.Null(parsed.Description);
    }

    #endregion
}
