using System;
using System.Buffers;
using System.Text;

namespace JsonRepair.Internal;

internal ref struct Utf8JsonRepairStateMachine
{
    private ReadOnlySpan<byte> _input;
    private readonly JsonRepairOptions _options;
    private readonly IBufferWriter<byte> _writer;
    private ByteStack _structureStack;
    private byte _lastWrittenByte;
    private bool _pendingComma;
    private bool _skippedWhitespace;

    public Utf8JsonRepairStateMachine(ReadOnlySpan<byte> input, JsonRepairOptions options, IBufferWriter<byte> writer, Span<byte> stackBuffer)
    {
        _options = options;
        _writer = writer;
        _structureStack = new ByteStack(stackBuffer);
        _lastWrittenByte = 0;
        _pendingComma = false;

        if (options.StripMarkdownFences) {
            input = StripMarkdownFences(input);
        }
        _input = input;
    }

    public void Repair()
    {
        try {
            int index = 0;
            bool inString = false;
            byte currentQuote = 0;
            bool expectedValue = false;

            // Skip leading noise until first JSON token ({, [, ", ', number, or literal)
            int start = FindFirstJsonToken(_input);
            if (start > 0 && start < _input.Length) {
                index = start;
            }

            while (index < _input.Length) {
                byte b = _input[index];

                if (inString) {
                    FlushPendingComma();
                    if (b == currentQuote && !IsEscaped(_input, index)) {
                        byte outQuote = currentQuote == (byte)'\'' ? (byte)'"' : currentQuote;
                        WriteByte(outQuote);
                        inString = false;
                        currentQuote = 0;
                        expectedValue = false;
                    }
                    else if (b < 32) {
                        switch (b) {
                            case (byte)'\n': WriteString("\\n"); break;
                            case (byte)'\r': WriteString("\\r"); break;
                            case (byte)'\t': WriteString("\\t"); break;
                            case (byte)'\b': WriteString("\\b"); break;
                            case (byte)'\f': WriteString("\\f"); break;
                            default: WriteHexEscape(b); break;
                        }
                    }
                    else if (b == (byte)'"' && currentQuote == (byte)'\'') {
                        WriteString("\\\"");
                    }
                    else {
                        WriteByte(b);
                    }
                    index++;
                    continue;
                }

                if (b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r') {
                    // Remember the gap. Dropping it entirely would glue "fal\nse" into false and "n ull" into null.
                    _skippedWhitespace = true;
                    index++;
                    continue;
                }

                // U+00A0 NO-BREAK SPACE. The string engine already skips it via char.IsWhiteSpace.
                if (IsNbspAt(_input, index)) {
                    _skippedWhitespace = true;
                    index += 2;
                    continue;
                }

                // Strip single-line (//) and multi-line (/* */) comments. Do this before clearing the
                // whitespace flag: a comment is itself a boundary, and whitespace before it must
                // still separate the tokens on either side ("n /*x*/ull" must not become null).
                if (b == (byte)'/' && _options.StripComments) {
                    byte next = index + 1 < _input.Length ? _input[index + 1] : (byte)0;
                    if (next == (byte)'/') {
                        index += 2;
                        while (index < _input.Length && _input[index] is not (byte)'\n' and not (byte)'\r') {
                            index++;
                        }
                        _skippedWhitespace = true;
                        continue;
                    }
                    if (next == (byte)'*') {
                        index += 2;
                        while (index + 1 < _input.Length && !(_input[index] == (byte)'*' && _input[index + 1] == (byte)'/')) {
                            index++;
                        }
                        if (index + 1 < _input.Length && _input[index] == (byte)'*' && _input[index + 1] == (byte)'/') {
                            index += 2; // Skip closing */
                        }
                        else {
                            index = _input.Length; // Unterminated block comment at end of input
                        }
                        _skippedWhitespace = true;
                        continue;
                    }
                }

                bool separatedByWhitespace = _skippedWhitespace;
                _skippedWhitespace = false;

                if (b is (byte)'"' or (byte)'\'') {
                    SeparateFromPreviousValue(expectedValue);
                    FlushPendingComma();
                    inString = true;
                    currentQuote = b;
                    byte outQuote = b == (byte)'\'' ? (byte)'"' : b;
                    WriteByte(outQuote);
                    index++;
                    continue;
                }

                if (b is (byte)'{' or (byte)'[') {
                    SeparateFromPreviousValue(expectedValue);
                    FlushPendingComma();
                    _structureStack.Push(b);
                    WriteByte(b);
                    expectedValue = false;
                    index++;
                    continue;
                }

                if (b is (byte)'}' or (byte)']') {
                    // If trailing commas should be stripped, discard pending comma
                    if (_options.StripTrailingCommas) {
                        _pendingComma = false;
                    }
                    else {
                        FlushPendingComma();
                    }

                    byte closeByte = b;
                    if (_structureStack.Count > 0) {
                        byte open = _structureStack.Pop();
                        byte matching = open == (byte)'{' ? (byte)'}' : (byte)']';
                        if (matching != b) {
                            // Repair mismatched closing bracket by emitting the one matching the open bracket
                            closeByte = matching;
                        }
                    }

                    WriteByte(closeByte);
                    expectedValue = false;
                    index++;

                    if (_structureStack.Count == 0) {
                        break;
                    }
                    continue;
                }

                if (b == (byte)':') {
                    FlushPendingComma();
                    WriteByte((byte)':');
                    expectedValue = true;
                    index++;
                    continue;
                }

                if (b == (byte)',') {
                    _pendingComma = true;
                    expectedValue = false;
                    index++;
                    continue;
                }

                // Object key position: inside '{' and not after ':' — literals there are keys and must be quoted, not converted.
                // Unquoted text is quoted only inside an object or array. Root prose stays prose and fails validation.
                bool inKeyPosition = _structureStack.Count > 0 && _structureStack.Peek() == (byte)'{' && !expectedValue;
                bool quoteAsValue = !inKeyPosition && _structureStack.Count > 0;

                // Check for non-standard literals (None, True, False, undefined, NaN)
                if (_options.ConvertNonStandardLiterals && !inKeyPosition && TryMatchLiteral(_input, index, out ReadOnlySpan<byte> repairedLiteral, out int literalLen)) {
                    SeparateFromPreviousValue(expectedValue);
                    FlushPendingComma();
                    WriteBytes(repairedLiteral);
                    index += literalLen;
                    expectedValue = false;
                    continue;
                }

                // true/false/null stay literals. The word boundary keeps "trueble" a string.
                if (!inKeyPosition && TryMatchStandardLiteral(_input, index, out ReadOnlySpan<byte> standardLiteral, out int standardLen)) {
                    SeparateFromPreviousValue(expectedValue);
                    FlushPendingComma();
                    WriteBytes(standardLiteral);
                    index += standardLen;
                    expectedValue = false;
                    continue;
                }

                // A key may mix ASCII digits with Nd digits ({1١:1}). Values stay ASCII-only numbers.
                if (inKeyPosition && (b is >= (byte)'0' and <= (byte)'9' or (byte)'-')) {
                    int keyLen = GetNumericKeyLength(_input, index);
                    if (keyLen > 0) {
                        SeparateFromPreviousValue(expectedValue);
                        FlushPendingComma();
                        ReadOnlySpan<byte> keySpan = _input.Slice(index, keyLen);
                        if (_options.QuoteUnquotedKeys) {
                            WriteByte((byte)'"');
                            WriteBytes(keySpan);
                            WriteByte((byte)'"');
                        }
                        else {
                            WriteBytes(keySpan);
                        }
                        index += keyLen;
                        continue;
                    }
                }

                // Check for numbers. JSON number values are ASCII digits only.
                if (!inKeyPosition && (b is >= (byte)'0' and <= (byte)'9' or (byte)'-')) {
                    int len = GetNumberLength(_input, index);
                    // A digit run glued to more value text (a date, a UUID) is an unquoted string.
                    // A pure number token, even an invalid one such as "2." or "0789", is left as a
                    // number: repairing those is number normalization, a separate repair.
                    if (len > 0 && !(quoteAsValue && ContinuesUnquotedValue(_input, index + len))) {
                        SeparateFromPreviousValue(expectedValue);
                        FlushPendingComma();
                        // A comment between numbers must not glue them ("1/*x*/2" is not 12).
                        // A comma flushed above already separates them; the space covers the root
                        // when missing commas are not inserted and the comma was never written.
                        if (separatedByWhitespace && IsNumberFusionChar(_lastWrittenByte)) {
                            WriteByte((byte)' ');
                        }
                        WriteBytes(_input.Slice(index, len));
                        expectedValue = false;
                        index += len;
                        continue;
                    }
                }

                // Unquoted object keys stay identifiers (letters, digits, '_', '-', '$', non-ASCII).
                if (inKeyPosition && b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (byte)'_' or (byte)'$' or >= 0x80) {
                    SeparateFromPreviousValue(expectedValue);
                    FlushPendingComma();
                    int len = GetIdentifierLength(_input, index);
                    // An Nd-leading key may be numeric-shaped ("١.٢", "١e+٢") or an identifier ("١a").
                    // The longer reading wins. Only BMP digits (at most 3 UTF-8 bytes) start a numeric
                    // key here, matching the string engine, which sees a supplementary digit as a surrogate.
                    if (UnicodeDigitByteLength(_input, index) is > 0 and < 4) {
                        len = Math.Max(len, GetNumericKeyLength(_input, index));
                    }
                    ReadOnlySpan<byte> identifier = _input.Slice(index, len);

                    if (_options.QuoteUnquotedKeys) {
                        WriteByte((byte)'"');
                        WriteBytes(identifier);
                        WriteByte((byte)'"');
                    }
                    else {
                        WriteBytes(identifier);
                    }

                    // A written identifier completes whatever slot it filled. Leaving expectedValue set
                    // would let the next identifier follow without a separator, fusing "n ull" into null.
                    expectedValue = false;
                    index += len;
                    continue;
                }

                // Unquoted string values inside an object or array: {a: hello world}, [a, b], https://...
                if (quoteAsValue && (IsUnquotedValueStart(_input, index) || b is >= (byte)'0' and <= (byte)'9' or (byte)'-')) {
                    // Only an object value can be followed by another key. A missing comma is
                    // "b c:" when InsertMissingCommas is on; with it off the value stays one string.
                    bool stopAtNextKey = _options.InsertMissingCommas && _structureStack.Peek() == (byte)'{';
                    int len = ScanUnquotedValueLength(_input, index, stopAtNextKey);
                    if (len > 0) {
                        SeparateFromPreviousValue(expectedValue);
                        FlushPendingComma();
                        WriteQuoted(_input.Slice(index, len));
                        expectedValue = false;
                        index += len;
                        continue;
                    }
                }

                // Curly quotes end a value. Emit the three bytes raw so validation rejects them;
                // converting typographic quotes is a separate repair.
                if (IsCurlyQuoteAt(_input, index)) {
                    WriteBytes(_input.Slice(index, 3));
                    index += 3;
                    continue;
                }

                // The string engine keeps one space between raw tokens. Without it, dropped
                // whitespace or a comment fuses "n ull" into null, "fal\nse" into false, and
                // "1/*x*/.2" into 1.2. A pending comma is written first, so it is the last byte checked.
                FlushPendingComma();
                if (separatedByWhitespace && NeedsTokenSeparator(_lastWrittenByte, b)) {
                    WriteByte((byte)' ');
                }

                WriteByte(b);
                index++;
            }

            // Auto-close unclosed strings
            if (inString && _options.AutoCloseStructures) {
                byte outQuote = currentQuote == (byte)'\'' ? (byte)'"' : currentQuote;
                WriteByte(outQuote);
            }

            // Auto-close unclosed objects/arrays
            if (_options.AutoCloseStructures) {
                while (_structureStack.Count > 0) {
                    byte open = _structureStack.Pop();
                    if (_options.StripTrailingCommas) {
                        _pendingComma = false;
                    }
                    else {
                        FlushPendingComma();
                    }
                    WriteByte(open == (byte)'{' ? (byte)'}' : (byte)']');
                }
            }
        }
        finally {
            _structureStack.Release();
        }
    }

    private static ReadOnlySpan<byte> StripMarkdownFences(ReadOnlySpan<byte> input)
    {
        input = TrimWhitespace(input);
        if (input.StartsWith("```json"u8)) {
            input = input[7..];
        }
        else if (input.StartsWith("```"u8)) {
            input = input[3..];
        }

        if (input.EndsWith("```"u8)) {
            input = input[..^3];
        }

        return TrimWhitespace(input);
    }

    private static ReadOnlySpan<byte> TrimWhitespace(ReadOnlySpan<byte> input)
    {
        int start = 0;
        while (start < input.Length && input[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') {
            start++;
        }
        int end = input.Length - 1;
        while (end >= start && input[end] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') {
            end--;
        }
        return start <= end ? input.Slice(start, end - start + 1) : ReadOnlySpan<byte>.Empty;
    }

    private static int FindFirstJsonToken(ReadOnlySpan<byte> span)
    {
        bool leadingUnquoted = false;
        for (int i = 0; i < span.Length; i++) {
            byte b = span[i];

            // Skip comments: prose before JSON may contain them
            if (b == (byte)'/' && i + 1 < span.Length) {
                if (span[i + 1] == (byte)'/') {
                    i += 2;
                    while (i < span.Length && span[i] is not (byte)'\n' and not (byte)'\r') {
                        i++;
                    }
                    continue;
                }
                if (span[i + 1] == (byte)'*') {
                    i += 2;
                    while (i + 1 < span.Length && !(span[i] == (byte)'*' && span[i + 1] == (byte)'/')) {
                        i++;
                    }
                    i = Math.Min(i + 1, span.Length - 1); // land on the closing '/' or at the end
                    continue;
                }
            }

            // Skip over quoted sections: brackets inside a string (e.g. input "[") are content, not tokens
            if (b is (byte)'"' or (byte)'\'') {
                byte quote = b;
                int quoteStart = i;
                i++;
                while (i < span.Length && (span[i] != quote || IsEscaped(span, i))) {
                    i++;
                }
                if (i >= span.Length) {
                    // Unterminated quote: when only whitespace precedes it, the JSON starts at this quote
                    if (IsWhitespaceOnly(span[..quoteStart])) {
                        return quoteStart;
                    }
                    i = quoteStart; // otherwise it's prose (e.g. an apostrophe): keep scanning
                }
                continue;
            }

            if (b is (byte)'{' or (byte)'[') {
                return i;
            }

            // Literal candidates: only a full literal with word boundary counts; otherwise skip the prose word.
            // A literal after other unquoted text ("foo true") belongs to that text, not a new document.
            if (b is (byte)'t' or (byte)'f' or (byte)'n' or (byte)'T' or (byte)'F' or (byte)'N' or (byte)'u') {
                if (!leadingUnquoted && (TryMatchLiteral(span, i, out _, out _) || StartsWithStandardLiteral(span, i))) {
                    return i;
                }
                while (i < span.Length && IsIdentifierChar(span[i])) {
                    i++;
                }
                i--;
                leadingUnquoted = true;
            }
            else if (IsUnquotedValueStart(span, i)) {
                leadingUnquoted = true;
            }

            // Number start: only when not glued to a prose word (e.g. the "123" in "callback_123").
            // A number inside leading unquoted text ("foo 2 bar") is part of that string; a later '{' or '['
            // still wins above, so prose wrapped around an object is unchanged.
            if (!leadingUnquoted && b is (>= (byte)'0' and <= (byte)'9') or (byte)'-') {
                if (i == 0 || !IsIdentifierChar(span[i - 1])) {
                    return i;
                }
            }
        }
        return 0;
    }

    private static bool StartsWithStandardLiteral(ReadOnlySpan<byte> span, int index)
    {
        ReadOnlySpan<byte> slice = span[index..];
        return MatchLiteralWord(slice, "true"u8) || MatchLiteralWord(slice, "false"u8) || MatchLiteralWord(slice, "null"u8);
    }

    private static bool IsWhitespaceOnly(ReadOnlySpan<byte> span)
    {
        foreach (byte b in span) {
            if (b is not (byte)' ' and not (byte)'\t' and not (byte)'\n' and not (byte)'\r') {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Emits the separator a value needs when it directly follows another value.
    /// </summary>
    /// <remarks>
    /// Inside a container this repairs a missing comma. At the root it deliberately produces invalid
    /// JSON, because two root values must not be run together: without a separator the dropped
    /// whitespace fuses them, turning "8 67" into 867 and "n ull" into null — numbers and literals that
    /// were never in the input. The validator rejects the separated form instead, which matches both
    /// upstreams: josdejong throws and mangiucugna reports failure, and neither ever fuses tokens.
    /// </remarks>
    private void SeparateFromPreviousValue(bool expectedValue)
    {
        if (!expectedValue && _options.InsertMissingCommas) {
            EnsureCommaIfMissing();
        }
    }

    private void EnsureCommaIfMissing()
    {
        if (!_pendingComma && _lastWrittenByte is not 0 and not (byte)'{' and not (byte)'[' and not (byte)':' and not (byte)',') {
            _pendingComma = true;
        }
    }

    private void FlushPendingComma()
    {
        if (_pendingComma) {
            WriteByte((byte)',');
            _pendingComma = false;
        }
    }

    private static bool IsEscaped(ReadOnlySpan<byte> span, int index)
    {
        int count = 0;
        for (int i = index - 1; i >= 0 && span[i] == (byte)'\\'; i--) {
            count++;
        }
        return (count % 2) != 0;
    }

    private static bool TryMatchLiteral(ReadOnlySpan<byte> span, int index, out ReadOnlySpan<byte> replacement, out int length)
    {
        replacement = default;
        length = 0;
        ReadOnlySpan<byte> slice = span[index..];

        if (MatchLiteralWord(slice, "None"u8)) {
            replacement = "null"u8;
            length = 4;
            return true;
        }
        if (MatchLiteralWord(slice, "True"u8)) {
            replacement = "true"u8;
            length = 4;
            return true;
        }
        if (MatchLiteralWord(slice, "False"u8)) {
            replacement = "false"u8;
            length = 5;
            return true;
        }
        if (MatchLiteralWord(slice, "undefined"u8)) {
            replacement = "null"u8;
            length = 9;
            return true;
        }
        if (MatchLiteralWord(slice, "NaN"u8)) {
            replacement = "null"u8;
            length = 3;
            return true;
        }

        return false;
    }

    private static bool TryMatchStandardLiteral(ReadOnlySpan<byte> span, int index, out ReadOnlySpan<byte> replacement, out int length)
    {
        replacement = default;
        length = 0;
        ReadOnlySpan<byte> slice = span[index..];

        if (MatchLiteralWord(slice, "true"u8)) {
            replacement = "true"u8;
            length = 4;
            return true;
        }
        if (MatchLiteralWord(slice, "false"u8)) {
            replacement = "false"u8;
            length = 5;
            return true;
        }
        if (MatchLiteralWord(slice, "null"u8)) {
            replacement = "null"u8;
            length = 4;
            return true;
        }

        return false;
    }

    // A literal ends at whitespace or a value stop. "trueble" and "null@example.com" are one token;
    // "@" and "©" are not boundaries, so the word is not taken as the literal and then split.
    private static bool MatchLiteralWord(ReadOnlySpan<byte> slice, ReadOnlySpan<byte> word)
    {
        return slice.StartsWith(word)
            && (slice.Length == word.Length || IsValueTokenBoundary(slice, word.Length));
    }

    private static bool IsValueTokenBoundary(ReadOnlySpan<byte> slice, int index)
    {
        if ((uint)index >= (uint)slice.Length) {
            return true;
        }
        byte b = slice[index];
        if (b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r') {
            return true;
        }
        if (IsNbspAt(slice, index) || IsCurlyQuoteAt(slice, index)) {
            return true;
        }
        // // and /* end a literal. A single '/' does not, so "true/x" stays one unquoted value.
        if (b == (byte)'/' && index + 1 < slice.Length && slice[index + 1] is (byte)'/' or (byte)'*') {
            return true;
        }
        return IsUnquotedValueStop(b);
    }

    private static bool IsIdentifierChar(byte b)
    {
        return b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9') or (byte)'_' or (byte)'-' or (byte)'$' or >= 0x80;
    }

    private static int GetNumberLength(ReadOnlySpan<byte> span, int start)
    {
        int len = 0;
        while (start + len < span.Length) {
            byte b = span[start + len];
            if (b is (>= (byte)'0' and <= (byte)'9') or (byte)'.' or (byte)'-' or (byte)'+' or (byte)'e' or (byte)'E') {
                len++;
            }
            else {
                break;
            }
        }
        return len;
    }

    // Object keys keep Nd digits that follow an ASCII number ("1١"), which are not JSON number values.
    private static int GetNumericKeyLength(ReadOnlySpan<byte> span, int start)
    {
        int len = 0;
        while (start + len < span.Length) {
            byte b = span[start + len];
            if (b is (>= (byte)'0' and <= (byte)'9') or (byte)'.' or (byte)'-' or (byte)'+' or (byte)'e' or (byte)'E') {
                len++;
                continue;
            }
            int digitBytes = UnicodeDigitByteLength(span, start + len);
            if (digitBytes == 0) {
                break;
            }
            len += digitBytes;
        }
        return len;
    }

    private static int UnicodeDigitByteLength(ReadOnlySpan<byte> span, int index)
    {
        if ((uint)index >= (uint)span.Length) {
            return 0;
        }
        if (System.Text.Rune.DecodeFromUtf8(span[index..], out System.Text.Rune rune, out int bytes) != System.Buffers.OperationStatus.Done) {
            return 0;
        }
        if (rune.Value > '9' && System.Text.Rune.IsDigit(rune)) {
            return bytes;
        }
        return 0;
    }

    private static bool IsNumberFusionChar(byte b)
    {
        return b is (>= (byte)'0' and <= (byte)'9') or (byte)'.' or (byte)'-' or (byte)'+' or (byte)'e' or (byte)'E';
    }

    private static int GetIdentifierLength(ReadOnlySpan<byte> span, int start)
    {
        int len = 0;
        while (start + len < span.Length) {
            byte b = span[start + len];
            if (b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9') or (byte)'_' or (byte)'-' or (byte)'$' or >= 0x80) {
                len++;
            }
            else {
                break;
            }
        }
        return len;
    }

    // ',' '[' ']' '{' '}' CR LF and quotes end an unquoted value. '/' and '+' continue one
    // (paths, C++). ':' does not end one by itself: colons belong inside values (URLs, times)
    // and only terminate keys. A later "key:" after whitespace ends the value early.
    private static bool IsUnquotedValueStop(byte b)
    {
        return b is (byte)',' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'\n' or (byte)'\r' or (byte)'"' or (byte)'\'';
    }

    private static bool IsUnquotedValueStart(ReadOnlySpan<byte> input, int index)
    {
        if ((uint)index >= (uint)input.Length || IsCurlyQuoteAt(input, index)) {
            return false;
        }
        byte b = input[index];
        return b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (byte)'_' or (byte)'$' or >= 0x80;
    }

    private static bool ContinuesUnquotedValue(ReadOnlySpan<byte> input, int index)
    {
        if ((uint)index >= (uint)input.Length) {
            return false;
        }
        byte b = input[index];
        if (b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r') {
            return false;
        }
        // U+00A0 is whitespace, so [1\u00A0] stays a number. A curly quote ends the value.
        if (IsNbspAt(input, index) || IsCurlyQuoteAt(input, index)) {
            return false;
        }
        // // and /* end the number. A single '/' continues it ("1/2" is text, not a comment).
        if (b == (byte)'/' && index + 1 < input.Length && input[index + 1] is (byte)'/' or (byte)'*') {
            return false;
        }
        return !IsUnquotedValueStop(b);
    }

    private static int ScanUnquotedValueLength(ReadOnlySpan<byte> input, int start, bool stopAtNextKey)
    {
        int i = start;
        bool inUrl = false;
        // Split only while the value so far is one identifier. A kept gap or any other character
        // ("done.", "the error", a URL) means later "key:" text is prose, not a missing comma.
        bool singleToken = true;
        while (i < input.Length) {
            if (!inUrl) {
                if (IsUnquotedValueStop(input[i]) || IsCurlyQuoteAt(input, i)) {
                    break;
                }

                // // and /* start a comment only at a token boundary. scheme:// enters the URL,
                // including when the scheme follows other words ("see https://...").
                if (input[i] == (byte)'/' && i + 1 < input.Length && input[i + 1] is (byte)'/' or (byte)'*') {
                    if (input[i + 1] == (byte)'/' && IsUrlSchemeAt(input, start, i)) {
                        inUrl = true;
                        singleToken = false;
                        i += 2;
                        continue;
                    }
                    break;
                }

                // One lookahead per gap. Checking every space rescans the rest of the run.
                // NBSP is two bytes; SkipKeyGap consumes the whole sequence, so the next byte is not scanned again.
                if (stopAtNextKey && IsKeyGapAt(input, i)) {
                    if (singleToken && LooksLikeNextKey(input, i)) {
                        break;
                    }
                    singleToken = false;
                    i = SkipKeyGap(input, i);
                    continue;
                }

                if (singleToken && !IsSingleTokenByte(input[i], atStart: i == start)) {
                    singleToken = false;
                }
            }
            else if (!IsUrlChar(input[i])) {
                // A space ends the URL, not the value ("see https://example.com today").
                // Reprocess it so a later "key:" can still split and other prose stays.
                // NBSP is not a URL byte; IsKeyGapAt recognises the two-byte sequence.
                if (IsKeyGapAt(input, i)) {
                    inUrl = false;
                    continue;
                }
                // Apostrophes are URL characters, so they must not use the general value stop.
                break;
            }

            i++;
        }

        while (i > start && input[i - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') {
            i--;
        }

        return i - start;
    }

    // Whitespace, then an ASCII key, then ':', then a value: the next object member, not more of this string.
    // A known scheme glued to its colon stays in the value ("mailto:user", "https://...", "file:readme").
    // "file: readme" has a space after the colon, so "file" is a key. Digits are not keys, so "12:30" stays.
    private static bool LooksLikeNextKey(ReadOnlySpan<byte> input, int index)
    {
        int j = SkipKeyGap(input, index);
        if ((uint)j >= (uint)input.Length || !IsAsciiKeyStart(input[j])) {
            return false;
        }

        int nameStart = j;
        j++;
        while ((uint)j < (uint)input.Length && IsAsciiKeyChar(input[j])) {
            j++;
        }

        ReadOnlySpan<byte> name = input.Slice(nameStart, j - nameStart);
        int nameEnd = j;
        j = SkipKeyGap(input, nameEnd);
        if ((uint)j >= (uint)input.Length || input[j] != (byte)':') {
            return false;
        }

        int afterColon = j + 1;
        if (j == nameEnd && (uint)afterColon < (uint)input.Length && UrlSchemes.IsKnown(name) && IsUrlChar(input[afterColon])) {
            return false;
        }

        j = SkipKeyGap(input, afterColon);
        return (uint)j < (uint)input.Length && IsRepairedValueStart(input, j);
    }

    private static bool IsKeyGapAt(ReadOnlySpan<byte> input, int index)
    {
        byte b = input[index];
        return b is (byte)' ' or (byte)'\t' || IsNbspAt(input, index);
    }

    private static int SkipKeyGap(ReadOnlySpan<byte> input, int index)
    {
        while ((uint)index < (uint)input.Length) {
            byte b = input[index];
            if (b is (byte)' ' or (byte)'\t') {
                index++;
                continue;
            }
            if (IsNbspAt(input, index)) {
                index += 2;
                continue;
            }
            break;
        }
        return index;
    }

    private static bool IsSingleTokenByte(byte b, bool atStart)
    {
        return atStart ? IsAsciiKeyStart(b) : IsAsciiKeyChar(b);
    }

    private static bool IsAsciiKeyStart(byte b)
    {
        return b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (byte)'_' or (byte)'$';
    }

    private static bool IsAsciiKeyChar(byte b)
    {
        return b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9')
            or (byte)'_' or (byte)'-' or (byte)'$';
    }

    private static bool IsRepairedValueStart(ReadOnlySpan<byte> input, int index)
    {
        byte b = input[index];
        if (b is (byte)'"' or (byte)'\'' or (byte)'{' or (byte)'[' or (byte)'-' or (byte)'_' or (byte)'$') {
            return true;
        }
        if (b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9')) {
            return true;
        }
        // Non-ASCII text is quoted on both engines. NBSP is a gap; curly quotes are not a value.
        return b >= 0x80 && !IsNbspAt(input, index) && !IsCurlyQuoteAt(input, index);
    }

    private static bool IsUrlSchemeAt(ReadOnlySpan<byte> text, int valueStart, int slashIndex)
    {
        if (slashIndex <= valueStart || text[slashIndex - 1] != (byte)':') {
            return false;
        }
        if ((uint)slashIndex + 1 >= (uint)text.Length || text[slashIndex + 1] != (byte)'/') {
            return false;
        }

        int schemeEnd = slashIndex - 1;
        int schemeStart = schemeEnd;
        while (schemeStart > valueStart && text[schemeStart - 1] is >= (byte)'a' and <= (byte)'z') {
            schemeStart--;
        }
        if (schemeStart == schemeEnd) {
            return false;
        }

        return UrlSchemes.IsKnown(text.Slice(schemeStart, schemeEnd - schemeStart));
    }

    // U+201C, U+201D, U+2018, U+2019. The leading byte alone is not enough: many other characters share E2.
    private static bool IsCurlyQuoteAt(ReadOnlySpan<byte> input, int index)
    {
        if ((uint)index + 2 >= (uint)input.Length || input[index] != 0xE2 || input[index + 1] != 0x80) {
            return false;
        }
        byte third = input[index + 2];
        return third is 0x9C or 0x9D or 0x98 or 0x99;
    }

    private static bool IsNbspAt(ReadOnlySpan<byte> input, int index)
    {
        return (uint)index + 1 < (uint)input.Length && input[index] == 0xC2 && input[index + 1] == 0xA0;
    }

    private static bool IsAsciiLetterOrDigit(byte b)
    {
        return b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9');
    }

    // Two raw tokens on either side of a gap need a space when joining them would form one
    // token: letters and digits ("n ull"), or number characters ("1" and ".2", "1e" and "+2").
    private static bool NeedsTokenSeparator(byte previous, byte next)
    {
        return (IsAsciiLetterOrDigit(previous) && IsAsciiLetterOrDigit(next))
            || (IsNumberFusionChar(previous) && IsNumberFusionChar(next));
    }

    private static bool IsUrlChar(byte b)
    {
        return b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9')
            or (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~' or (byte)':' or (byte)'/' or (byte)'?' or (byte)'#'
            or (byte)'@' or (byte)'!' or (byte)'$' or (byte)'&' or (byte)'\'' or (byte)'(' or (byte)')'
            or (byte)'*' or (byte)'+' or (byte)';' or (byte)'=' or (byte)'%';
    }

    private void WriteQuoted(ReadOnlySpan<byte> value)
    {
        WriteByte((byte)'"');
        for (int i = 0; i < value.Length; i++) {
            byte b = value[i];
            switch (b) {
                case (byte)'"': WriteString("\\\""); break;
                case (byte)'\\': WriteString("\\\\"); break;
                case (byte)'\b': WriteString("\\b"); break;
                case (byte)'\f': WriteString("\\f"); break;
                case (byte)'\n': WriteString("\\n"); break;
                case (byte)'\r': WriteString("\\r"); break;
                case (byte)'\t': WriteString("\\t"); break;
                default:
                    if (b < 32) {
                        WriteHexEscape(b);
                    }
                    else {
                        WriteByte(b);
                    }
                    break;
            }
        }
        WriteByte((byte)'"');
    }

    private void WriteByte(byte b)
    {
        Span<byte> span = _writer.GetSpan(1);
        span[0] = b;
        _writer.Advance(1);
        if (b is not (byte)' ' and not (byte)'\t' and not (byte)'\n' and not (byte)'\r') {
            _lastWrittenByte = b;
        }
    }

    private void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        Span<byte> span = _writer.GetSpan(bytes.Length);
        bytes.CopyTo(span);
        _writer.Advance(bytes.Length);

        for (int i = bytes.Length - 1; i >= 0; i--) {
            byte b = bytes[i];
            if (b is not (byte)' ' and not (byte)'\t' and not (byte)'\n' and not (byte)'\r') {
                _lastWrittenByte = b;
                break;
            }
        }
    }

    private void WriteString(string s)
    {
        int byteCount = Encoding.UTF8.GetByteCount(s);
        Span<byte> span = _writer.GetSpan(byteCount);
        Encoding.UTF8.GetBytes(s, span);
        _writer.Advance(byteCount);

        if (byteCount > 0) {
            _lastWrittenByte = span[byteCount - 1];
        }
    }

    private void WriteHexEscape(byte b)
    {
        Span<byte> span = _writer.GetSpan(6);
        span[0] = (byte)'\\';
        span[1] = (byte)'u';
        span[2] = (byte)'0';
        span[3] = (byte)'0';
        span[4] = GetHexDigit(b >> 4);
        span[5] = GetHexDigit(b & 0x0F);
        _writer.Advance(6);
        _lastWrittenByte = span[5];
    }

    private static byte GetHexDigit(int val)
    {
        return (byte)(val < 10 ? '0' + val : 'a' + (val - 10));
    }

    private ref struct ByteStack
    {
        private Span<byte> _buffer;
        private byte[]? _rented;
        private int _count;

        public ByteStack(Span<byte> initialBuffer)
        {
            _buffer = initialBuffer;
            _rented = null;
            _count = 0;
        }

        public readonly int Count => _count;

        public void Push(byte item)
        {
            if (_count >= _buffer.Length) {
                Grow();
            }
            _buffer[_count++] = item;
        }

        private void Grow()
        {
            int newCapacity = _buffer.Length * 2;
            byte[] rented = ArrayPool<byte>.Shared.Rent(newCapacity);
            _buffer[.._count].CopyTo(rented);
            if (_rented is not null) {
                ArrayPool<byte>.Shared.Return(_rented);
            }
            _rented = rented;
            _buffer = rented;
        }

        public byte Pop()
        {
            return _count > 0 ? _buffer[--_count] : (byte)0;
        }

        public readonly byte Peek()
        {
            return _count > 0 ? _buffer[_count - 1] : (byte)0;
        }

        public void Release()
        {
            if (_rented is not null) {
                ArrayPool<byte>.Shared.Return(_rented);
                _rented = null;
            }
        }
    }
}
