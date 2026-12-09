using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using JsonRepair.Tests.TestCases;
using Xunit;

namespace JsonRepair.Tests;

/// <summary>
/// Unquoted string values are quoted on both engines when they sit inside an object or array.
/// Root prose is not quoted. Keys stay identifiers, and true/false/null/None stay literals
/// only when a real token boundary follows them. <c>8 67</c> is two numbers and still throws.
/// </summary>
public class UnquotedValueTests
{
    [Theory]
    [InlineData("{a: hello}", "{\"a\":\"hello\"}")]
    [InlineData("{greeting: hello world}", "{\"greeting\":\"hello world\"}")]
    [InlineData("{a: TrueStuff}", "{\"a\":\"TrueStuff\"}")]
    [InlineData("{a: hello, b: 1}", "{\"a\":\"hello\",\"b\":1}")]
    [InlineData("[hello]", "[\"hello\"]")]
    [InlineData("[a, b]", "[\"a\",\"b\"]")]
    [InlineData("{a: {b: hello}}", "{\"a\":{\"b\":\"hello\"}}")]
    [InlineData("{a: hel", "{\"a\":\"hel\"}")]
    [InlineData("{a: {b: hel", "{\"a\":{\"b\":\"hel\"}}")]
    [InlineData("{a: hello   world}", "{\"a\":\"hello   world\"}")]
    [InlineData("[foo 2 bar]", "[\"foo 2 bar\"]")]
    [InlineData("{a: false$}", "{\"a\":\"false$\"}")]
    [InlineData("{a: trueble}", "{\"a\":\"trueble\"}")]
    [InlineData("{greeting: hello world!}", "{\"greeting\":\"hello world!\"}")]
    [InlineData("{a: true}", "{\"a\":true}")]
    [InlineData("{a: false}", "{\"a\":false}")]
    [InlineData("{a: null}", "{\"a\":null}")]
    [InlineData("{a: None}", "{\"a\":null}")]
    [InlineData("{a: True}", "{\"a\":true}")]
    [InlineData("{a: False}", "{\"a\":false}")]
    [InlineData("{a: undefined}", "{\"a\":null}")]
    [InlineData("{true: 1}", "{\"true\":1}")]
    [InlineData("{None: 1}", "{\"None\":1}")]
    [InlineData("[true, false, null]", "[true,false,null]")]
    [InlineData("[hello world]", "[\"hello world\"]")]
    [InlineData("{url:https://www.bible.com/}", "{\"url\":\"https://www.bible.com/\"}")]
    [InlineData("{url:https://example.com/a//b,id:1}", "{\"url\":\"https://example.com/a//b\",\"id\":1}")]
    [InlineData("{url:https://example.com/a%20b}", "{\"url\":\"https://example.com/a%20b\"}")]
    [InlineData("{url:https://example.com/search?q=a%20b&x=1}", "{\"url\":\"https://example.com/search?q=a%20b&x=1\"}")]
    [InlineData("{url:https://example.com/a%2Fb}", "{\"url\":\"https://example.com/a%2Fb\"}")]
    [InlineData("{url:https://example.com/a%2F%2Fb,id:1}", "{\"url\":\"https://example.com/a%2F%2Fb\",\"id\":1}")]
    [InlineData("{url:https://example.com/100%}", "{\"url\":\"https://example.com/100%\"}")]
    [InlineData("{url:https://example.com/a%2,id:1}", "{\"url\":\"https://example.com/a%2\",\"id\":1}")]
    [InlineData("{file: src/app.cs}", "{\"file\":\"src/app.cs\"}")]
    [InlineData("{path: a/b}", "{\"path\":\"a/b\"}")]
    [InlineData("{file: src/a%20b.cs}", "{\"file\":\"src/a%20b.cs\"}")]
    [InlineData("{lang: C++}", "{\"lang\":\"C++\"}")]
    [InlineData("[1/2]", "[\"1/2\"]")]
    [InlineData("{\"a\":2/*foo*/,/*foo*/}", "{\"a\":2}")]
    [InlineData("[\u0661]", "[\"\u0661\"]")]
    [InlineData("[1\u0661]", "[\"1\u0661\"]")]
    [InlineData("{\u0661: 1}", "{\"\u0661\":1}")]
    [InlineData("{a: null@example.com}", "{\"a\":\"null@example.com\"}")]
    [InlineData("[true\u00A9]", "[\"true\u00A9\"]")]
    [InlineData("{a: hello: world}", "{\"a\":\"hello: world\"}")]
    [InlineData("{a: 12:30}", "{\"a\":\"12:30\"}")]
    [InlineData("{a: meet at 12:30}", "{\"a\":\"meet at 12:30\"}")]
    [InlineData("{a: mailto:user@example.com}", "{\"a\":\"mailto:user@example.com\"}")]
    [InlineData("{a: contact mailto:user@example.com}", "{\"a\":\"contact mailto:user@example.com\"}")]
    [InlineData("{a: https://example.com/a//b}", "{\"a\":\"https://example.com/a//b\"}")]
    [InlineData("{a: see https://example.com}", "{\"a\":\"see https://example.com\"}")]
    [InlineData("{a: see https://example.com today}", "{\"a\":\"see https://example.com today\"}")]
    [InlineData("{a: https://example.com/a today}", "{\"a\":\"https://example.com/a today\"}")]
    [InlineData("{a: hello world c: next}", "{\"a\":\"hello world c: next\"}")]
    [InlineData("{a: see https://example.com c: d}", "{\"a\":\"see https://example.com c: d\"}")]
    [InlineData("{a: b https://example.com c: d}", "{\"a\":\"b https://example.com c: d\"}")]
    [InlineData("{a: b mailto:user@x.com c: d}", "{\"a\":\"b mailto:user@x.com c: d\"}")]
    [InlineData("{note: done. Reason: timeout}", "{\"note\":\"done. Reason: timeout\"}")]
    [InlineData("{msg: the error was: timeout}", "{\"msg\":\"the error was: timeout\"}")]
    [InlineData("{a: see https://example.com/a//b, id: 1}", "{\"a\":\"see https://example.com/a//b\",\"id\":1}")]
    [InlineData("{a: notes file:readme.txt}", "{\"a\":\"notes file:readme.txt\"}")]
    [InlineData("{$ref: 1}", "{\"$ref\":1}")]
    [InlineData("{foo$: 1}", "{\"foo$\":1}")]
    [InlineData("{2:2}", "{\"2\":2}")]
    [InlineData("{1\u0661:1}", "{\"1\u0661\":1}")]
    [InlineData("{\u06611:1}", "{\"\u06611\":1}")]
    [InlineData("{\u0661a:1}", "{\"\u0661a\":1}")]
    [InlineData("{\u0661.\u0662:1}", "{\"\u0661.\u0662\":1}")]
    [InlineData("{\u0661e+\u0662:1}", "{\"\u0661e+\u0662\":1}")]
    [InlineData("{1\U0001D7D9:1}", "{\"1\U0001D7D9\":1}")]
    [InlineData("{12\U0001D7D9\u0661:1}", "{\"12\U0001D7D9\u0661\":1}")]
    [InlineData("[true/*x*/]", "[true]")]
    [InlineData("[false/*x*/]", "[false]")]
    [InlineData("[null/*x*/]", "[null]")]
    [InlineData("[None/*x*/]", "[null]")]
    [InlineData("[1/*x*/2]", "[1,2]")]
    [InlineData("[true/x]", "[\"true/x\"]")]
    [InlineData("[None/x]", "[\"None/x\"]")]
    [InlineData("[https://example.com/O'Reilly]", "[\"https://example.com/O'Reilly\"]")]
    [InlineData("{url:https://example.com/O'Reilly}", "{\"url\":\"https://example.com/O'Reilly\"}")]
    [InlineData("{url:https://example.com/O'Reilly,id:1}", "{\"url\":\"https://example.com/O'Reilly\",\"id\":1}")]
    [InlineData("{\"date\":2024-10-18T18:35:22.229Z}", "{\"date\":\"2024-10-18T18:35:22.229Z\"}")]
    public void BothEngines_ShouldQuoteUnquotedValues(string input, string expected)
    {
        string viaString = JsonRepairEngine.Repair(input);
        viaString.Should().Be(expected);
        Parse(viaString);

        string viaUtf8 = RepairUtf8(input);
        viaUtf8.Should().Be(expected);
        Parse(viaUtf8);
    }

