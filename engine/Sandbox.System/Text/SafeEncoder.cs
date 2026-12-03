using System;
using System.Text;

namespace Sandbox.Internal;

// Encoders addon code asks an Encoding for. Calls racing on one encoder share its fallback buffer, whose end pointer
// bounds a surrogate lookahead another call can move, so every call holds a lock.
public sealed class SafeEncoder : Encoder
{
	private readonly Encoder _inner;
	internal readonly object Gate = new();

	internal SafeEncoder( Encoder inner )
	{
		_inner = inner;
		if ( inner.Fallback is { } fallback )
			Fallback = fallback;
	}

	public override void Reset() { lock ( Gate ) _inner.Reset(); }

	public override int GetByteCount( char[] chars, int index, int count, bool flush ) { lock ( Gate ) return _inner.GetByteCount( chars, index, count, flush ); }
	public override unsafe int GetByteCount( char* chars, int count, bool flush ) { lock ( Gate ) return _inner.GetByteCount( chars, count, flush ); }
	public override int GetByteCount( ReadOnlySpan<char> chars, bool flush ) { lock ( Gate ) return _inner.GetByteCount( chars, flush ); }

	public override int GetBytes( char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex, bool flush ) { lock ( Gate ) return _inner.GetBytes( chars, charIndex, charCount, bytes, byteIndex, flush ); }
	public override unsafe int GetBytes( char* chars, int charCount, byte* bytes, int byteCount, bool flush ) { lock ( Gate ) return _inner.GetBytes( chars, charCount, bytes, byteCount, flush ); }
	public override int GetBytes( ReadOnlySpan<char> chars, Span<byte> bytes, bool flush ) { lock ( Gate ) return _inner.GetBytes( chars, bytes, flush ); }

	public override void Convert( char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex, int byteCount, bool flush, out int charsUsed, out int bytesUsed, out bool completed )
	{
		lock ( Gate ) _inner.Convert( chars, charIndex, charCount, bytes, byteIndex, byteCount, flush, out charsUsed, out bytesUsed, out completed );
	}

	public override unsafe void Convert( char* chars, int charCount, byte* bytes, int byteCount, bool flush, out int charsUsed, out int bytesUsed, out bool completed )
	{
		lock ( Gate ) _inner.Convert( chars, charCount, bytes, byteCount, flush, out charsUsed, out bytesUsed, out completed );
	}

	public override void Convert( ReadOnlySpan<char> chars, Span<byte> bytes, bool flush, out int charsUsed, out int bytesUsed, out bool completed )
	{
		lock ( Gate ) _inner.Convert( chars, bytes, flush, out charsUsed, out bytesUsed, out completed );
	}
}
