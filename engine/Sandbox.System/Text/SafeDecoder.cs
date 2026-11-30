using System;
using System.Text;

namespace Sandbox.Internal;

// Decoders addon code asks an Encoding for. Calls racing on one decoder share its fallback buffer, whose end pointer
// another call can move while the first writes, so every call holds a lock.
public sealed class SafeDecoder : Decoder
{
	private readonly Decoder _inner;
	internal readonly object Gate = new();

	internal SafeDecoder( Decoder inner )
	{
		_inner = inner;
		if ( inner.Fallback is { } fallback )
			Fallback = fallback;
	}

	public override void Reset() { lock ( Gate ) _inner.Reset(); }

	public override int GetCharCount( byte[] bytes, int index, int count ) { lock ( Gate ) return _inner.GetCharCount( bytes, index, count ); }
	public override int GetCharCount( byte[] bytes, int index, int count, bool flush ) { lock ( Gate ) return _inner.GetCharCount( bytes, index, count, flush ); }
	public override unsafe int GetCharCount( byte* bytes, int count, bool flush ) { lock ( Gate ) return _inner.GetCharCount( bytes, count, flush ); }
	public override int GetCharCount( ReadOnlySpan<byte> bytes, bool flush ) { lock ( Gate ) return _inner.GetCharCount( bytes, flush ); }

	public override int GetChars( byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex ) { lock ( Gate ) return _inner.GetChars( bytes, byteIndex, byteCount, chars, charIndex ); }
	public override int GetChars( byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex, bool flush ) { lock ( Gate ) return _inner.GetChars( bytes, byteIndex, byteCount, chars, charIndex, flush ); }
	public override unsafe int GetChars( byte* bytes, int byteCount, char* chars, int charCount, bool flush ) { lock ( Gate ) return _inner.GetChars( bytes, byteCount, chars, charCount, flush ); }
	public override int GetChars( ReadOnlySpan<byte> bytes, Span<char> chars, bool flush ) { lock ( Gate ) return _inner.GetChars( bytes, chars, flush ); }

	public override void Convert( byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex, int charCount, bool flush, out int bytesUsed, out int charsUsed, out bool completed )
	{
		lock ( Gate ) _inner.Convert( bytes, byteIndex, byteCount, chars, charIndex, charCount, flush, out bytesUsed, out charsUsed, out completed );
	}

	public override unsafe void Convert( byte* bytes, int byteCount, char* chars, int charCount, bool flush, out int bytesUsed, out int charsUsed, out bool completed )
	{
		lock ( Gate ) _inner.Convert( bytes, byteCount, chars, charCount, flush, out bytesUsed, out charsUsed, out completed );
	}

	public override void Convert( ReadOnlySpan<byte> bytes, Span<char> chars, bool flush, out int bytesUsed, out int charsUsed, out bool completed )
	{
		lock ( Gate ) _inner.Convert( bytes, chars, flush, out bytesUsed, out charsUsed, out completed );
	}
}