    [Theory]
    [InlineData("{a: b c: d}", "{\"a\":\"b\",\"c\":\"d\"}")]
    [InlineData("{a: b c:d}", "{\"a\":\"b\",\"c\":\"d\"}")]
    [InlineData("{a: b  c : d}", "{\"a\":\"b\",\"c\":\"d\"}")]
    [InlineData("{a: b\tc: d}", "{\"a\":\"b\",\"c\":\"d\"}")]
    [InlineData("{a: $ref next: 1}", "{\"a\":\"$ref\",\"next\":1}")]
    [InlineData("{a: b c: d e: f}", "{\"a\":\"b\",\"c\":\"d\",\"e\":\"f\"}")]
    [InlineData("{a: b c: 1}", "{\"a\":\"b\",\"c\":1}")]
    [InlineData("{a: b c: true}", "{\"a\":\"b\",\"c\":true}")]
    [InlineData("{a: b $ref: item}", "{\"a\":\"b\",\"$ref\":\"item\"}")]
    [InlineData("{a: {b: c d: e}}", "{\"a\":{\"b\":\"c\",\"d\":\"e\"}}")]
    [InlineData("{a: item-1 next: 2}", "{\"a\":\"item-1\",\"next\":2}")]
    [InlineData("{a: b file: readme}", "{\"a\":\"b\",\"file\":\"readme\"}")]
    [InlineData("{a: b data: 1}", "{\"a\":\"b\",\"data\":1}")]
    [InlineData("{a: b\u00A0c: d}", "{\"a\":\"b\",\"c\":\"d\"}")]
    [InlineData("[b c: d]", "[\"b c: d\"]")]
    [InlineData("{a: [b c: d]}", "{\"a\":[\"b c: d\"]}")]
    [InlineData("{a: b c:}", "{\"a\":\"b c:\"}")]
    public void BothEngines_ShouldSplitUnquotedObjectValuesOnALaterKey(string input, string expected)
    {
        // The string engine may keep one structural space where it inserts the missing comma.
        JsonSemanticEquality.Equals(expected, JsonRepairEngine.Repair(input), out string stringReason)
            .Should().BeTrue(because: stringReason);
        JsonSemanticEquality.Equals(expected, RepairUtf8(input), out string utf8Reason)
            .Should().BeTrue(because: utf8Reason);
    }

