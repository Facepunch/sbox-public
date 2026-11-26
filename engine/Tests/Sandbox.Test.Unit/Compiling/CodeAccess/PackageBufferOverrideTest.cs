using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox;
using Sandbox.Utility;

namespace CompilingTests.CodeAccess;

// Package text writers and streams, compiled and loaded the way a package is, then driven through
// the framework paths that hand their overrides a buffer.
[TestClass]
[DoNotParallelize]
public class PackageBufferOverrideTest
{
	static async Task<Assembly> Compile( string name, string source, bool whitelist = true )
	{
		var config = new Compiler.Configuration();
		config.Clean();

		var archive = new CodeArchive { CompilerName = name, Configuration = config };
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( source, config.GetParseOptions(), "/Code.cs" ) );
		archive.FileMap["/Code.cs"] = "Code.cs";
		archive.References.Add( "Sandbox.System" );
		archive.References.Add( "Sandbox.Engine" );

		using var group = new CompileGroup( name );
		var compiler = group.GetOrCreateCompiler( name );
		compiler.UpdateFromArchive( new CodeArchive( archive.Serialize() ) );

		if ( !whitelist )
		{
			var settings = compiler.GetConfiguration();
			settings.Whitelist = false;
			compiler.SetConfiguration( settings );
		}

		await group.BuildAsync();

