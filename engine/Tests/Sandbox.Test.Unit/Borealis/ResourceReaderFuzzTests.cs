using Borealis.Source2;
using Borealis.Source2.Materials;
using Borealis.Source2.Models;
using Borealis.Source2.Resources;
using Borealis.Source2.Sounds;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace BorealisTests;

/// <summary>
/// Compiled resources come from packages, which are untrusted: a truncated or corrupted <c>vtex_c</c>, <c>vmat_c</c>,
/// <c>vmdl_c</c>, <c>vmesh_c</c>, <c>vphys_c</c> or <c>vsnd_c</c> (its container and every KV3 block in it) is rejected with <see cref="InvalidDataException"/> (or <see cref="NotSupportedException"/> for what isn't
/// read), never read past, wrapped round or thrown as anything else. Negative block counts and sizes were accepted, and a
/// reader's position plus a count could overflow.
/// </summary>
[TestClass]
public class ResourceReaderFuzzTests
{
	/// <summary>A few of the core content's compiled files of a kind, smallest first, each under 1 MiB.</summary>
	static List<(string Path, byte[] Data)> Samples( string folder, string extension, int count )
	{
		var root = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( root is null || !Directory.Exists( Path.Combine( root, folder ) ) ) Assert.Inconclusive( "No game content" );

		var found = Directory.EnumerateFiles( Path.Combine( root, folder ), "*" + extension, SearchOption.AllDirectories )
			.Select( x => new FileInfo( x ) )
			.Where( x => x.Length is > 64 and < 1 << 20 )
			.OrderBy( x => x.Length ).ThenBy( x => x.FullName, StringComparer.Ordinal )
			.ToList();
		if ( found.Count == 0 ) Assert.Inconclusive( $"No {extension} in the core content" );

		// Spread over sizes: the smallest, the largest and some between
		var picked = new List<(string, byte[])>();
		for ( int i = 0; i < count; i++ )
		{
			var file = found[(int)((long)i * (found.Count - 1) / Math.Max( count - 1, 1 ))];
			if ( picked.Any( x => x.Item1 == file.FullName ) ) continue;
			picked.Add( (file.FullName, File.ReadAllBytes( file.FullName )) );
		}

		return picked;
	}

	static void Parse( string extension, byte[] data )
	{
		var resource = ResourceFile.Read( data );
		foreach ( var block in resource.Blocks ) _ = resource.Block( block ).Length;

		// Every KV3 block, whatever reads it
		foreach ( var (_, offset, size) in resource.Entries )
		{
			var block = data.AsSpan( offset, size );
			if ( block.Length >= 4 && (BinaryPrimitives.ReadUInt32LittleEndian( block ) & 0xFFFFFF00) == 0x4B563300 ) Kv3.Read( block );
		}

		switch ( extension )
		{
			case ".vtex_c": TextureFile.Read( data ); break;
			case ".vmat_c": MaterialFile.Read( data ); break;
			case ".vmdl_c": ModelFile.Read( data ); break;
			case ".vsnd_c": SoundResource.Read( data ); break;
		}
	}

	/// <summary>Truncations and corruptions of each sample, each parsed; what threw anything but a rejection, by kind of failure.</summary>
	static void Fuzz( string folder, string extension )
	{
		var failures = new Dictionary<string, string>();
		void Try( string path, string mutation, byte[] data )
		{
			try
			{
				Parse( extension, data );
			}
			catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException or FileNotFoundException )
			{
				// A model naming a file the package doesn't have is reported as missing, as an intact one would be
			}
			catch ( Exception e )
			{
				// Keyed by the reader's frame that threw, not the runtime's throw helper
				var frame = new System.Diagnostics.StackTrace( e, true ).GetFrames()
					.FirstOrDefault( x => x.GetMethod()?.DeclaringType?.Namespace?.StartsWith( "Borealis" ) == true );
				var key = $"{e.GetType().Name} in {frame?.GetMethod()?.DeclaringType?.Name}.{frame?.GetMethod()?.Name}:{frame?.GetFileLineNumber()}";
				failures.TryAdd( key, $"{Path.GetFileName( path )} {mutation}: {e.Message}" );
			}
		}

		foreach ( var (path, original) in Samples( folder, extension, 6 ) )
		{
			// Every length through the header and block table, then spread over the rest
			for ( int length = 0; length < original.Length; length += length < 256 ? 1 : Math.Max( original.Length / 128, 1 ) )
				Try( path, $"cut to {length}", original.AsSpan( 0, length ).ToArray() );

			var random = new Random( path.Length );
			int[] awkward = [-1, -12, int.MinValue, int.MaxValue, int.MaxValue - 3, 0x7FFFFFF0, 0x10000, 1 << 30];
			for ( int i = 0; i < 600; i++ )
			{
				var data = (byte[])original.Clone();
				string mutation;
				if ( i % 2 == 0 )
				{
					// A field of the header, block table or a block's own header made negative or huge
					var at = random.Next( Math.Min( data.Length, 1024 ) / 4 ) * 4;
					var value = awkward[random.Next( awkward.Length )];
					BinaryPrimitives.WriteInt32LittleEndian( data.AsSpan( at ), value );
					mutation = $"int {value} at {at}";
				}
				else
				{
					var at = random.Next( data.Length );
					var value = (byte)random.Next( 256 );
					data[at] = value;
					mutation = $"byte {value} at {at}";
				}

				Try( path, mutation, data );
			}
		}