    [Fact]
    public void BothEngines_ShouldRepairALongWhitespaceRunInLinearTime()
    {
        // Looking ahead from every space makes this quadratic. 100k gaps must stay cheap on both engines.
        // NBSP is one char here and two UTF-8 bytes; skipping the whole run keeps that linear too.
        const int count = 100_000;
        var watch = Stopwatch.StartNew();

        string spaces = "{a: b" + new string(' ', count) + "}";
        JsonSemanticEquality.Equals("{\"a\":\"b\"}", JsonRepairEngine.Repair(spaces), out string spaceReason)
            .Should().BeTrue(because: spaceReason);
        JsonSemanticEquality.Equals("{\"a\":\"b\"}", RepairUtf8(spaces), out string spaceUtf8Reason)
            .Should().BeTrue(because: spaceUtf8Reason);

        string nbsp = "{a: b" + new string('\u00A0', count) + "}";
        string viaString = JsonRepairEngine.Repair(nbsp);
        string viaUtf8 = RepairUtf8(nbsp);
        JsonSemanticEquality.Equals(viaString, viaUtf8, out string nbspReason)
            .Should().BeTrue(because: nbspReason);
        Parse(viaString);

        watch.Stop();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void BothEngines_ShouldNotSplitUnquotedValuesWhenCommaInsertionIsOff()
    {
        const string input = "{a: b c: d}";
        const string expected = "{\"a\":\"b c: d\"}";
        var options = new JsonRepairOptions { InsertMissingCommas = false };

        JsonSemanticEquality.Equals(expected, JsonRepairEngine.Repair(input, options), out string stringReason)
            .Should().BeTrue(because: stringReason);
        JsonSemanticEquality.Equals(expected, RepairUtf8(input, options), out string utf8Reason)
            .Should().BeTrue(because: utf8Reason);
    }

    [Theory]
    [InlineData("{a: hello   }", "{\"a\":\"hello\"}")]
    [InlineData("{a: hello\t}", "{\"a\":\"hello\"}")]
    [InlineData("{greeting: hello world\n}", "{\"greeting\":\"hello world\"}")]
    public void BothEngines_ShouldTrimTrailingWhitespaceFromUnquotedValues(string input, string expected)
    {
        // The string engine may keep one structural space; comparison is semantic.
        JsonSemanticEquality.Equals(expected, JsonRepairEngine.Repair(input), out string stringReason)
            .Should().BeTrue(because: stringReason);
        JsonSemanticEquality.Equals(expected, RepairUtf8(input), out string utf8Reason)
            .Should().BeTrue(because: utf8Reason);
    }

    [Theory]
    [InlineData("I cannot help with that.")]
    [InlineData("hello   world")]
    [InlineData("foo 2 bar")]
    [InlineData("false$")]
    [InlineData("trueble")]
    [InlineData("n ull")]
    [InlineData("src/app.cs")]
    [InlineData("a/b")]
    [InlineData("C++")]
    [InlineData("n /*x*/ull")]
    [InlineData("n/*x*/ull")]
    [InlineData("tr /*x*/ue")]
    [InlineData("tr/*x*/ue")]
    [InlineData("{a: \u201Chi\u201D}")]
    [InlineData("{a: \u2018hi\u2019}")]
    [InlineData("{a: hello\u201Cworld}")]
    public void BothEngines_ShouldRejectRootProseAndValuesEndedBySlashPlusOrCurlyQuotes(string input)
    {
        Action viaString = () => JsonRepairEngine.Repair(input);
        viaString.Should().Throw<JsonRepairException>();
        JsonRepairEngine.TryRepair(input, out string? repaired).Should().BeFalse();
        repaired.Should().BeNull();

        byte[] bytes = Encoding.UTF8.GetBytes(input);
        var writer = new ArrayBufferWriter<byte>();
        Action viaUtf8 = () => JsonRepairEngine.Repair(bytes, writer);
        viaUtf8.Should().Throw<JsonRepairException>();
        writer.WrittenCount.Should().Be(0);

        var tryWriter = new ArrayBufferWriter<byte>();
        JsonRepairEngine.TryRepair(bytes, tryWriter).Should().BeFalse();
        tryWriter.WrittenCount.Should().Be(0);
    }

    [Theory]
    [InlineData("[hello//comment\nworld]")]
    [InlineData("[hello//comment\r\nworld]")]
    [InlineData("[hello//comment\rworld]")]
    [InlineData("[hello\nworld]")]
    [InlineData("[hello\rworld]")]
    [InlineData("[hello\r\nworld]")]
    public void BothEngines_ShouldSplitUnquotedValuesOnLfCrAndLineComments(string input)
    {
        const string expected = "[\"hello\",\"world\"]";

        JsonSemanticEquality.Equals(expected, JsonRepairEngine.Repair(input), out string stringReason)
            .Should().BeTrue(because: stringReason);
        JsonSemanticEquality.Equals(expected, RepairUtf8(input), out string utf8Reason)
            .Should().BeTrue(because: utf8Reason);
    }

    [Fact]
    public void BothEngines_ShouldSplitPropertiesOnABareCarriageReturn()
    {
        const string input = "{a: hello\rb: world}";
        const string expected = "{\"a\":\"hello\",\"b\":\"world\"}";

        JsonSemanticEquality.Equals(expected, JsonRepairEngine.Repair(input), out string stringReason)
            .Should().BeTrue(because: stringReason);
        JsonSemanticEquality.Equals(expected, RepairUtf8(input), out string utf8Reason)
            .Should().BeTrue(because: utf8Reason);
    }

    [Theory]
    [InlineData("[n /*x*/ull]", "[\"n\",\"ull\"]")]
    [InlineData("[n/*x*/ull]", "[\"n\",\"ull\"]")]
    public void BothEngines_ShouldKeepACommentAsATokenBoundary(string input, string expected)
    {
        JsonSemanticEquality.Equals(expected, JsonRepairEngine.Repair(input), out string stringReason)
            .Should().BeTrue(because: stringReason);
        JsonSemanticEquality.Equals(expected, RepairUtf8(input), out string utf8Reason)
            .Should().BeTrue(because: utf8Reason);
    }

    [Fact]
    public void BothEngines_ShouldTreatNoBreakSpaceAfterANumberAsWhitespace()
    {
        const string input = "[1\u00A0]";
        const string expected = "[1]";

        JsonSemanticEquality.Equals(expected, JsonRepairEngine.Repair(input), out string stringReason)
            .Should().BeTrue(because: stringReason);
        JsonSemanticEquality.Equals(expected, RepairUtf8(input), out string utf8Reason)
            .Should().BeTrue(because: utf8Reason);
    }

    [Theory]
    [InlineData("[true//c\n]", "[true]")]
    [InlineData("[false//c\n]", "[false]")]
    [InlineData("[null//c\n]", "[null]")]
    [InlineData("[None//c\n]", "[null]")]
    public void BothEngines_ShouldKeepLiteralsWhenALineCommentFollows(string input, string expected)
    {
        JsonSemanticEquality.Equals(expected, JsonRepairEngine.Repair(input), out string stringReason)
            .Should().BeTrue(because: stringReason);
        JsonSemanticEquality.Equals(expected, RepairUtf8(input), out string utf8Reason)
            .Should().BeTrue(because: utf8Reason);
    }

    [Theory]
    [InlineData("[1//c\n2]")]
    public void BothEngines_ShouldKeepNumbersSeparateAcrossAComment(string input)
    {
        const string expected = "[1,2]";

        JsonSemanticEquality.Equals(expected, JsonRepairEngine.Repair(input), out string stringReason)
            .Should().BeTrue(because: stringReason);
        JsonSemanticEquality.Equals(expected, RepairUtf8(input), out string utf8Reason)
            .Should().BeTrue(because: utf8Reason);
    }

    [Theory]
    [InlineData("8 67")]
    [InlineData("{\"a\": 8 67}")]
    [InlineData("-2 7.241")]
    public void BothEngines_ShouldStillRejectWhitespaceSplitNumbers(string input)
    {
        Action viaString = () => JsonRepairEngine.Repair(input);
        viaString.Should().Throw<JsonRepairException>();

        Action viaUtf8 = () => RepairUtf8(input);
        viaUtf8.Should().Throw<JsonRepairException>();
    }

    [Theory]
    [InlineData("1/*x*/2")]
    [InlineData("-/*x*/2")]
    [InlineData("1//c\n2")]
    [InlineData("1e/*x*/2")]
    [InlineData("1/*x*/.2")]
    [InlineData("1e/*x*/+2")]
    [InlineData("1//c\n.2")]
    public void BothEngines_ShouldRejectRootNumbersJoinedByAComment(string input)
    {
        Action viaString = () => JsonRepairEngine.Repair(input);
        viaString.Should().Throw<JsonRepairException>();
        JsonRepairEngine.TryRepair(input, out string? repaired).Should().BeFalse();
        repaired.Should().BeNull();

        byte[] bytes = Encoding.UTF8.GetBytes(input);
        var writer = new ArrayBufferWriter<byte>();
        Action viaUtf8 = () => JsonRepairEngine.Repair(bytes, writer);
        viaUtf8.Should().Throw<JsonRepairException>();
        writer.WrittenCount.Should().Be(0);
    }

    // Without comma insertion nothing else separates the two numbers, so the gap itself must.
    [Theory]
    [InlineData("1/*x*/2")]
    [InlineData("1/*x*/.2")]
    [InlineData("1e/*x*/+2")]
    [InlineData("1 .2")]
    [InlineData("1e +2")]
    [InlineData("[1/*x*/.2]")]
    [InlineData("[1e/*x*/+2]")]
    [InlineData("[1 .2]")]
    public void BothEngines_ShouldNotFuseNumbersAcrossAGapWithoutCommaInsertion(string input)
    {
        var options = new JsonRepairOptions { InsertMissingCommas = false };

        Action viaString = () => JsonRepairEngine.Repair(input, options);
        viaString.Should().Throw<JsonRepairException>();

        byte[] bytes = Encoding.UTF8.GetBytes(input);
        var writer = new ArrayBufferWriter<byte>();
        Action viaUtf8 = () => JsonRepairEngine.Repair(bytes, writer, options);
        viaUtf8.Should().Throw<JsonRepairException>();
        writer.WrittenCount.Should().Be(0);
    }

    [Fact]
    public void BothEngines_ShouldStillEndANonUrlValueAtAnApostrophe()
    {
        const string input = "{greeting: hello'world}";

        Action viaString = () => JsonRepairEngine.Repair(input);
        viaString.Should().Throw<JsonRepairException>();

        Action viaUtf8 = () => RepairUtf8(input);
        viaUtf8.Should().Throw<JsonRepairException>();
    }

    [Fact]
    public void Repair_ShouldEscapeBackslashInsideUnquotedValue()
    {
        const string input = "{a: hello\\world}";
        const string expected = "{\"a\":\"hello\\\\world\"}";

        JsonRepairEngine.Repair(input).Should().Be(expected);
        RepairUtf8(input).Should().Be(expected);
    }

    private static string RepairUtf8(string input, JsonRepairOptions? options = null)
    {
        var writer = new ArrayBufferWriter<byte>();
        JsonRepairEngine.Repair(Encoding.UTF8.GetBytes(input).AsSpan(), writer, options);
        return Encoding.UTF8.GetString(writer.WrittenSpan);
    }

    private static void Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.ValueKind.Should().NotBe(JsonValueKind.Undefined);
    }
}
