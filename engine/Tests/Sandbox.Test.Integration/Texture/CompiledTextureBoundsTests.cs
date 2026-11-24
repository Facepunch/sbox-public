using System;
using System.IO;

namespace TextureTests;

[TestClass]
public class CompiledTextureBoundsTests
{
	const int FormatRgba8888 = 4;
	const int ExtraSheet = 2;

	static string scratchName;
	static string scratchPath;

	[ClassInitialize]
	public static void CreateScratch( TestContext context )
	{
		scratchName = $"vtex_bounds_{Guid.NewGuid():N}";
		scratchPath = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core", scratchName );
		Directory.CreateDirectory( scratchPath );
	}

	[ClassCleanup]
	public static void DeleteScratch()
	{
		Directory.Delete( scratchPath, true );
	}

	static byte[] Compile( int format, int width, int height, int mips, int flags, byte[] bits, params (int Type, byte[] Data)[] extra )
	{
		var data = new MemoryStream();
		using var w = new BinaryWriter( data );
		w.Write( (ushort)1 );
		w.Write( (ushort)flags );
		for ( var i = 0; i < 4; i++ ) w.Write( 0f );
		w.Write( (ushort)width );
		w.Write( (ushort)height );
		w.Write( (ushort)1 );
		w.Write( (byte)format );
		w.Write( (byte)mips );
		w.Write( 0 );
		w.Write( extra.Length == 0 ? 0 : 8 );
		w.Write( extra.Length );

		var payload = 40 + extra.Length * 12;
		foreach ( var entry in extra )
		{
			w.Write( entry.Type );
			w.Write( payload - (int)data.Position );
			w.Write( entry.Data.Length );
			payload += entry.Data.Length;
		}

		foreach ( var entry in extra ) w.Write( entry.Data );

		var file = new MemoryStream();
		using var f = new BinaryWriter( file );
		f.Write( 28 + (int)data.Length );
		f.Write( (ushort)12 );
		f.Write( (ushort)1 );
		f.Write( 8 );
		f.Write( 1 );
		f.Write( "DATA"u8 );
		f.Write( 8 );
		f.Write( (int)data.Length );
		f.Write( data.ToArray() );
		f.Write( bits );
		return file.ToArray();
	}

	static Texture Load( byte[] file )
	{
		var name = $"{scratchName}/{Guid.NewGuid():N}";
		File.WriteAllBytes( Path.Combine( scratchPath, Path.GetFileName( name ) + ".vtex_c" ), file );
		return Texture.FromNative( NativeGlue.Resources.GetTexture( name + ".vtex", Guid.Empty ) );
	}

	static bool Rejected( Texture texture ) => texture is null || texture.IsError;

	// One sequence whose frames all show the same image
	static byte[] Sheet( int frames )
	{
		var data = new MemoryStream();
		using var w = new BinaryWriter( data );
		w.Write( 8 );
		w.Write( 1 );

		w.Write( 0 );
		w.Write( 0 );
		w.Write( 24 );
		w.Write( frames );
		w.Write( (float)frames );
		w.Write( 0 );
		w.Write( 0 );
		w.Write( 0 );

		var image = 40 + frames * 12;
		for ( var i = 0; i < frames; i++ )
		{
			w.Write( 1f );
			w.Write( image - (int)data.Position );
			w.Write( 1 );
		}

		foreach ( var uv in new[] { 0f, 0f, 1f, 1f, 0f, 0f, 1f, 1f } ) w.Write( uv );
		return data.ToArray();
	}

	[TestMethod]
	public void SheetLoads()
	{
		var texture = Load( Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, Sheet( 2 )) ) );

		Assert.IsFalse( Rejected( texture ) );
		Assert.AreEqual( 1, texture.SequenceCount );
		Assert.AreEqual( 2, texture.GetSequenceFrameCount( 0 ) );
		Assert.AreEqual( 1f, texture.SequenceData.w );
	}

	// Sequences of one frame each, all showing the same image
	static byte[] SheetOfSequences( int sequences )
	{
		var data = new MemoryStream();
		using var w = new BinaryWriter( data );
		w.Write( 8 );
		w.Write( sequences );

		var frames = 8 + sequences * 32;
		var image = frames + sequences * 12;

		for ( var i = 0; i < sequences; i++ )
		{
			w.Write( i );
			w.Write( 0 );
			w.Write( frames + i * 12 - (int)data.Position );
			w.Write( 1 );
			w.Write( 1f );
			w.Write( 0 );
			w.Write( 0 );
			w.Write( 0 );
		}

		for ( var i = 0; i < sequences; i++ )
		{
			w.Write( 1f );
			w.Write( image - (int)data.Position );
			w.Write( 1 );
		}

		foreach ( var uv in new[] { 0f, 0f, 1f, 1f, 0f, 0f, 1f, 1f } ) w.Write( uv );
		return data.ToArray();
	}

	[TestMethod]
	public void SheetWithManySequencesLoads()
	{
		var texture = Load( Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, SheetOfSequences( 300 )) ) );

		Assert.IsFalse( Rejected( texture ) );
		Assert.AreEqual( 300, texture.SequenceCount );
	}

	[TestMethod]
	public void SheetWithSparseSequenceIdsLoads()
	{
		var sheet = Sheet( 2 );
		BitConverter.TryWriteBytes( sheet.AsSpan( 8 ), 5 );
		var texture = Load( Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, sheet) ) );

		Assert.IsFalse( Rejected( texture ) );
	}

	[TestMethod]
	public void SheetSequenceIdPastTheLimitIsRejected()
	{
		var sheet = Sheet( 2 );
		BitConverter.TryWriteBytes( sheet.AsSpan( 8 ), 1 << 30 );
		var texture = Load( Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, sheet) ) );

		Assert.IsTrue( Rejected( texture ) );
	}

	[TestMethod]
	public void SheetWithMoreFramesThanTheSampleTableIsRejected()
	{
		var texture = Load( Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, Sheet( 1025 )) ) );

		Assert.IsTrue( Rejected( texture ) );
	}

	[TestMethod]
	public void SheetPointingOutsideItsBlockIsRejected()
	{
		var sheet = Sheet( 2 );
		BitConverter.TryWriteBytes( sheet.AsSpan( 16 ), sheet.Length + 4096 );
		var texture = Load( Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, sheet) ) );

		Assert.IsTrue( Rejected( texture ) );
	}

	[TestMethod]
	public void ExtraDataOutsideTheFileIsRejected()
	{
		var file = Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, Sheet( 2 )) );
		BitConverter.TryWriteBytes( file.AsSpan( 28 + 40 + 8 ), 1 << 20 );
		var texture = Load( file );

		Assert.IsTrue( Rejected( texture ) );
	}
}