		foreach ( var (key, example) in failures ) Console.WriteLine( $"{key}: {example}" );
		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures.Select( x => $"{x.Key}: {x.Value}" ) ) );
	}

	[TestMethod, Timeout( 300_000 )]
	public void CorruptTexturesAreRejected() => Fuzz( "materials", ".vtex_c" );

	[TestMethod, Timeout( 300_000 )]
	public void CorruptMaterialsAreRejected() => Fuzz( "materials", ".vmat_c" );

	[TestMethod, Timeout( 300_000 )]
	public void CorruptModelsAreRejected() => Fuzz( "models", ".vmdl_c" );

	[TestMethod, Timeout( 300_000 )]
	public void CorruptMeshesAreRejected() => Fuzz( "models", ".vmesh_c" );

	[TestMethod, Timeout( 300_000 )]
	public void CorruptPhysicsIsRejected() => Fuzz( "models", ".vphys_c" );

	[TestMethod, Timeout( 300_000 )]
	public void CorruptSoundsAreRejected() => Fuzz( "sounds", ".vsnd_c" );

	/// <summary>A resource of one block, <c>DATA</c>, of four bytes.</summary>
	static byte[] OneBlock()
	{
		var data = new byte[32];
		BinaryPrimitives.WriteUInt32LittleEndian( data, 32 );
		BinaryPrimitives.WriteUInt16LittleEndian( data.AsSpan( 4 ), 12 );
		BinaryPrimitives.WriteInt32LittleEndian( data.AsSpan( 8 ), 8 ); // the table at 16
		BinaryPrimitives.WriteInt32LittleEndian( data.AsSpan( 12 ), 1 );
		"DATA"u8.CopyTo( data.AsSpan( 16 ) );
		BinaryPrimitives.WriteInt32LittleEndian( data.AsSpan( 20 ), 8 ); // the block at 28
		BinaryPrimitives.WriteInt32LittleEndian( data.AsSpan( 24 ), 4 );
		return data;
	}

	[TestMethod]
	public void NegativeBlockCountsAndSizesAreRejected()
	{
		var good = OneBlock();
		Assert.AreEqual( (28, 4), ResourceFile.Read( good ).Find( "DATA" ) );
		Assert.AreEqual( (32, 28, 4), ResourceFile.FindBlock( good, "DATA"u8 ) );

		void Rejected( int at, int value )
		{
			var bad = OneBlock();
			BinaryPrimitives.WriteInt32LittleEndian( bad.AsSpan( at ), value );
			Assert.ThrowsException<InvalidDataException>( () => ResourceFile.Read( bad ), $"{value} at {at}" );
			Assert.ThrowsException<InvalidDataException>( () => ResourceFile.FindBlock( bad, "DATA"u8 ), $"{value} at {at}" );
		}

		Rejected( 12, -1 );                 // the block count
		Rejected( 24, -4 );                 // a block's size
		Rejected( 24, int.MaxValue );
		Rejected( 20, int.MaxValue );       // a block's offset, overflowing
		Rejected( 20, int.MinValue );
		Rejected( 8, int.MaxValue );        // the table's offset, overflowing
		Rejected( 8, -100 );
		Rejected( 0, -1 );                  // a header size past int
	}

	[TestMethod]
	public void ReaderPositionsAndCountsCantRunPastTheEnd()
	{
		var reader = new ByteReader( new byte[16], 8 );
		Assert.ThrowsException<InvalidDataException>( () => reader.Position = -1 );
		Assert.ThrowsException<InvalidDataException>( () => reader.Position = 17 );
		Assert.AreEqual( 8, reader.Position );

		// Position + count overflowed and passed the check
		Assert.ThrowsException<InvalidDataException>( () => reader.Skip( int.MaxValue ) );
		Assert.ThrowsException<InvalidDataException>( () => reader.Bytes( 9 ) );
		Assert.AreEqual( 8, reader.Bytes( 8 ).Length );
		Assert.AreEqual( 0, reader.Remaining );

		Assert.ThrowsException<InvalidDataException>( () => new ByteReader( new byte[4], 0, 5 ) );
		Assert.ThrowsException<InvalidDataException>( () => new ByteReader( new byte[4], 5 ) );
		Assert.ThrowsException<InvalidDataException>( () => new ByteReader( new byte[4], -1 ) );
		Assert.ThrowsException<InvalidDataException>( () => new ByteReader( [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF] ).CompactCount() );
	}
}
