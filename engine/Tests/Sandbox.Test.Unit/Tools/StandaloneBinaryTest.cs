using Editor;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Tools;

/// <summary>
/// The binary formats the standalone exporter writes, on images made here.
/// </summary>
[TestClass]
public class StandaloneBinaryTest
{
	private const string Manifest = "STANDALONE_MANIFEST";

	private string _path;

	[TestInitialize]
	public void Initialize() => _path = Path.Combine( Path.GetTempPath(), $"sbox-binary-{Guid.NewGuid():N}" );

	[TestCleanup]
	public void Cleanup() => File.Delete( _path );

	[TestMethod]
	public void AppendedDataIsRead()
	{
		var original = Elf();
		File.WriteAllBytes( _path, original );
		Assert.IsNull( StandaloneData.Read( _path ) );

		StandaloneData.Append( _path, new Dictionary<string, string> { ["a"] = "b" } );

		Assert.AreEqual( "b", StandaloneData.Read( _path )["a"] );
		CollectionAssert.AreEqual( original, File.ReadAllBytes( _path )[..original.Length] );
	}

	[TestMethod]
	[DataRow( 0 )]
	[DataRow( -1 )]
	[DataRow( int.MaxValue )]
	public void DataWithABadLengthIsNotData( int length )
	{
		var file = new byte[64];
		BinaryPrimitives.WriteInt32LittleEndian( file.AsSpan( 52 ), length );
		"SBOXGAME"u8.CopyTo( file.AsSpan( 56 ) );
		File.WriteAllBytes( _path, file );

		Assert.IsNull( StandaloneData.Read( _path ) );
	}

	[TestMethod]
	public void TruncatedDataIsNotData()
	{
		File.WriteAllBytes( _path, Elf() );
		StandaloneData.Append( _path, new Dictionary<string, string> { ["a"] = "b" } );
		File.WriteAllBytes( _path, File.ReadAllBytes( _path )[..^1] );

		Assert.IsNull( StandaloneData.Read( _path ) );
	}

	[TestMethod]
	public void ResourcesAreAdded()
	{
		var icon = new StandaloneExporter.PeImage.Resource( 3, null, 1, [1, 2, 3] );
		var image = StandaloneExporter.PeImage.WithResources( Pe(), [icon, new( 10, Manifest, 0, "data"u8.ToArray() )] );

		var resources = StandaloneExporter.PeImage.Read( image );
		Assert.AreEqual( 2, resources.Count );
		Assert.AreEqual( "data", Encoding.UTF8.GetString( resources.Single( x => x.Name == Manifest ).Data ) );
		CollectionAssert.AreEqual( icon.Data, resources.Single( x => x.Type == 3 ).Data );
	}

	[TestMethod]
	public void ElfIsPointedAtTheStandardLoader()
	{
		var image = Elf();
		StandaloneExporter.ElfImage.MakePortable( image );

		var loader = Encoding.ASCII.GetBytes( StandaloneExporter.ElfImage.Interpreter + "\0" );
		CollectionAssert.AreEqual( loader, image[176..(176 + loader.Length)] );
		Assert.AreEqual( 21, BinaryPrimitives.ReadInt64LittleEndian( image.AsSpan( 240 ) ), "RUNPATH should be gone" );
	}

	[TestMethod]
	[DataRow( 18, 183, DisplayName = "another architecture" )]
	[DataRow( 32, 100000, DisplayName = "program headers outside the file" )]
	[DataRow( 54, 32, DisplayName = "wrong program header size" )]
	[DataRow( 56, 5000, DisplayName = "too many program headers" )]
	[DataRow( 64, 1, DisplayName = "no interpreter" )]
	[DataRow( 72, 100000, DisplayName = "interpreter outside the file" )]
	[DataRow( 96, 4, DisplayName = "no room for the loader" )]
	[DataRow( 152, 100000, DisplayName = "dynamic section outside the file" )]
	public void BadElfIsRefusedUntouched( int at, int value )
	{
		var image = Elf();
		if ( at is 18 or 54 or 56 )
			BinaryPrimitives.WriteUInt16LittleEndian( image.AsSpan( at ), (ushort)value );
		else
			BinaryPrimitives.WriteInt32LittleEndian( image.AsSpan( at ), value );

		var before = image.ToArray();
		Assert.ThrowsException<InvalidDataException>( () => StandaloneExporter.ElfImage.MakePortable( image ) );
		CollectionAssert.AreEqual( before, image );
	}

	/// <summary>
	/// An x86-64 executable with an interpreter segment at 176 and a dynamic one, holding a RUNPATH, at 240.
	/// </summary>
	private static byte[] Elf()
	{
		var image = new byte[272];
		void U16( int at, ushort value ) => BinaryPrimitives.WriteUInt16LittleEndian( image.AsSpan( at ), value );
		void U64( int at, ulong value ) => BinaryPrimitives.WriteUInt64LittleEndian( image.AsSpan( at ), value );

		new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1 }.CopyTo( image, 0 );
		U16( 18, 62 );
		U64( 32, 64 );
		U16( 54, 56 );
		U16( 56, 2 );

		image[64] = 3; // PT_INTERP
		U64( 72, 176 );
		U64( 96, 64 );

		image[120] = 2; // PT_DYNAMIC
		U64( 128, 240 );
		U64( 152, 32 );

		U64( 240, 29 ); // DT_RUNPATH, then DT_NULL
		return image;
	}

	/// <summary>
	/// A 64-bit PE image with one section and no resources.
	/// </summary>
	private static byte[] Pe()
	{
		var image = new byte[0x600];
		void U16( int at, ushort value ) => BinaryPrimitives.WriteUInt16LittleEndian( image.AsSpan( at ), value );
		void U32( int at, uint value ) => BinaryPrimitives.WriteUInt32LittleEndian( image.AsSpan( at ), value );

		"MZ"u8.CopyTo( image );
		U32( 0x3C, 0x80 );
		"PE"u8.CopyTo( image.AsSpan( 0x80 ) );
		U16( 0x86, 1 );    // NumberOfSections
		U16( 0x94, 240 );  // SizeOfOptionalHeader
		U16( 0x98, 0x20B );
		U32( 0x98 + 32, 0x1000 ); // SectionAlignment
		U32( 0x98 + 36, 0x200 );  // FileAlignment
		U32( 0x98 + 60, 0x400 );  // SizeOfHeaders

		var section = 0x98 + 240;
		".text"u8.CopyTo( image.AsSpan( section ) );
		U32( section + 8, 0x200 );
		U32( section + 12, 0x1000 );
		U32( section + 16, 0x200 );
		U32( section + 20, 0x400 );
		return image;
	}
}
