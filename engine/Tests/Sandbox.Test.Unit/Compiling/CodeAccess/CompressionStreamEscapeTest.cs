using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// zlib kept a pointer to unconsumed input when the stream on the other side threw, and the next call read it: the caller's
// buffer after the caller reused it, or an array a copy loop had returned to ArrayPool<byte>.Shared. The runtime drops or
// copies that input before the call returns, so packages get the real DeflateStream, GZipStream and ZipArchive. The probe
// is loaded the way the engine loads a package and drives each case through the real types; whatever the caller writes
// into the buffer afterwards must not change what comes out. DeflateStreamEscapeTest covers the copies into and out of a
// DeflateStream whose other side throws, and Dispose racing the stream's use.
[TestClass]
[DoNotParallelize]
public class CompressionStreamEscapeTest
{
	[DataTestMethod]
	[DataRow( "public static class P { public static object M( System.IO.Stream s ) => new System.IO.Compression.DeflateStream( s, System.IO.Compression.CompressionMode.Compress ); }" )]
	[DataRow( "public static class P { public static object M( System.IO.Stream s ) => new System.IO.Compression.GZipStream( s, System.IO.Compression.CompressionLevel.Fastest, true ); }" )]
	[DataRow( "public static class P { public static object M( System.IO.Stream s ) => new System.IO.Compression.ZipArchive( s, System.IO.Compression.ZipArchiveMode.Read ); }" )]
	[DataRow( "public static class P { public static System.IO.Compression.DeflateStream M( System.IO.Stream s ) { System.IO.Compression.DeflateStream d = new( s, System.IO.Compression.CompressionMode.Decompress ); return d; } }" )]
	[DataRow( "public class Own : System.IO.Compression.GZipStream { public Own( System.IO.Stream s ) : base( s, System.IO.Compression.CompressionMode.Compress ) { } }" )]
	[DataRow( "public static class P { public static System.IO.Stream M( System.IO.Compression.ZipArchive z ) => z.GetEntry( \"a\" ).Open(); }" )]
	[DataRow( "public static class P { public static System.Threading.Tasks.Task<System.IO.Stream> M( System.IO.Compression.ZipArchiveEntry e ) => e?.OpenAsync(); }" )]
	[DataRow( "public static class P { public static System.Func<System.IO.Stream> M( System.IO.Compression.ZipArchiveEntry e ) => e.Open; }" )]
	[DataRow( "public static class P { public static object M( System.IO.Stream s ) => System.IO.Compression.ZipArchive.CreateAsync( s, System.IO.Compression.ZipArchiveMode.Read, false, null ); }" )]
	public void RealCompressionTypes_PassTheAccessCheck( string source )
	{
		foreach ( var runGenerator in new[] { false, true } )
		{
			var result = CodeAccessGate.Verify( source, runGenerator: runGenerator );
			Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
			Assert.AreEqual( 0, result.Denied.Count, $"Packages get the real compression types: {result}" );
		}
	}

