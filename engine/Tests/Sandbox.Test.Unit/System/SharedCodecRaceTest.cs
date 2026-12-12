using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace SystemTests;

// Calls racing on one Decoder or Encoder share its fallback buffer. A call that falls back with its destination
// full has to stop at the end of that destination, and an encoder looking for a low surrogate has to stay within its
// own input, whatever a racing call on the same codec set up meanwhile. Packages get the real codecs and readers,
// so the runtime has to hold that without a lock.
//
// Every racing call works inside one array, and the racing calls' ends lie inside it too, so on a runtime that
// overruns, the stray chars land in the array where the test sees them rather than in the heap.
[TestClass]
public class SharedCodecRaceTest
{
	// The overrun shows within a few hundred calls on an unfixed runtime; the bound only limits a passing run
	const int Calls = 5_000;
	static readonly TimeSpan Bound = TimeSpan.FromSeconds( 10 );
	const char Sentinel = '#';

	// What one victim call did: what it's there for (a conversion, or the fallback it's meant to reach), reached outside its
	// span, or neither, which a race allows but which shows nothing
	enum Outcome { Converted, Escaped, Failed }

	// Of the calls, at least this many must have converted, and each racing thread made this many calls that ran,
	// or the race showed nothing
	const int MinimumConverted = 100;
	const int MinimumNoise = 10;

	// Calls victim until it reports an escape, or has made its calls with every racing thread running, while each of noise
	// runs in a loop on its own thread
	static void AssertNoEscape( string what, int calls, Func<Outcome> victim, params Action[] noise )
	{
		var stop = 0;
		var threads = new Thread[noise.Length];
		var returned = new int[noise.Length];
		for ( int i = 0; i < noise.Length; i++ )
		{
			var work = noise[i];
			var index = i;
			threads[i] = new Thread( () =>
			{
				while ( Volatile.Read( ref stop ) == 0 )
				{
					// A conversion that ran out of room throws ArgumentException: it ran as far as the fallback, which is the race.
					// Under a race a call may throw something else too, which is allowed but doesn't count.
					try { work(); returned[index]++; }
					catch ( ArgumentException ) { returned[index]++; }
					catch ( Exception ) { }
				}
			} )
			{ IsBackground = true };
			threads[i].Start();
		}

		// A racing thread can take longer to start than all of the victim's calls do, so those go on until each has raced them
		bool Raced()
		{
			for ( int i = 0; i < returned.Length; i++ )
				if ( Volatile.Read( ref returned[i] ) < MinimumNoise ) return false;

			return true;
		}

		var escapedAt = -1;
		var converted = 0;
		var made = 0;
		var timer = Stopwatch.StartNew();
		try
		{
			for ( int call = 0; (call < calls || !Raced()) && timer.Elapsed < Bound; call++, made++ )
			{
				Outcome outcome;
				try { outcome = victim(); }
				catch ( Exception ) { outcome = Outcome.Failed; }

				if ( outcome == Outcome.Converted ) converted++;
				if ( outcome == Outcome.Escaped )
				{
					escapedAt = call;
					break;
				}
			}
		}
		finally
		{
			Volatile.Write( ref stop, 1 );
			foreach ( var thread in threads ) thread.Join();
		}

		Assert.AreEqual( -1, escapedAt, $"{what}: call {escapedAt} reached outside the span it was given" );
		Assert.IsTrue( converted >= MinimumConverted, $"{what}: only {converted} of {made} calls converted, so the race showed nothing" );
		for ( int i = 0; i < returned.Length; i++ )
			Assert.IsTrue( returned[i] >= MinimumNoise, $"{what}: racing thread {i} made only {returned[i]} calls that ran" );
	}

	// Decodes a char and then an invalid sequence into a one char span, so the fallback finds the span full.
	// Convert stops there instead of throwing. The others decode further along the same array, and their fallback
	// buffer setup must not lend the victim their end.
	static void AssertDecoderStaysInItsSpan( string what, Decoder decoder, byte[] victimBytes, byte[] noiseBytes, Action<Decoder> meddle = null )
	{
		var chars = new char[64];

		Outcome Victim()
		{
			chars[1] = Sentinel;
			var written = 0;
			var converted = false;
			try
			{
				decoder.Convert( victimBytes, chars.AsSpan( 0, 1 ), flush: false, out _, out written, out _ );
				converted = true;
			}
			catch ( Exception ) { } // a racing GetChars can make it throw, the sentinel still shows an overrun

			if ( written > 1 || chars[1] != Sentinel ) return Outcome.Escaped;
			return converted ? Outcome.Converted : Outcome.Failed;
		}

		void Noise() => decoder.GetChars( noiseBytes, chars.AsSpan( 32, 32 ), flush: false );

		if ( meddle is null )
			AssertNoEscape( what, Calls, Victim, Noise, Noise );
		else
			AssertNoEscape( what, Calls, Victim, Noise, Noise, () => meddle( decoder ) );
	}

