using System;
using System.Buffers;

namespace JsonRepair.Internal;

/// <summary>
/// Contiguous char buffer rented from <see cref="ArrayPool{T}.Shared"/>.
/// The string engine used to build its output in a <see cref="System.Text.StringBuilder"/>.
/// That builder allocates its chunk array, allocates again when the chunk is too small, and
/// <c>ToString</c> allocates the result without taking the chunk. Renting one array and copying
/// out a single string leaves the result string as the allocation once the pool is warm.
/// The first rent on a thread, and a later pool miss, allocates the scratch array too.
/// </summary>
internal ref struct PooledCharBuffer
{
    private char[]? _rented;
    private Span<char> _chars;
    private int _length;

    public PooledCharBuffer(int capacity)
    {
        _rented = ArrayPool<char>.Shared.Rent(Math.Max(capacity, 64));
        _chars = _rented;
        _length = 0;
    }

    public int Length
    {
        get => _length;
        set {
            if ((uint)value > (uint)_length) {
                throw new ArgumentOutOfRangeException(nameof(value));
            }
            _length = value;
        }
    }

    public readonly ReadOnlySpan<char> WrittenSpan => _chars[.._length];

    public readonly char this[int index] => _chars[index];

    public readonly char this[Index index] => _chars[index.GetOffset(_length)];

    public void Append(char value)
    {
        if (_length >= _chars.Length) {
            Grow(1);
        }
        _chars[_length++] = value;
    }

    public void Append(string? value)
    {
        if (string.IsNullOrEmpty(value)) {
            return;
        }
        Append(value.AsSpan());
    }

    public void Append(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) {
            return;
        }
        if (_length + value.Length > _chars.Length) {
            Grow(value.Length);
        }
        value.CopyTo(_chars[_length..]);
        _length += value.Length;
    }

    /// <summary>Writes <c>\uXXXX</c> without allocating the escape string.</summary>
    public void AppendUnicodeEscape(char value)
    {
        int code = value;
        Append('\\');
        Append('u');
        Append(Hex(code >> 12));
        Append(Hex((code >> 8) & 0xF));
        Append(Hex((code >> 4) & 0xF));
        Append(Hex(code & 0xF));
    }

    public void Release()
    {
        if (_rented is null) {
            return;
        }
        ArrayPool<char>.Shared.Return(_rented);
        _rented = null;
        _chars = default;
        _length = 0;
    }

    private void Grow(int additional)
    {
        int newCapacity = Math.Max(_chars.Length * 2, _length + additional);
        char[] rented = ArrayPool<char>.Shared.Rent(newCapacity);
        _chars[.._length].CopyTo(rented);
        if (_rented is not null) {
            ArrayPool<char>.Shared.Return(_rented);
        }
        _rented = rented;
        _chars = rented;
    }

    private static char Hex(int value)
    {
        return (char)(value < 10 ? '0' + value : 'a' + (value - 10));
    }
}
