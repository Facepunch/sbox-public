using Sandbox.Animation;
using Sandbox.Resources;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ResourceTests;

[TestClass]
public class BinaryKeyValuesBoundsTests
{
	const int HeaderSize = 64;
	const int FlagLz4 = 1;
	const uint EndMarker = 0xFFEEDD00;

	string _assetsPath;
	string _folder;
	readonly List<Resource> _resources = [];

	[TestInitialize]
	public void Initialize()
	{
		Project.Clear();
		var project = Project.AddFromFile( "unittest/addons/resources/.sbproj" );
		_assetsPath = project.GetAssetsPath();
		_folder = $"kv3_bounds_{Guid.NewGuid():N}";
		Directory.CreateDirectory( Path.Combine( _assetsPath, _folder ) );
		NativeEngine.FullFileSystem.AddProjectPath( "unittest", _assetsPath.ToLowerInvariant() );
	}

	[TestCleanup]
	public void Cleanup()
	{
		foreach ( var resource in _resources )
		{
			Game.Resources.Unregister( resource );
			resource.Destroy();
		}

		Project.Clear();
		Directory.Delete( Path.Combine( _assetsPath, _folder ), true );
	}

	Skeleton Load( byte[] data )
	{
		var path = $"{_folder}/{Guid.NewGuid():N}.skel";
		var writer = new ResourceWriter { ResourceVersion = 0 };
		writer.SetDataBlock( data );
		File.WriteAllBytes( Path.Combine( _assetsPath, path ) + "_c", writer.ToArray() );
		Game.Resources.RegisterPath( path );

		var skeleton = Skeleton.Load( path );
		if ( skeleton is not null ) _resources.Add( skeleton );
		return skeleton;
	}

	static bool Rejected( Skeleton skeleton ) => skeleton is null || skeleton.IsError;

	static byte[] Literals( byte[] data )
	{
		var block = new List<byte> { (byte)(Math.Min( data.Length, 15 ) << 4) };
		if ( data.Length >= 15 )
		{
			var rest = data.Length - 15;
			for ( ; rest >= 255; rest -= 255 ) block.Add( 255 );
			block.Add( (byte)rest );
		}

		block.AddRange( data );
		return block.ToArray();
	}

	static byte[] Decompress( ReadOnlySpan<byte> block, int size )
	{
		var output = new byte[size];
		int ip = 0, op = 0;
		while ( ip < block.Length )
		{
			var token = block[ip++];
			var literals = token >> 4;
			if ( literals == 15 )
			{
				byte more;
				do { more = block[ip++]; literals += more; } while ( more == 255 );
			}

			block.Slice( ip, literals ).CopyTo( output.AsSpan( op ) );
			ip += literals;
			op += literals;
			if ( ip >= block.Length ) break;

			var offset = block[ip] | block[ip + 1] << 8;
			ip += 2;
			var match = token & 15;
			if ( match == 15 )
			{
				byte more;
				do { more = block[ip++]; match += more; } while ( more == 255 );
			}

			for ( match += 4; match > 0; match--, op++ ) output[op] = output[op - offset];
		}

		Assert.AreEqual( size, op );
		return output;
	}

	// The values of a compiled skeleton with no blobs, without the end marker that follows them
	static byte[] SkeletonValues( out byte[] header )
	{
		var file = AnimationResourceGuidTests.CompileData( AnimationResourceGuidTests.SkeletonData() );
		header = file[..HeaderSize];
		Assert.AreEqual( 0x4B563302u, BitConverter.ToUInt32( header, 0 ) );

		var flags = BitConverter.ToInt32( header, 20 );
		var size = BitConverter.ToInt32( header, 48 );
		var compressedSize = BitConverter.ToInt32( header, 52 );
		Assert.AreEqual( 0, BitConverter.ToInt32( header, 56 ) );

		var data = (flags & FlagLz4) != 0
			? Decompress( file.AsSpan( HeaderSize, compressedSize ), size )
			: file[HeaderSize..(HeaderSize + size)];

		Assert.AreEqual( EndMarker, BitConverter.ToUInt32( data, data.Length - 4 ) );
		return data[..^4];
	}

	// A skeleton with one extra blob, stored as a single frame that holds frameBytes
	static byte[] WithBlob( int blobSize, int frameBytes, Action<byte[]> patchHeader = null )
	{
		var values = SkeletonValues( out var header );
		var frame = Literals( Enumerable.Repeat( (byte)0x41, frameBytes ).ToArray() );

		var data = new MemoryStream();
		using var d = new BinaryWriter( data );
		d.Write( values );
		d.Write( blobSize );
		d.Write( EndMarker );
		d.Write( (ushort)frame.Length );
		var compressed = Literals( data.ToArray() );

		BitConverter.TryWriteBytes( header.AsSpan( 20 ), FlagLz4 );
		BitConverter.TryWriteBytes( header.AsSpan( 26 ), (ushort)16384 );
		BitConverter.TryWriteBytes( header.AsSpan( 48 ), (int)data.Length );
		BitConverter.TryWriteBytes( header.AsSpan( 52 ), compressed.Length );
		BitConverter.TryWriteBytes( header.AsSpan( 56 ), 1 );
		BitConverter.TryWriteBytes( header.AsSpan( 60 ), blobSize );
		patchHeader?.Invoke( header );

		var file = new MemoryStream();
		using var f = new BinaryWriter( file );
		f.Write( header );
		f.Write( compressed );
		f.Write( frame );
		f.Write( EndMarker );
		return file.ToArray();
	}

	[TestMethod]
	public void BlobFilledByItsFrameLoads()
	{
		Assert.IsFalse( Rejected( Load( WithBlob( 8, 8 ) ) ) );
	}

	[TestMethod]
	public void FrameLargerThanItsBlobIsRejected()
	{
		// One byte over stays inside the smallest heap block
		Assert.IsTrue( Rejected( Load( WithBlob( 1, 2 ) ) ) );
	}

	[TestMethod]
	public void ValueSectionsLargerThanTheDataAreRejected()
	{
		var oneByteValues = WithBlob( 8, 8, header => BitConverter.TryWriteBytes( header.AsSpan( 28 ), 0x40000000 ) );
		var eightByteValues = WithBlob( 8, 8, header => BitConverter.TryWriteBytes( header.AsSpan( 36 ), 0x40000000 ) );

		Assert.IsTrue( Rejected( Load( oneByteValues ) ) );
		Assert.IsTrue( Rejected( Load( eightByteValues ) ) );
	}

	[TestMethod]
	public void MoreBlobsThanSizesIsRejected()
	{
		Assert.IsTrue( Rejected( Load( WithBlob( 8, 8, header => BitConverter.TryWriteBytes( header.AsSpan( 56 ), 0x7FFFFFFF ) ) ) ) );
	}
}