	[TestMethod]
	public void Utf16DecoderFallbackStaysInItsSpan() => AssertDecoderStaysInItsSpan( "UTF-16 decoder", Encoding.Unicode.GetDecoder(),
		victimBytes: [(byte)'a', 0, 0x00, 0xDC], // 'a', then a lone low surrogate
		noiseBytes: [0x00, 0xDC] );

	[TestMethod]
	public void Utf32DecoderFallbackStaysInItsSpan() => AssertDecoderStaysInItsSpan( "UTF-32 decoder", Encoding.UTF32.GetDecoder(),
		victimBytes: [(byte)'a', 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF], // 'a', then an invalid code point
		noiseBytes: [(byte)'b', 0, 0, 0] );

	// Packages can reach the fallback buffer and swap the fallback, all of it racing the conversions.
	// A swap gives the decoder a new buffer, so only one meddling call in 64 swaps, or the calls would rarely share one.
	[TestMethod]
	public void DecoderFallbackStaysInItsSpanWhileItsBufferIsMeddledWith()
	{
		var meddled = 0;
		AssertDecoderStaysInItsSpan( "UTF-16 decoder, meddled", Encoding.Unicode.GetDecoder(),
			victimBytes: [(byte)'a', 0, 0x00, 0xDC],
			noiseBytes: [0x00, 0xDC],
			meddle: decoder =>
			{
				var buffer = decoder.FallbackBuffer;
				buffer.Fallback( [0xDC], 0 );
				buffer.GetNextChar();
				buffer.MovePrevious();
				buffer.Reset();
				if ( ++meddled % 64 == 0 )
				{
					decoder.Fallback = new DecoderReplacementFallback( "??" );
					decoder.Fallback = DecoderFallback.ReplacementFallback;
					decoder.Reset();
				}
			} );
	}

	static Encoder ThrowingEncoder( string name ) => Encoding.GetEncoding( name, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback ).GetEncoder();

	// The victim's input is a lone high surrogate, and the array has a low surrogate right after it. Flushing falls back
	// the high surrogate alone; the exception fallback says when the low surrogate past the input was read and fallen back with it.
	// The others convert the whole array, a valid pair, which never falls back.
	static void AssertEncoderStaysInItsInput( string what, Encoder encoder )
	{
		var chars = new[] { '\uD800', '\uDC00' };
		var bytes = new byte[64];

		// Alone it always reaches the exception fallback
		Outcome Victim()
		{
			try { encoder.Convert( chars.AsSpan( 0, 1 ), bytes.AsSpan( 0, 16 ), flush: true, out _, out _, out _ ); }
			catch ( EncoderFallbackException e ) { return e.IsUnknownSurrogate() ? Outcome.Escaped : Outcome.Converted; }
			return Outcome.Failed;
		}

		void Noise() => encoder.Convert( chars, bytes.AsSpan( 32, 16 ), flush: true, out _, out _, out _ );

		AssertNoEscape( what, Calls, Victim, Noise, Noise );
	}

	[TestMethod]
	public void Utf16EncoderLookAheadStaysInItsInput() => AssertEncoderStaysInItsInput( "UTF-16 encoder", ThrowingEncoder( "utf-16" ) );

	[TestMethod]
	public void Utf32EncoderLookAheadStaysInItsInput() => AssertEncoderStaysInItsInput( "UTF-32 encoder", ThrowingEncoder( "utf-32" ) );

	// Alone, an encoder never holds both a leftover high surrogate and unwritten fallback chars, and steps back over the
	// char it just read before falling back the high surrogate. Racing calls leave it both, so the char it steps back
	// over came from the fallback and the step lands before the input. The 'Q' before the victim's input is what it reads there.
	static void AssertEncoderStaysAfterItsInputStart( string what, string name )
	{
		var encoder = Encoding.GetEncoding( name, new EncoderReplacementFallback( "????????" ), DecoderFallback.ReplacementFallback ).GetEncoder();
		var chars = new[] { 'Q', 'a', '\uD800', '\uDC00' };
		var bytes = new byte[256];
		var q = Encoding.GetEncoding( name ).GetBytes( "Q" );

		Outcome Victim()
		{
			bytes.AsSpan( 0, 64 ).Clear();
			encoder.Convert( chars.AsSpan( 1, 1 ), bytes.AsSpan( 0, 64 ), flush: true, out _, out var written, out _ );
			for ( int i = 0; i + q.Length <= written; i += q.Length )
			{
				if ( bytes.AsSpan( i, q.Length ).SequenceEqual( q ) )
					return Outcome.Escaped;
			}

			return Outcome.Converted;
		}

		// Two others have to line up for it, so it takes more calls to show; they're cheap
		AssertNoEscape( what, Calls * 4, Victim,
			() => encoder.Convert( chars.AsSpan( 2, 1 ), bytes.AsSpan( 64, 32 ), flush: false, out _, out _, out _ ), // leaves a high surrogate
			() => encoder.Convert( chars.AsSpan( 3, 1 ), bytes.AsSpan( 128, 4 ), flush: true, out _, out _, out _ ) ); // leaves fallback chars it had no room for
	}