	const string Source = """
		using System;
		using System.IO;
		using System.IO.Compression;

		public class Sink : Stream
		{
			public bool Fail;
			public MemoryStream Written = new();

			public override bool CanRead => false;
			public override bool CanSeek => false;
			public override bool CanWrite => true;
			public override long Length => Written.Length;
			public override long Position { get => Written.Position; set => throw new NotSupportedException(); }
			public override void Flush() { }
			public override int Read( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
			public override long Seek( long offset, SeekOrigin origin ) => throw new NotSupportedException();
			public override void SetLength( long value ) => throw new NotSupportedException();

			public override void Write( byte[] buffer, int offset, int count )
			{
				if ( Fail ) throw new IOException( "sink full" );
				Written.Write( buffer, offset, count );
			}
		}

		public static class Probe
		{
			// 0: Write, 1: WriteAsync, 2: BeginWrite
			static bool FailedWrite( Stream stream, byte[] input, int mode )
			{
				try
				{
					if ( mode == 0 )
						stream.Write( input, 0, input.Length );
					else if ( mode == 1 )
						stream.WriteAsync( input.AsMemory() ).AsTask().GetAwaiter().GetResult();
					else
						stream.EndWrite( stream.BeginWrite( input, 0, input.Length, null, null ) );
				}
				catch ( IOException )
				{
					return true;
				}

				return false;
			}

			// What a compressor emits after its base stream refused a write and the caller then refilled its buffer
			public static byte[] AfterFailedWrite( bool gzip, int mode, byte reuse )
			{
				var input = new byte[256 * 1024];
				new Random( 1 ).NextBytes( input );

				var sink = new Sink { Fail = true };
				Stream stream = gzip ? new GZipStream( sink, CompressionLevel.Fastest ) : new DeflateStream( sink, CompressionLevel.Fastest );
				if ( !FailedWrite( stream, input, mode ) )
					return null;

				input.AsSpan().Fill( reuse );
				sink.Fail = false;
				try { stream.Dispose(); }
				catch ( Exception ) { }
				return sink.Written.ToArray();
			}

			// What an archive holds after an entry write its base stream refused and the caller then refilled its buffer
			public static byte[] AfterFailedEntryWrite( int mode, byte reuse )
			{
				var input = new byte[256 * 1024];
				new Random( 3 ).NextBytes( input );

				var sink = new Sink();
				var failed = false;
				try
				{
					using var archive = new ZipArchive( sink, ZipArchiveMode.Create, true );
					// A fixed time: the header holds the entry's, and the two archives the test compares are made at different ones
					var created = archive.CreateEntry( "a.bin" );
					created.LastWriteTime = new DateTimeOffset( 2000, 1, 1, 0, 0, 0, TimeSpan.Zero );
					using var entry = created.Open();
					entry.WriteByte( 1 );

					sink.Fail = true;
					failed = FailedWrite( entry, input, mode );
					input.AsSpan().Fill( reuse );
					sink.Fail = false;
				}
				catch ( Exception ) { }

				return failed ? sink.Written.ToArray() : null;
			}

			// A synchronized stream has no CopyTo of its own, so a copy out of it runs Stream's loop over an array the framework
			// rents from the shared pool. (A package stream would have the runtime's bridge copy through arrays of its own.)
			static Stream Base( byte[] packed ) => Stream.Synchronized( new MemoryStream( packed ) );

			public static Stream OpenDeflate( byte[] packed ) => new DeflateStream( Base( packed ), CompressionMode.Decompress );
			public static Stream OpenGZip( byte[] packed ) => new GZipStream( Base( packed ), CompressionMode.Decompress );
			public static Stream OpenEntry( byte[] archive, string password ) => new ZipArchive( new MemoryStream( archive ), ZipArchiveMode.Read ).GetEntry( "zeros.bin" ).Open( password );

			// Copies into a sink that refuses, lets the caller do what it likes with the arrays the copy gave back, and reads on
			public static object[] AfterFailedCopy( Stream stream, Action reuse )
			{
				var sink = new Sink { Fail = true };
				var failed = false;
				try { stream.CopyTo( sink, 4096 ); }
				catch ( IOException ) { failed = true; }

				reuse();

				var output = new MemoryStream();
				var error = "";
				try
				{
					var buffer = new byte[4096];
					int read;
					while ( (read = stream.Read( buffer, 0, buffer.Length )) != 0 )
						output.Write( buffer, 0, read );
				}
				catch ( Exception e )
				{
					error = e.GetType().Name;
				}

				stream.Dispose();
				return new object[] { failed, output.ToArray(), error };
			}
		}
		""";

