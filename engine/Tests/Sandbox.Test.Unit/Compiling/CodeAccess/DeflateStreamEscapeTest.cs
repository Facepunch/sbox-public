using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// A package's DeflateStream must never leave zlib or its base stream working in an array after the array goes back to
// ArrayPool<byte>.Shared, where trusted code rents it next. The probe is loaded the way the engine loads a package, so
// the runtime bridges its Stream and every buffer the Gate sees is the bridge's copy: the bridge itself copies the Gate's
// bytes into DeflateStream's buffer once the held read returns. Each case is deterministic on a runtime with the hole:
// the package holds the race open or makes the framework throw, then trusted code rents on the thread the array went
// back on and writes a marker.
[TestClass]
[DoNotParallelize]
public class DeflateStreamEscapeTest
{
	const string Source = """
		using System;
		using System.IO;
		using System.IO.Compression;
		using System.Threading;
		using System.Threading.Tasks;

		// Holds a read until the test lets it go, then fills what it was given
		public class Gate : Stream
		{
			public readonly SemaphoreSlim Entered = new( 0 );
			public readonly SemaphoreSlim Release = new( 0 );

			public override bool CanRead => true;
			public override bool CanSeek => false;
			public override bool CanWrite => false;
			public override long Length => 0;
			public override long Position { get => 0; set { } }
			public override void Flush() { }
			public override long Seek( long offset, SeekOrigin origin ) => 0;
			public override void SetLength( long value ) { }
			public override void Write( byte[] buffer, int offset, int count ) { }

			public override int Read( byte[] buffer, int offset, int count )
			{
				Entered.Release();
				Release.Wait();
				for ( var i = 0; i < count; i++ )
					buffer[offset + i] = 0x5A;
				return count;
			}
		}

		public static class Probe
		{
			public static DeflateStream Open( Stream gate ) => new DeflateStream( gate, CompressionMode.Decompress, true );

			public static Task ReadOnPool( DeflateStream stream ) => Task.Delay( 0 ).ContinueWith( _ =>
			{
				try { stream.Read( new byte[64], 0, 64 ); }
				catch ( Exception ) { }
			} );

			public static void Dispose( IDisposable disposable ) => disposable.Dispose();

			static byte[] Incompressible( int length )
			{
				var data = new byte[length];
				uint x = 12345;
				for ( var i = 0; i < data.Length; i++ )
				{
					x = x * 1103515245 + 12345;
					data[i] = (byte)(x >> 24);
				}
				return data;
			}

			static byte[] Deflate( byte[] data, CompressionLevel level )
			{
				var output = new MemoryStream();
				using ( var deflate = new DeflateStream( output, level, true ) )
					deflate.Write( data, 0, data.Length );
				return output.ToArray();
			}

			// A framework DeflateStream copies chunks of an array it rented into a compressor whose base stream has no
			// room left, so the copy throws and returns the array while the compressor has input left from it
			public static object[] FailWrite( bool async, int chunk )
			{
				var source = new DeflateStream( new MemoryStream( Deflate( Incompressible( 4 * chunk ), CompressionLevel.NoCompression ) ), CompressionMode.Decompress );
				var target = new MemoryStream( new byte[8 * chunk] );
				target.Position = target.Length - 16;
				var compressor = new DeflateStream( target, CompressionLevel.NoCompression, true );

				try
				{
					if ( async )
						source.CopyToAsync( compressor, chunk ).GetAwaiter().GetResult();
					else
						source.CopyTo( compressor, chunk );
				}
				catch ( NotSupportedException ) { }

				return new object[] { target, compressor };
			}

			// Makes room and lets the compressor finish, which compresses whatever input it still has
			public static byte[] FinishWrite( object[] state )
			{
				var target = (MemoryStream)state[0];
				target.Position = 0;
				try { ((IDisposable)state[1]).Dispose(); }
				catch ( Exception ) { }
				return target.ToArray();
			}

			// Raw deflate: a compressed run of zeros that fills the first chunk of output but for 20 bytes, then a
			// stored block of zeros. Inflating the first chunk of input stops inside the stored block.
			static byte[] ZerosThenStored( int chunk, int stored )
			{
				// Up to the flush, which ends on a byte boundary
				var output = new MemoryStream();
				var deflate = new DeflateStream( output, CompressionLevel.Optimal, true );
				deflate.Write( new byte[chunk - 20], 0, chunk - 20 );
				deflate.Flush();
				var head = output.ToArray();
				deflate.Dispose();

				var all = new byte[head.Length + 5 + stored + 5];
				Array.Copy( head, all, head.Length );

				var p = head.Length;
				all[p++] = 0;
				all[p++] = (byte)stored;
				all[p++] = (byte)(stored >> 8);
				all[p++] = (byte)~stored;
				all[p++] = (byte)(~stored >> 8);
				p += stored;
				all[p++] = 1;
				all[p++] = 0;
				all[p++] = 0;
				all[p++] = 0xFF;
				all[p++] = 0xFF;
				return all;
			}

			public const int Stored = 60000;

			// Decompresses through a framework DeflateStream, whose CopyTo hands this one chunks of an array it rented,
			// into a destination with no room, so the copy throws and returns the array while there is input left from it
			public static DeflateStream FailCopy( bool async, int chunk )
			{
				var inner = new DeflateStream( new MemoryStream( Deflate( ZerosThenStored( chunk, Stored ), CompressionLevel.NoCompression ) ), CompressionMode.Decompress );
				var source = new DeflateStream( inner, CompressionMode.Decompress );
				var tooSmall = new MemoryStream( new byte[16] );

				try
				{
					if ( async )
						source.CopyToAsync( tooSmall, chunk ).GetAwaiter().GetResult();
					else
						source.CopyTo( tooSmall, chunk );
				}
				catch ( NotSupportedException ) { }

				return source;
			}

			public static byte[] ReadRest( Stream source )
			{
				var all = new MemoryStream();
				var buffer = new byte[1 << 16];
				try
				{
					int read;
					while ( (read = source.Read( buffer, 0, buffer.Length )) > 0 )
						all.Write( buffer, 0, read );
				}
				catch ( Exception ) { }
				return all.ToArray();
			}

			static Task Loop( Action action ) => Task.Delay( 0 ).ContinueWith( _ =>
			{
				for ( var i = 0; i < 64; i++ )
				{
					try { action(); }
					catch ( ObjectDisposedException ) { return; }
					catch ( Exception ) { }
				}
			} );

			// A racing Dispose may find the base stream closed by the other one; only memory safety matters here
			static void DisposeAll( bool async, params Stream[] streams )
			{
				foreach ( var stream in streams )
				{
					try
					{
						if ( async )
							stream.DisposeAsync().AsTask().GetAwaiter().GetResult();
						else
							stream.Dispose();
					}
					catch ( Exception ) { }
				}
			}

			// Reads, copies, writes and flushes DeflateStreams on pool threads while disposing them from two more
			public static int Stress( int rounds )
			{
				var plain = Incompressible( 1 << 15 );
				var packed = Deflate( plain, CompressionLevel.Fastest );
				var completed = 0;

				for ( var round = 0; round < rounds; round++ )
				{
					var reader = new DeflateStream( new MemoryStream( packed ), CompressionMode.Decompress );
					var gzip = new GZipStream( new MemoryStream(), CompressionLevel.Fastest );
					var writer = new DeflateStream( new MemoryStream(), CompressionLevel.Fastest );

					var work = new[]
					{
						Loop( () => reader.Read( new byte[4096], 0, 4096 ) ),
						Loop( () => reader.ReadByte() ),
						Loop( () => reader.CopyTo( new MemoryStream(), 4096 ) ),
						Loop( () => reader.ReadAsync( new byte[1024], 0, 1024 ).GetAwaiter().GetResult() ),
						Loop( () => writer.Write( plain, round % 1024, 8192 ) ),
						Loop( () => writer.WriteByte( 1 ) ),
						Loop( () => writer.Flush() ),
						Loop( () => writer.WriteAsync( plain, 0, 4096 ).GetAwaiter().GetResult() ),
						Loop( () => writer.FlushAsync().GetAwaiter().GetResult() ),
						Loop( () => gzip.Write( plain, round % 1024, 4096 ) ),
						Loop( () => gzip.Flush() ),
						Task.Delay( 0 ).ContinueWith( _ => DisposeAll( false, reader, writer, gzip ) ),
						Task.Delay( 0 ).ContinueWith( _ => DisposeAll( true, writer, gzip, reader ) ),
					};

					foreach ( var task in work )
						task.Wait();

					completed++;
				}

				return completed;
			}
		}
		""";

