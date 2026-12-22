namespace CompilingTests.CodeAccess;

/// <summary>
/// Package source written while the compiler rewrote framework names onto the engine's wrappers (API 38 and before) binds to the
/// real types now, and still compiles and passes the access check: every call the wrappers took has an overload on the real
/// type, but for the builder wrapper's AppendLine over a span or a char array, which the real builder never had.
/// </summary>
[TestClass]
public class WrapperSourceCompatibilityTest
{
	const string Source = """
		using System;
		using System.Buffers;
		using System.Collections.Generic;
		using System.IO;
		using System.IO.Compression;
		using System.Linq;
		using System.Text;
		using System.Threading;
		using System.Threading.Tasks;

		public static class Uses
		{
			public static string Builder()
			{
				var sb = new StringBuilder( "a", 0, 1, 16 );
				sb = new StringBuilder( 4, 64 );
				sb.Append( true ).Append( (byte)1 ).Append( 'c' ).Append( 'c', 2 ).Append( new[] { 'x' } ).Append( new[] { 'x', 'y' }, 0, 1 )
					.Append( 1m ).Append( 1.0 ).Append( 1f ).Append( 1 ).Append( 1L ).Append( (object)null ).Append( "s".AsMemory() )
					.Append( "s".AsSpan() ).Append( (sbyte)1 ).Append( (short)1 ).Append( "s" ).Append( "str", 0, 1 ).Append( 1u ).Append( 1ul )
					.Append( (ushort)1 ).Append( new StringBuilder( "other" ) );
				sb.AppendLine().AppendLine( "line" );
				sb.AppendFormat( "{0}", 1 ).AppendFormat( "{0}{1}", 1, 2 ).AppendFormat( "{0}{1}{2}", 1, 2, 3 ).AppendFormat( "{0}", new object[] { 1 } );
				sb.AppendFormat( null, "{0}", 1 ).AppendFormat( null, "{0}{1}", 1, 2 ).AppendFormat( null, "{0}{1}{2}", 1, 2, 3 ).AppendFormat( null, "{0}", new object[] { 1 } );
				sb.AppendJoin( ',', new List<int> { 1 } ).AppendJoin( ",", new List<int> { 1 } ).AppendJoin( ',', 1, 2 ).AppendJoin( ',', "a", "b" )
					.AppendJoin( ",", 1, 2 ).AppendJoin( ",", "a", "b" );
				sb.Insert( 0, true ).Insert( 0, (byte)1 ).Insert( 0, 'c' ).Insert( 0, new[] { 'c' } ).Insert( 0, new[] { 'c' }, 0, 1 ).Insert( 0, 1m )
					.Insert( 0, 1.0 ).Insert( 0, 1f ).Insert( 0, 1 ).Insert( 0, 1L ).Insert( 0, (object)1 ).Insert( 0, "s".AsSpan() ).Insert( 0, (sbyte)1 )
					.Insert( 0, (short)1 ).Insert( 0, "s" ).Insert( 0, "s", 2 ).Insert( 0, 1u ).Insert( 0, 1ul ).Insert( 0, (ushort)1 );
				sb.Replace( 'a', 'b' ).Replace( 'a', 'b', 0, 1 ).Replace( "a", "b" ).Replace( "a", "b", 0, 1 ).Remove( 0, 1 );
				sb.EnsureCapacity( 64 );
				sb.Length = 4;
				sb.Capacity = 64;
				var max = sb.MaxCapacity;
				sb[0] = sb[1];
				var chars = new char[4];
				sb.CopyTo( 0, chars, 0, 1 );
				sb.CopyTo( 0, chars.AsSpan(), 1 );
				var same = sb.Equals( new StringBuilder() ) || sb.Equals( "x".AsSpan() );
				return sb.ToString() + sb.ToString( 0, 1 ) + sb.Clear().ToString() + max + same;
			}

			public static string Writer()
			{
				using var a = new StringWriter();
				using var b = new StringWriter( System.Globalization.CultureInfo.InvariantCulture );
				using var c = new StringWriter( new StringBuilder() );
				using var d = new StringWriter( new StringBuilder(), System.Globalization.CultureInfo.InvariantCulture );
				d.Write( 'c' );
				d.Write( "s".AsSpan() );
				d.WriteLine( "s".AsSpan() );
				StringBuilder inner = d.GetStringBuilder();
				return inner.ToString() + d;
			}

			public static void Readers( Stream stream )
			{
				using var r1 = new StreamReader( stream );
				using var r2 = new StreamReader( stream, true );
				using var r3 = new StreamReader( stream, Encoding.UTF8 );
				using var r4 = new StreamReader( stream, Encoding.UTF8, true );
				using var r5 = new StreamReader( stream, Encoding.UTF8, true, 1024 );
				using var r6 = new StreamReader( stream, leaveOpen: true );
				var end = r1.EndOfStream;
				using var b1 = new BinaryReader( stream );
				using var b2 = new BinaryReader( stream, Encoding.UTF8 );
				using var b3 = new BinaryReader( stream, Encoding.UTF8, true );
				Decoder decoder = Encoding.UTF8.GetDecoder();
				Encoder encoder = Encoding.UTF8.GetEncoder();
			}

			public static async Task Compression( Stream stream )
			{
				using var d1 = new DeflateStream( stream, CompressionMode.Compress );
				using var d2 = new DeflateStream( stream, CompressionMode.Compress, true );
				using var d3 = new DeflateStream( stream, CompressionLevel.Fastest );
				using var d4 = new DeflateStream( stream, CompressionLevel.Fastest, true );
				using var g1 = new GZipStream( stream, CompressionMode.Compress );
				using var g2 = new GZipStream( stream, CompressionMode.Compress, true );
				using var g3 = new GZipStream( stream, CompressionLevel.Fastest );
				using var g4 = new GZipStream( stream, CompressionLevel.Fastest, true );
				using var z1 = new ZipArchive( stream );
				using var z2 = new ZipArchive( stream, ZipArchiveMode.Read );
				using var z3 = new ZipArchive( stream, ZipArchiveMode.Read, true );
				using var z4 = new ZipArchive( stream, ZipArchiveMode.Read, true, Encoding.UTF8 );
				var entry = z1.GetEntry( "a" );
				using var o1 = entry.Open();
				using var o2 = await entry.OpenAsync();
			}

			public static int Collections( int[] a, int[] b, object[] c )
			{
				var pool = ArrayPool<int>.Shared;
				var rented = pool.Rent( 4 );
				pool.Return( rented );
				return a.Concat( b ).Count() + a.SelectMany( x => b ).Count() + c.OfType<string>().Count();
			}
		}

		public class OwnStream : Stream
		{
			public override bool CanRead => true;
			public override bool CanSeek => false;
			public override bool CanWrite => true;
			public override long Length => 0;
			public override long Position { get => 0; set { } }
			public override void Flush() { }
			public override int Read( byte[] buffer, int offset, int count ) => 0;
			public override int Read( Span<byte> buffer ) => base.Read( buffer );
			public override long Seek( long offset, SeekOrigin origin ) => 0;
			public override void SetLength( long value ) { }
			public override void Write( byte[] buffer, int offset, int count ) { }
			public override void Write( ReadOnlySpan<byte> buffer ) => base.Write( buffer );
			public override Task<int> ReadAsync( byte[] buffer, int offset, int count, CancellationToken cancellationToken ) => base.ReadAsync( buffer, offset, count, cancellationToken );
			public override ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken cancellationToken = default ) => base.ReadAsync( buffer, cancellationToken );
			public override Task WriteAsync( byte[] buffer, int offset, int count, CancellationToken cancellationToken ) => base.WriteAsync( buffer, offset, count, cancellationToken );
			public override ValueTask WriteAsync( ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default ) => base.WriteAsync( buffer, cancellationToken );
			public override void CopyTo( Stream destination, int bufferSize ) => base.CopyTo( destination, bufferSize );
		}

		public class OwnReader : StreamReader
		{
			public OwnReader( Stream stream ) : base( stream ) { }
			public override string ReadLine() => base.ReadLine();
		}
		""";

	[TestMethod]
	public void SourceWrittenAgainstTheWrappers_StillCompilesAndPasses()
	{
		var result = CodeAccessGate.Verify( Source );
		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.AreEqual( 0, result.Denied.Count, result.ToString() );
	}
}
