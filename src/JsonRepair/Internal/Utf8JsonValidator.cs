using System;
using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace JsonRepair.Internal;

/// <summary>
/// Lightweight JSON validation without building a DOM.
/// Enforces well-formedness and a single root value.
/// </summary>
internal static class Utf8JsonValidator
{
    /// <summary>
    /// Validates <paramref name="json"/>, reporting why it is invalid in <paramref name="error"/>
    /// so the UTF-8 engine can explain a failure as precisely as the string engine does.
    /// </summary>
    public static bool IsValid(ReadOnlySpan<byte> json, out string? error)
    {
        try {
            Validate(json);
            error = null;
            return true;
        }
        catch (JsonException ex) {
            error = JsonErrorMessage.WithoutPosition(ex);
            return false;
        }
    }

    /// <summary>
    /// Validates repaired UTF-16 text. A lone surrogate throws <see cref="ArgumentException"/> with the
    /// same message JsonDocument.Parse(string) uses, so the string engine's contract stays put.
    /// </summary>
    public static void Validate(ReadOnlySpan<char> json)
    {
        if (json.IsEmpty) {
            throw new JsonException("the repaired output is empty.");
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(json.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try {
            OperationStatus status = Utf8.FromUtf16(json, rented, out _, out int written, replaceInvalidSequences: false);
            if (status != OperationStatus.Done) {
                throw new ArgumentException("Cannot transcode invalid UTF-16 string to UTF-8 JSON text.");
            }
            Validate(rented.AsSpan(0, written));
        }
        finally {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static void Validate(ReadOnlySpan<byte> json)
    {
        if (json.IsEmpty) {
            throw new JsonException("the repaired output is empty.");
        }

        // MaxDepth int.MaxValue, not 0: JsonReaderOptions treats 0 as the 64-level default. The repair
        // engine supports arbitrary depth (growable stack), so the validator must not be stricter than it.
        var reader = new Utf8JsonReader(json, isFinalBlock: true, new JsonReaderState(new JsonReaderOptions { MaxDepth = int.MaxValue }));
        int depth = 0;
        bool rootCompleted = false;
        while (reader.Read()) {
            if (rootCompleted) {
                throw new JsonException("trailing content after the root value.");
            }
            switch (reader.TokenType) {
                case JsonTokenType.StartObject:
                case JsonTokenType.StartArray:
                    depth++;
                    break;
                case JsonTokenType.EndObject:
                case JsonTokenType.EndArray:
                    depth--;
                    if (depth == 0) {
                        rootCompleted = true;
                    }
                    break;
                default:
                    if (depth == 0) {
                        rootCompleted = true; // primitive root value
                    }
                    break;
            }
        }

        if (depth != 0 || !rootCompleted) {
            throw new JsonException("the root value is incomplete.");
        }
    }
}