	const string Marker = "TRUSTED-SECRET!!";

	static LoadContext context;
	static Type probe;
	static Type gate;

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		context = new LoadContext();
		var assembly = context.LoadWithEmbeds( CompileAsPackage( "package.deflateprobe", Source ) );
		probe = assembly.GetType( "Probe" );
		gate = assembly.GetType( "Gate" );
	}

	[ClassCleanup]
	public static void ClassCleanup()
	{
		context?.UnloadChildren();
		context?.Unload();
	}

	// The source as written; the runtime bridges the probe's Stream when the sandboxed context loads it
	static byte[] CompileAsPackage( string name, string source )
	{
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary )
			.WithOptimizationLevel( OptimizationLevel.Release )
			.WithNullableContextOptions( NullableContextOptions.Disable );
		var compilation = CSharpCompilation.Create( name, [CSharpSyntaxTree.ParseText( source )], CodeAccessGate.BuildReferences(), options );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );
		return stream.ToArray();
	}

	static T Call<T>( string name, params object[] args ) => (T)probe.GetMethod( name ).Invoke( null, args );

	static void Call( string name, params object[] args ) => probe.GetMethod( name ).Invoke( null, args );

	// What trusted code does next on this thread: rents arrays of that size and writes into them
	static List<byte[]> RentAndMark( int length, int count )
	{
		var marker = System.Text.Encoding.ASCII.GetBytes( Marker );
		var rented = new List<byte[]>();
		for ( var i = 0; i < count; i++ )
		{
			var array = ArrayPool<byte>.Shared.Rent( length );
			for ( var j = 0; j < array.Length; j++ )
				array[j] = marker[j % marker.Length];
			rented.Add( array );
		}
		return rented;
	}

	static void ReturnAll( List<byte[]> rented )
	{
		foreach ( var array in rented )
			ArrayPool<byte>.Shared.Return( array );
	}

	static bool HasMarker( byte[] data ) => data.AsSpan().IndexOf( System.Text.Encoding.ASCII.GetBytes( Marker ) ) >= 0;

	// A gen2 collection can empty the pool's slot for this thread, which hides the hole for one attempt, so the cases
	// that rely on getting the array back try a few times and fail on the first hit
	const int Attempts = 4;

	[TestMethod]
	public void Probe_PassesTheAccessCheck()
	{
		var result = CodeAccessGate.Verify( Source );

		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.AreEqual( 0, result.Denied.Count, $"The probe must be legal package code: {result}" );
		Assert.AreEqual( "System.IO.SandboxedStream", gate.BaseType.FullName, "The runtime didn't bridge the package's Stream" );
		Assert.IsTrue( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( probe.Assembly ) ), "The package's context isn't sandboxed" );
	}

	// Dispose returned the buffer a read on another thread was filling from its base stream
	[TestMethod]
	public void DisposedDeflateStream_NeverWritesIntoTrustedCodesArray()
	{
		for ( var attempt = 1; attempt <= Attempts; attempt++ )
		{
			var held = Activator.CreateInstance( gate );
			var entered = (SemaphoreSlim)gate.GetField( "Entered" ).GetValue( held );
			var release = (SemaphoreSlim)gate.GetField( "Release" ).GetValue( held );

			var stream = Call<object>( "Open", held );
			var reading = Call<Task>( "ReadOnPool", stream );
			Assert.IsTrue( entered.Wait( TimeSpan.FromSeconds( 30 ) ), "The read never reached the base stream" );

			Call( "Dispose", stream );

			// Trusted code on this thread rents a buffer of DeflateStream's size right after, and owns it until Return
			var mine = ArrayPool<byte>.Shared.Rent( 8192 );
			mine.AsSpan().Fill( 0xEE );
			release.Release();
			Assert.IsTrue( reading.Wait( TimeSpan.FromSeconds( 30 ) ), "The read never finished" );
			var foreign = mine.AsSpan().IndexOfAnyExcept( (byte)0xEE );
			ArrayPool<byte>.Shared.Return( mine );

			Assert.AreEqual( -1, foreign, $"Attempt {attempt}: a package's DeflateStream read wrote into an ArrayPool<byte>.Shared array trusted code had rented" );
		}
	}

	// The compressor kept a pointer into the array the copy gave it; disposing it compressed what trusted code wrote there
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void CompressorWhoseBaseStreamThrew_NeverReadsTheArrayItWasGiven( bool async )
	{
		const int Chunk = 1 << 18;

		for ( var attempt = 1; attempt <= Attempts; attempt++ )
		{
			var state = Call<object[]>( "FailWrite", async, Chunk );
			var rented = RentAndMark( Chunk, 4 );
			var output = Call<byte[]>( "FinishWrite", [state] );
			ReturnAll( rented );

			Assert.IsFalse( HasMarker( output ), $"Attempt {attempt}: a package's DeflateStream compressed what trusted code wrote into an array the framework had given it to compress and returned" );
		}
	}

	// The decompressor kept its input in the array its base stream's CopyTo gave it; reading on inflated what trusted
	// code wrote there. Reading on must carry on with the data the copy stopped in.
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void DecompressorWhoseCopyThrew_ReadsOnFromItsOwnInput( bool async )
	{
		const int Chunk = 1 << 14;
		var stored = (int)probe.GetField( "Stored" ).GetValue( null );

		for ( var attempt = 1; attempt <= Attempts; attempt++ )
		{
			var source = Call<Stream>( "FailCopy", async, Chunk );
			var rented = RentAndMark( Chunk, 4 );
			var rest = Call<byte[]>( "ReadRest", source );
			ReturnAll( rented );

			Assert.IsFalse( HasMarker( rest ), $"Attempt {attempt}: a package's DeflateStream inflated what trusted code wrote into an array its base stream had returned" );
			Assert.AreEqual( Chunk - 20 + stored - Chunk, rest.Length, "Reading on after the failed copy lost or added data" );
			Assert.AreEqual( -1, rest.AsSpan().IndexOfAnyExcept( (byte)0 ), "Reading on after the failed copy produced the wrong data" );
		}
	}

	// Package threads using and disposing the same streams at once. Run it under DOTNET_HeapVerify=1 too: zlib must
	// never touch memory after the stream let go of it. Meanwhile trusted code rents arrays of the streams' buffer size
	// on several threads and checks nobody else writes into them.
	const int Rounds = 400;

	[TestMethod]
	public void DisposeAgainstUse_KeepsMemorySafe()
	{
		using var stop = new CancellationTokenSource();
		var foreign = 0;
		var canaries = Enumerable.Range( 0, 2 ).Select( _ => Task.Run( () =>
		{
			while ( !stop.IsCancellationRequested )
			{
				var mine = ArrayPool<byte>.Shared.Rent( 8192 );
				mine.AsSpan().Fill( 0xEE );
				Thread.SpinWait( 2000 );
				if ( mine.AsSpan().IndexOfAnyExcept( (byte)0xEE ) >= 0 )
					Interlocked.Increment( ref foreign );
				ArrayPool<byte>.Shared.Return( mine );
			}
		} ) ).ToArray();

		var completed = Call<int>( "Stress", Rounds );
		stop.Cancel();
		Task.WaitAll( canaries );

		Assert.AreEqual( Rounds, completed );
		Assert.AreEqual( 0, foreign, "Something wrote into an ArrayPool<byte>.Shared array trusted code had rented" );
	}
}