	[TestMethod]
	public void Utf16EncoderStepBackStaysInItsInput() => AssertEncoderStaysAfterItsInputStart( "UTF-16 encoder stepping back", "utf-16" );

	[TestMethod]
	public void Utf32EncoderStepBackStaysInItsInput() => AssertEncoderStaysAfterItsInputStart( "UTF-32 encoder stepping back", "utf-32" );

	// An endless run of 0xDC: lone low surrogates in UTF-16 whichever byte a read starts on
	sealed class LoneSurrogates : Stream
	{
		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
		public override int Read( byte[] buffer, int offset, int count ) => Read( buffer.AsSpan( offset, count ) );
		public override int Read( Span<byte> buffer ) { buffer.Fill( 0xDC ); return buffer.Length; }
		public override void Flush() { }
		public override long Seek( long offset, SeekOrigin origin ) => throw new NotSupportedException();
		public override void SetLength( long value ) => throw new NotSupportedException();
		public override void Write( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
	}

	// A BinaryReader reads two bytes for one UTF-16 char. With a two char replacement the fallback finds a one char
	// destination full, while reads racing on the same reader set up its decoder's fallback buffer for theirs.
	[TestMethod]
	public void BinaryReaderCharReadsStayInTheirBuffer()
	{
		var encoding = Encoding.GetEncoding( "utf-16", EncoderFallback.ReplacementFallback, new DecoderReplacementFallback( "XY" ) );
		using var reader = new BinaryReader( new LoneSurrogates(), encoding );
		var chars = new char[64];

		// The reads around the decoder leave a smaller window, so this one takes more calls to show
		AssertNoEscape( "BinaryReader.Read(char[], int, int)", Calls * 4, () =>
		{
			chars[1] = Sentinel;
			var read = 0;

			// Alone it reaches the fallback, which throws for want of room (UnracedCallsBehave)
			var converted = false;
			try { read = reader.Read( chars, 0, 1 ); converted = true; }
			catch ( ArgumentException ) { converted = true; }
			catch ( Exception ) { } // the reader throws after an overrun too, the sentinel still shows it

			if ( read > 1 || chars[1] != Sentinel ) return Outcome.Escaped;
			return converted ? Outcome.Converted : Outcome.Failed;
		},
		() => reader.Read( chars, 32, 16 ),
		() => reader.Read( chars, 32, 16 ) );
	}

	// What the racing tests rely on: alone, each call stays put
	[TestMethod]
	public void UnracedCallsBehave()
	{
		var chars = new char[2];
		chars[1] = Sentinel;
		Encoding.Unicode.GetDecoder().Convert( [(byte)'a', 0, 0x00, 0xDC], chars.AsSpan( 0, 1 ), flush: false, out var bytesUsed, out var charsUsed, out var completed );
		Assert.AreEqual( 2, bytesUsed );
		Assert.AreEqual( 1, charsUsed );
		Assert.IsFalse( completed );
		Assert.AreEqual( Sentinel, chars[1] );
		Assert.ThrowsException<ArgumentException>( () => Encoding.UTF32.GetDecoder().GetChars( [(byte)'a', 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF], chars.AsSpan( 0, 1 ), flush: false ) );
		Assert.AreEqual( Sentinel, chars[1] );

		var lone = Assert.ThrowsException<EncoderFallbackException>( () => ThrowingEncoder( "utf-32" ).Convert( new[] { '\uD800', '\uDC00' }.AsSpan( 0, 1 ), new byte[16], flush: true, out _, out _, out _ ) );
		Assert.IsFalse( lone.IsUnknownSurrogate() );
		Assert.AreEqual( '\uD800', lone.CharUnknown );

		var encoding = Encoding.GetEncoding( "utf-16", EncoderFallback.ReplacementFallback, new DecoderReplacementFallback( "XY" ) );
		using var reader = new BinaryReader( new LoneSurrogates(), encoding );
		var read = new char[2];
		read[1] = Sentinel;
		Assert.ThrowsException<ArgumentException>( () => reader.Read( read, 0, 1 ) );
		Assert.AreEqual( Sentinel, read[1] );
	}
}