		Assert.IsTrue( compiler.Output.Successful, group.BuildResult.BuildDiagnosticsString() );
		return Assembly.Load( compiler.Output.AssemblyData );
	}

	[TestMethod]
	public async Task TextWriter_OverridingWriteString_GetsEveryWrite()
	{
		var assembly = await Compile( "buffer.writer", """
			public class Shouting : System.IO.TextWriter
			{
				public string Text = "";
				public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
				public override void Write( char value ) => Text += char.ToUpperInvariant( value );
				public override void Write( string value ) => Text += value.ToUpperInvariant();
			}
			""" );

		var type = assembly.GetType( "Shouting" );
		var writer = (TextWriter)Activator.CreateInstance( type );
		writer.NewLine = "|";

		writer.Write( "string " );
		writer.Write( "span ".AsSpan() );
		writer.WriteLine( "line".AsSpan() );
		writer.Write( "array ".ToCharArray(), 0, 6 );
		writer.Write( 12 );
		await writer.WriteAsync( " memory".AsMemory() );
		await writer.WriteLineAsync( " async".ToCharArray(), 0, 6 );

		Assert.AreEqual( "STRING SPAN LINE|ARRAY 12 MEMORY ASYNC|", type.GetField( "Text" ).GetValue( writer ) );
	}

	const string StreamMembers = """
		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => true;
		public override long Length => 0;
		public override long Position { get => 0; set { } }
		public override void Flush() { }
		public override long Seek( long offset, System.IO.SeekOrigin origin ) => 0;
		public override void SetLength( long value ) { }
		""";

	const string ProbeStream = $$"""
		public class Probe : System.IO.Stream
		{
			public System.Collections.Generic.List<byte[]> Seen = new();
			int remaining = 1000;

			{{StreamMembers}}

			public override int Read( byte[] buffer, int offset, int count )
			{
				Seen.Add( buffer );
				var read = System.Math.Min( count, remaining );
				remaining -= read;
				return read;
			}

			public override void Write( byte[] buffer, int offset, int count ) => Seen.Add( buffer );
		}
		""";

	// The paths that rent from ArrayPool<byte>.Shared and pass the array to the stream they were given
	static readonly (string Name, Action<Stream> Run)[] FrameworkPaths =
	[
		( "Stream.CopyTo", x => x.CopyTo( Stream.Null ) ),
		( "Stream.CopyToAsync", x => x.CopyToAsync( Stream.Null ).GetAwaiter().GetResult() ),
		( "Stream.ReadExactly", x => x.ReadExactly( new byte[64] ) ),
		( "Stream.Write( ReadOnlySpan )", x => x.Write( new byte[64].AsSpan() ) ),
		( "BinaryWriter.Write( string )", x => new BinaryWriter( x ).Write( new string( 'x', 300 ) ) ),
		( "HashAlgorithm.ComputeHash", x => SHA256.Create().ComputeHash( x ) ),
		( "JsonSerializer.Serialize", x => JsonSerializer.Serialize( x, new[] { 1, 2, 3 } ) ),
		( "StreamContent.LoadIntoBufferAsync", x => new StreamContent( x ).LoadIntoBufferAsync().GetAwaiter().GetResult() ),
		( "Crc64.FromStream", x => Crc64.FromStream( x ) ),
	];

	// One array per size that the next Rent of that size on this thread returns
	static HashSet<byte[]> SeedSharedPool()
	{
		var seeded = new HashSet<byte[]>();
		for ( var size = 16; size <= 1024 * 1024; size *= 2 )
			seeded.Add( ArrayPool<byte>.Shared.Rent( size ) );

		foreach ( var array in seeded )
			ArrayPool<byte>.Shared.Return( array );

		return seeded;
	}

	static bool GetsSharedPoolArray( Type type, Action<Stream> run )
	{
		var stream = (Stream)Activator.CreateInstance( type );
		var shared = SeedSharedPool();
		run( stream );

		var seen = (List<byte[]>)type.GetField( "Seen" ).GetValue( stream );
		Assert.AreNotEqual( 0, seen.Count );
		return seen.Any( shared.Contains );
	}

	[TestMethod]
	public async Task Stream_NeverGetsASharedPoolArray()
	{
		var package = (await Compile( "buffer.stream", ProbeStream )).GetType( "Probe" );
		var raw = (await Compile( "buffer.rawstream", ProbeStream, whitelist: false )).GetType( "Probe" );

		Assert.AreEqual( typeof( Sandbox.Internal.SafeStream ), package.BaseType );
		Assert.AreEqual( typeof( Stream ), raw.BaseType );

		foreach ( var (name, run) in FrameworkPaths )
		{
			// A gen2 collection under memory pressure empties the pool's thread slots, so the control gets a few tries
			Assert.IsTrue( Enumerable.Range( 0, 5 ).Any( _ => GetsSharedPoolArray( raw, run ) ), $"{name} should pass a shared pool array to a stream that isn't rewritten" );
			Assert.IsFalse( GetsSharedPoolArray( package, run ), $"{name} passed a shared pool array to a package stream" );
		}
	}

	[TestMethod]
	public async Task Stream_PlainSubclass_Works()
	{
		var assembly = await Compile( "buffer.plainstream", $$"""
			using System;
			using System.IO;
			using System.Threading.Tasks;

			public class ListStream : Stream
			{
				readonly System.Collections.Generic.List<byte> data = new();
				int position;

				public override bool CanRead => true;
				public override bool CanSeek => true;
				public override bool CanWrite => true;
				public override long Length => data.Count;
				public override long Position { get => position; set => position = (int)value; }
				public override void Flush() { }
				public override long Seek( long offset, SeekOrigin origin ) => position = (int)offset;
				public override void SetLength( long value ) { }

				public override int Read( byte[] buffer, int offset, int count )
				{
					var read = System.Math.Min( count, data.Count - position );
					for ( var i = 0; i < read; i++ )
						buffer[offset + i] = data[position++];
					return read;
				}

				public override void Write( byte[] buffer, int offset, int count )
				{
					for ( var i = 0; i < count; i++ )
						data.Add( buffer[offset + i] );
				}

				public static async Task<byte[]> UsedByItsOwnPackage()
				{
					var stream = new ListStream();
					stream.Write( new byte[] { 1, 2 }, 0, 2 );
					stream.Write( new byte[] { 3 } );
					stream.WriteByte( 4 );
					await stream.WriteAsync( new byte[] { 5, 6 }, 0, 2 );
					await stream.WriteAsync( new byte[] { 7 } );

					Stream asStream = stream;
					asStream.Write( new byte[] { 8 }, 0, 1 );

					stream.Position = 0;
					var buffer = new byte[8];
					var read = stream.Read( buffer, 0, 2 );
					read += stream.Read( buffer.AsSpan( read, 1 ) );
					buffer[read++] = (byte)stream.ReadByte();
					read += await stream.ReadAsync( buffer, read, 2 );
					read += await stream.ReadAsync( buffer.AsMemory( read, 1 ) );
					read += asStream.Read( buffer, read, 1 );

					var copy = new MemoryStream();
					stream.Position = 0;
					stream.CopyTo( copy );
					await stream.CopyToAsync( copy );

					return read == 8 && copy.Length == 8 ? buffer : null;
				}
			}

			public class Counting : ListStream
			{
				public int Reads;

				public override int Read( byte[] buffer, int offset, int count )
				{
					Reads++;
					return base.Read( buffer, offset, count );
				}

				public override int Read( System.Span<byte> buffer )
				{
					Reads++;
					return base.Read( buffer );
				}

				public override ValueTask<int> ReadAsync( System.Memory<byte> buffer, System.Threading.CancellationToken cancellationToken = default )
				{
					Reads++;
					return base.ReadAsync( buffer, cancellationToken );
				}

				public override void CopyTo( Stream destination, int bufferSize )
				{
					Reads++;
					base.CopyTo( destination, bufferSize );
				}
			}
			""" );

		var own = await (Task<byte[]>)assembly.GetType( "ListStream" ).GetMethod( "UsedByItsOwnPackage" ).Invoke( null, null );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, own );

		var counting = assembly.GetType( "Counting" );
		var stream = (Stream)Activator.CreateInstance( counting );

		using ( var writer = new BinaryWriter( stream, System.Text.Encoding.UTF8, leaveOpen: true ) )
		{
			writer.Write( 42 );
			writer.Write( new string( 'x', 300 ) );
		}

		await stream.WriteAsync( new byte[] { 7, 8, 9 } );
		JsonSerializer.Serialize( stream, new[] { 1, 2 } );

		stream.Position = 0;
		using var reader = new BinaryReader( stream );
		Assert.AreEqual( 42, reader.ReadInt32() );
		Assert.AreEqual( new string( 'x', 300 ), reader.ReadString() );
		Assert.AreNotEqual( 0, counting.GetField( "Reads" ).GetValue( stream ) );

		var rest = new MemoryStream();
		await stream.CopyToAsync( rest );
		CollectionAssert.AreEqual( new byte[] { 7, 8, 9, (byte)'[', (byte)'1', (byte)',', (byte)'2', (byte)']' }, rest.ToArray() );
	}
}