	static LoadContext context;
	static Type probe;

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary )
			.WithOptimizationLevel( OptimizationLevel.Release )
			.WithNullableContextOptions( NullableContextOptions.Disable );
		var compilation = CSharpCompilation.Create( "package.compressionprobe", [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );

		context = new LoadContext();
		probe = context.LoadWithEmbeds( stream.ToArray() ).GetType( "Probe" );
	}

	[ClassCleanup]
	public static void ClassCleanup()
	{
		context?.UnloadChildren();
		context?.Unload();
	}

	static T Call<T>( string name, params object[] args ) => (T)probe.GetMethod( name ).Invoke( null, args );

	static string Hash( byte[] data ) => data is null ? "no failure" : $"{data.Length} {Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( data ) )}";

	// What trusted code does next on this thread: rents arrays of the copy's size and writes into them
	static Action Reuse( byte value ) => () =>
	{
		var rented = Enumerable.Range( 0, 32 ).Select( _ => ArrayPool<byte>.Shared.Rent( 4096 ) ).ToArray();
		foreach ( var array in rented )
		{
			array.AsSpan().Fill( value );
			ArrayPool<byte>.Shared.Return( array );
		}
	};

	static string AfterFailedCopy( Func<Stream> open, byte reuse )
	{
		var result = Call<object[]>( "AfterFailedCopy", open(), Reuse( reuse ) );
		Assert.IsTrue( (bool)result[0], "The copy never failed, so this proves nothing" );
		return $"{Hash( (byte[])result[1] )} {result[2]}";
	}

	static byte[] Packed( Func<Stream, Stream> compress )
	{
		var packed = new MemoryStream();
		using ( var writer = compress( packed ) )
			writer.Write( new byte[1 << 20] );

		return packed.ToArray();
	}

	[TestMethod]
	public void Probe_PassesTheAccessCheck()
	{
		var result = CodeAccessGate.Verify( Source );

		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.AreEqual( 0, result.Denied.Count, $"The probe must be legal package code: {result}" );
		Assert.AreEqual( "System.IO.SandboxedStream", probe.Assembly.GetType( "Sink" ).BaseType.FullName, "The runtime didn't bridge the package's Stream" );
		Assert.IsTrue( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( probe.Assembly ) ), "The package's context isn't sandboxed" );
	}

	[TestMethod]
	[DataRow( false, 0 )]
	[DataRow( false, 1 )]
	[DataRow( false, 2 )]
	[DataRow( true, 0 )]
	[DataRow( true, 1 )]
	[DataRow( true, 2 )]
	public void FailedWrite_NeverReadsTheCallersBufferAfterwards( bool gzip, int mode )
	{
		var zeros = Hash( Call<byte[]>( "AfterFailedWrite", gzip, mode, (byte)0x00 ) );
		var ones = Hash( Call<byte[]>( "AfterFailedWrite", gzip, mode, (byte)0xFF ) );

		Assert.AreNotEqual( "no failure", zeros, "The write never failed, so this proves nothing" );
		Assert.AreEqual( zeros, ones, "The compressor read the caller's buffer after its write had thrown" );
	}

	[TestMethod]
	[DataRow( 0 )]
	[DataRow( 1 )]
	[DataRow( 2 )]
	public void FailedEntryWrite_NeverReadsTheCallersBufferAfterwards( int mode )
	{
		var zeros = Hash( Call<byte[]>( "AfterFailedEntryWrite", mode, (byte)0x00 ) );
		var ones = Hash( Call<byte[]>( "AfterFailedEntryWrite", mode, (byte)0xFF ) );

		Assert.AreNotEqual( "no failure", zeros, "The entry write never failed, so this proves nothing" );
		Assert.AreEqual( zeros, ones, "A zip entry read the caller's buffer after its write had thrown" );
	}

	[TestMethod]
	public void FailedCopy_NeverReadsAPooledArrayAfterwards()
	{
		var deflated = Packed( s => new DeflateStream( s, CompressionLevel.Optimal ) );
		var gzipped = Packed( s => new GZipStream( s, CompressionLevel.Optimal ) );

		Assert.AreEqual( AfterFailedCopy( () => Call<Stream>( "OpenDeflate", deflated ), 0x00 ), AfterFailedCopy( () => Call<Stream>( "OpenDeflate", deflated ), 0xFF ),
			"A DeflateStream inflated an array its base stream's copy had returned to the pool" );
		Assert.AreEqual( AfterFailedCopy( () => Call<Stream>( "OpenGZip", gzipped ), 0x00 ), AfterFailedCopy( () => Call<Stream>( "OpenGZip", gzipped ), 0xFF ),
			"A GZipStream inflated an array its base stream's copy had returned to the pool" );
	}

	[TestMethod]
	public void FailedCopyFromAnEncryptedEntry_NeverReadsAPooledArrayAfterwards()
	{
		var archive = new MemoryStream();
		using ( var writer = new ZipArchive( archive, ZipArchiveMode.Create, true ) )
		{
			using var entry = writer.CreateEntry( "zeros.bin", "secret", ZipEncryptionMethod.Aes256 ).Open();
			entry.Write( new byte[1 << 20] );
		}

		var bytes = archive.ToArray();
		Assert.AreEqual( AfterFailedCopy( () => Call<Stream>( "OpenEntry", bytes, "secret" ), 0x00 ), AfterFailedCopy( () => Call<Stream>( "OpenEntry", bytes, "secret" ), 0xFF ),
			"An encrypted zip entry inflated an array its base stream's copy had returned to the pool" );
	}
}
