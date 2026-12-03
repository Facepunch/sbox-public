using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Sandbox.Internal;

namespace SystemTests;

[TestClass]
public class SafeStreamTest
{
	class Recording : SafeStream
	{
		public readonly MemoryStream Data = new();
		public readonly List<byte[]> Seen = [];

		public Recording( params byte[] data )
		{
			Data.Write( data );
			Data.Position = 0;
		}

		public override bool CanRead => true;
		public override bool CanSeek => true;
		public override bool CanWrite => true;
		public override long Length => Data.Length;
		public override long Position { get => Data.Position; set => Data.Position = value; }
		public override void Flush() { }
		public override long Seek( long offset, SeekOrigin origin ) => Data.Seek( offset, origin );
		public override void SetLength( long value ) => Data.SetLength( value );

		public override int Read( byte[] buffer, int offset, int count )
		{
			Seen.Add( buffer );
			return Data.Read( buffer, offset, count );
		}

		public override void Write( byte[] buffer, int offset, int count )
		{
			Seen.Add( buffer );
			Data.Write( buffer, offset, count );
		}
	}

	class Lying : Recording
	{
		public override int Read( byte[] buffer, int offset, int count ) => count + 1;
	}

	class AsyncOnly : Recording
	{
		public override ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken cancellationToken = default )
		{
			buffer.Span.Fill( 9 );
			return new( buffer.Length );
		}

		public override ValueTask WriteAsync( ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default )
		{
			Data.Write( buffer.Span );
			return default;
		}
	}

	[TestMethod]
	public async Task StreamSlots_NeverPassTheCallersArray()
	{
		using var stream = new Recording( 1, 2, 3, 4 );
		Stream slots = stream;
		var mine = new byte[4];

		Assert.AreEqual( 4, slots.Read( mine, 0, 4 ) );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4 }, mine );

		slots.Position = 2;
		Assert.AreEqual( 2, slots.Read( mine.AsSpan() ) );
		CollectionAssert.AreEqual( new byte[] { 3, 4, 3, 4 }, mine );

		slots.Position = 0;
		Assert.AreEqual( 2, await slots.ReadAsync( mine, 2, 2 ) );
		CollectionAssert.AreEqual( new byte[] { 3, 4, 1, 2 }, mine );

		slots.Position = 3;
		Assert.AreEqual( 1, await slots.ReadAsync( mine.AsMemory() ) );
		CollectionAssert.AreEqual( new byte[] { 4, 4, 1, 2 }, mine );

		stream.Data.SetLength( 0 );
		slots.Write( mine, 0, 1 );
		slots.Write( mine.AsSpan( 2 ) );
		await slots.WriteAsync( mine, 1, 1 );
		await slots.WriteAsync( mine.AsMemory( 3 ) );
		CollectionAssert.AreEqual( new byte[] { 4, 1, 2, 4, 2 }, stream.Data.ToArray() );

		Assert.AreEqual( 8, stream.Seen.Count );
		Assert.IsFalse( stream.Seen.Contains( mine ) );
	}

	// A gen2 collection under memory pressure empties the pool's thread slots, so it gets a few tries
	[TestMethod]
	public void StreamSlots_PassGamePoolArrays() => Assert.IsTrue( Enumerable.Range( 0, 5 ).Any( _ => SeesOnlyGamePoolArrays() ) );

	static bool SeesOnlyGamePoolArrays()
	{
		using var stream = new Recording( 1, 2, 3, 4 );
		Stream slots = stream;

		Assert.AreEqual( 4, slots.Read( new byte[4], 0, 4 ) );
		slots.Write( new byte[300] );
		Assert.AreEqual( 2, stream.Seen.Count );

		return stream.Seen.TrueForAll( seen =>
		{
			var rented = PublicArrayPool<byte>.Shared.Rent( seen.Length );
			PublicArrayPool<byte>.Shared.Return( rented );
			return rented == seen;
		} );
	}

	[TestMethod]
	public async Task OwnCalls_BindToTheNewSlots()
	{
		using var stream = new Recording( 1, 2, 3, 4 );
		var mine = new byte[4];

		Assert.AreEqual( 1, stream.Read( mine, 0, 1 ) );
		stream.Write( mine, 0, 1 );
		await stream.ReadAsync( mine, 0, 1, default );
		await stream.ReadAsync( mine.AsMemory() );
		await stream.WriteAsync( mine, 0, 1, default );
		await stream.WriteAsync( mine.AsMemory() );

		Assert.AreEqual( 6, stream.Seen.Count );
		Assert.IsTrue( stream.Seen.TrueForAll( x => x == mine ) );
	}

	[TestMethod]
	public async Task CopyTo_GoesThroughTheSlots()
	{
		using var stream = new Recording( 1, 2, 3, 4 );
		Stream slots = stream;

		var copied = new MemoryStream();
		slots.CopyTo( copied );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4 }, copied.ToArray() );

		slots.Position = 1;
		await slots.CopyToAsync( copied );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4, 2, 3, 4 }, copied.ToArray() );

		using var written = new Recording();
		new MemoryStream( [5, 6, 7] ).CopyTo( written );
		CollectionAssert.AreEqual( new byte[] { 5, 6, 7 }, written.Data.ToArray() );
	}

	[TestMethod]
	public async Task AsyncOverrides_AreCalledThroughTheSlots()
	{
		using var stream = new AsyncOnly();
		Stream slots = stream;
		var mine = new byte[3];

		Assert.AreEqual( 3, await slots.ReadAsync( mine, 0, 3 ) );
		CollectionAssert.AreEqual( new byte[] { 9, 9, 9 }, mine );

		await slots.WriteAsync( mine.AsMemory( 1 ) );
		CollectionAssert.AreEqual( new byte[] { 9, 9 }, stream.Data.ToArray() );
		Assert.AreEqual( 0, stream.Seen.Count );
	}

	class SpanReader : Recording
	{
		public int SpanReads;

		public SpanReader( params byte[] data ) : base( data ) { }

		public override int Read( Span<byte> buffer )
		{
			SpanReads++;
			return Data.Read( buffer );
		}
	}

	class Overlapping : Recording
	{
		int active;
		public int MostActive;

		public override int Read( byte[] buffer, int offset, int count )
		{
			MostActive = Math.Max( MostActive, Interlocked.Increment( ref active ) );
			Thread.Sleep( 20 );
			Interlocked.Decrement( ref active );
			return 0;
		}
	}

	[TestMethod]
	public void SpanOverride_IsCalledThroughStream()
	{
		using var reader = new SpanReader( 1, 2, 3 );
		Stream stream = reader;
		var mine = new byte[3];

		Assert.AreEqual( 3, stream.Read( mine, 0, 3 ) );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3 }, mine );
		Assert.AreEqual( 1, reader.SpanReads );
		Assert.AreEqual( 0, reader.Seen.Count );
	}

	[TestMethod]
	public async Task DefaultAsyncCalls_RunOneAtATime()
	{
		using var stream = new Overlapping();

		await Task.WhenAll( Enumerable.Range( 0, 4 ).Select( _ => stream.ReadAsync( new byte[4], 0, 4, default ) ) );

		Assert.AreEqual( 1, stream.MostActive );
	}

	[TestMethod]
	public void ReadReportingMoreThanAsked_Throws()
	{
		using Stream slots = new Lying();
		var mine = new byte[4];

		Assert.ThrowsException<ArgumentException>( () => slots.Read( mine, 0, 4 ) );
		Assert.ThrowsException<ArgumentException>( () => slots.Read( mine.AsSpan() ) );
		CollectionAssert.AreEqual( new byte[4], mine );
	}
}
