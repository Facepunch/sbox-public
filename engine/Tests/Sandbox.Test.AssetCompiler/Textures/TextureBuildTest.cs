using System.Text;
using Borealis.Source2.Materials;
using Borealis.Source2.Resources;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Resources;
using Sandbox.AssetCompiler.Textures;

namespace TestAssetCompiler.Textures;

[TestClass]
public class TextureBuildTest
{
	static readonly FloatImage photo = Pictures.Photo( 64, 32 );

	/// <summary>Settings for a texture of one picture.</summary>
	static TextureSettings Settings( string format, string mips = "Box", string file = "a.tga", string space = "linear" )
	{
		var settings = new TextureSettings { Format = format };
		settings.Inputs.Add( new() { Name = "in", File = file, ColorSpace = space } );
		settings.Channels.Add( new() { From = "rgba", To = "rgba", ColorSpace = space, Mips = new( mips ), Inputs = { "in" } } );
		return settings;
	}

	static TestContent Content( FloatImage picture = null )
	{
		var content = new TestContent();
		content.Write( "a.tga", Pictures.Tga( picture ?? photo ) );
		return content;
	}

	static byte[] Make( TestContent content, TextureSettings settings )
	{
		var session = content.Compile( content.Write( "t.vtex", settings.Write() ) );
		Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
		return session.Outputs[^1].Data;
	}

	static TextureFile Build( TestContent content, TextureSettings settings ) => TextureFile.Read( Make( content, settings ) );

	static string Fails( TestContent content, TextureSettings settings )
	{
		var session = content.Compile( content.Write( "t.vtex", settings.Write() ) );
		Assert.IsTrue( session.Failed );
		return string.Join( "\n", session.Messages.Select( x => x.Text ) );
	}

	static TextureResource.Flag Flags( byte[] file ) => (TextureResource.Flag)BitConverter.ToUInt16( file, ResourceFile.Read( file ).Find( "DATA" ).Offset + 2 );

	static EditInfo Edit( byte[] file ) => EditInfo.Read( ResourceFile.Read( file ).Block( "REDI" ) );

	[TestMethod]
	public void SettingsSurviveBeingWritten()
	{
		var settings = Settings( "BC7", "HemiOctNormal", "pictures/a \"b\".png", "srgb" );
		settings.Inputs[0].Processors.Add( new( "Inverse", "x", new( 1, 2.5f, -3, 4 ) ) );
		settings.Inputs[0].Processors.Add( new( "None" ) );
		settings.Inputs.Add( new() { Name = "other", File = "[1 0 0 1]", Type = "CUBE", Suffix = "normal", PassThrough = true, SliceCount = 4, SliceWidth = 8, SliceHeight = 9 } );
		settings.Channels[0].Inputs.Add( "other" );
		(settings.Type, settings.ClearColor, settings.MinSize, settings.MaxSize, settings.Reduce) = ("CUBE", new( 0.25f, 0, 0, 1 ), 4, 512, 2);
		(settings.Clamp, settings.NoLod, settings.Hidden) = (new( 1, 0, 1 ), true, true);
		(settings.DisplayWidth, settings.DisplayHeight, settings.MotionVectorDistance) = (5, 6, 7);

		var text = settings.Write();
		var read = TextureSettings.Read( text );
		Assert.AreEqual( Encoding.UTF8.GetString( text ), Encoding.UTF8.GetString( read.Write() ) );
		Assert.AreEqual( "pictures/a \"b\".png", read.Inputs[0].File );
		Assert.AreEqual( new TextureProcessor( "Inverse", "x", new( 1, 2.5f, -3, 4 ) ), read.Inputs[0].Processors[0] );
		CollectionAssert.AreEqual( new[] { "in", "other" }, read.Channels[0].Inputs );
		Assert.AreEqual( 9, read.Inputs[1].SliceHeight );
		Assert.AreEqual( 7, read.MotionVectorDistance );
	}

	[TestMethod]
	public void UncompressedTexelsAreThePicture()
	{
		using var content = Content();
		var texture = Build( content, Settings( "RGBA8888" ) );
		Assert.AreEqual( (64, 32, 1, 7), (texture.Width, texture.Height, texture.Depth, texture.Mips) );
		CollectionAssert.AreEqual( Pictures.Bytes( photo ), texture.Mip( 0 ).ToArray() );

		// Box mips are the average of four texels
		var half = texture.Mip( 1 );
		for ( var i = 0; i < 32; i++ )
		{
			var sum = photo[1, i * 2] + photo[1, i * 2 + 1] + photo[1, i * 2 + 64] + photo[1, i * 2 + 65];
			Assert.AreEqual( sum / 4 * 255, half[i * 4 + 1], 1.1f );
		}
	}

	[TestMethod]
	[DataRow( "DXT1" )]
	[DataRow( "DXT5" )]
	[DataRow( "ATI1N" )]
	[DataRow( "ATI2N" )]
	[DataRow( "BC7" )]
	[DataRow( "BC6H" )]
	public void BlocksComeInMipsDownToOneBlock( string name )
	{
		using var content = Content( Pictures.Photo( 256, 128, true ) );
		var texture = Build( content, Settings( name ) );
		Assert.AreEqual( 6, texture.Mips );
		var format = TextureFormats.Parse( name );
		for ( var mip = 0; mip < 6; mip++ ) Assert.AreEqual( format.Bytes( 256 >> mip, 128 >> mip ), texture.Mip( mip ).Length );
		Assert.IsTrue( Pictures.Quality( Pictures.Photo( 256, 128, true ), ImageDecoder.Decode( texture.Mip( 0 ).ToArray(), 256, 128, 1, format ), "r" ) > 30 );
	}

	[TestMethod]
	public void ReflectivityIsTheAverageInLinearLight()
	{
		using var content = Content( Pictures.Make( 16, 16, ( x, _ ) => (x < 8 ? 1 : 0, 0.5, 0, 1) ) );
		var header = TextureHeader.Read( Make( content, Settings( "DXT1", space: "srgb" ) ) );
		Assert.AreEqual( 0.5f, header.AverageColor.X, 0.01f );
		Assert.AreEqual( 0.2158f, header.AverageColor.Y, 0.01f );
	}

	[TestMethod]
	public void OpaqueDxt5IsStoredAsDxt1()
	{
		using var content = Content();
		Assert.AreEqual( TextureFormat.Dxt1.Id, Build( content, Settings( "DXT5" ) ).SourceFormat );
		using var other = Content( Pictures.Photo( 64, 32, true ) );
		Assert.AreEqual( TextureFormat.Dxt5.Id, Build( other, Settings( "DXT5" ) ).SourceFormat );
	}

	[TestMethod]
	public void ChannelsComeFromSeveralPictures()
	{
		using var content = Content();
		content.Write( "b.tga", Pictures.Tga( Pictures.Make( 128, 64, ( x, y ) => (x / 127.0, y / 63.0, 0, 1) ) ) );
		var settings = Settings( "RGBA8888" );
		settings.Inputs.Add( new() { Name = "b", File = "b.tga", ColorSpace = "linear" } );
		settings.Channels[0] = new() { From = "rg", To = "rg", ColorSpace = "linear", Mips = new( "Box" ), Inputs = { "in" } };
		settings.Channels.Add( new() { From = "r", To = "a", ColorSpace = "linear", Mips = new( "Box" ), Inputs = { "b" } } );
		settings.ClearColor = new( 1, 1, 0.2f, 1 );

		// It's as large as the largest of them, and what nothing writes is the clear color
		var texture = Build( content, settings );
		Assert.AreEqual( (128, 64), (texture.Width, texture.Height) );
		var texels = texture.Mip( 0 );
		Assert.AreEqual( 51, texels[2] );
		Assert.AreEqual( 100, texels[100 * 4 + 3] * 127 / 255.0, 1 );
	}

	[TestMethod]
	public void SizesAreLimited()
	{
		using var content = Content( Pictures.Photo( 256, 128 ) );
		var settings = Settings( "RGBA8888" );
		(settings.MaxSize, settings.MinSize) = (64, 8);
		var texture = Build( content, settings );
		Assert.AreEqual( (64, 32, 3), (texture.Width, texture.Height, texture.Mips) );

		settings = Settings( "RGBA8888" );
		settings.Reduce = 4;
		Assert.AreEqual( 64, Build( content, settings ).Width );

		foreach ( var (name, width) in new[] { ("maxcompiledtextureres", 32), ("maxmipsize", 32) } )
		{
			var session = new CompileSession( new CompileOptions { Mounts = content.Mounts, Arguments = new Dictionary<string, string> { [name] = "32" } } );
			session.Compile( content.Write( "t.vtex", Settings( "DXT1" ).Write() ) );
			Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
			Assert.AreEqual( width, TextureFile.Read( session.Outputs[^1].Data ).Width, name );
		}
	}

	static byte[] Make( TestContent content, TextureSettings settings, string argument )
	{
		var session = new CompileSession( new CompileOptions { Mounts = content.Mounts, Arguments = new Dictionary<string, string> { [argument] = "1" } } );
		session.Compile( content.Write( "t.vtex", settings.Write() ) );
		Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
		return session.Outputs[^1].Data;
	}

	[TestMethod]
	public void CanBeCompiledFaster()
	{
		// Large enough that compressing it saves something
		using var content = Content( Pictures.Photo( 512, 512, noise: 0.02 ) );
		var best = Make( content, Settings( "ATI1N" ) );
		var plain = Make( content, Settings( "ATI1N" ), "disableTextureRdo" );
		var fast = Make( content, Settings( "ATI1N" ), "fast" );
		Assert.IsTrue( best.Length < plain.Length, $"{best.Length} and {plain.Length} bytes" );
		CollectionAssert.AreNotEqual( plain, fast );
		Assert.AreEqual( TextureFile.Read( best ).Mips, TextureFile.Read( fast ).Mips );
	}

	[TestMethod]
	public void MetaFilesChangeTextures()
	{
		using var content = Content( Pictures.Photo( 256, 128 ) );
		content.Write( "a.tga.meta", """{ "clampu": 1, "maxres": 128, "nocompress": true, "nolod": 1 }""" );
		var file = Make( content, Settings( "DXT1" ) );
		var texture = TextureFile.Read( file );
		Assert.AreEqual( (128, TextureFormat.Rgba8888.Id), (texture.Width, (byte)texture.SourceFormat) );
		Assert.AreEqual( TextureResource.Flag.ClampS | TextureResource.Flag.NoLod, Flags( file ) );
	}

	[TestMethod]
	public void DependsOnPicturesAndTheirMeta()
	{
		using var content = Content();
		var inputs = Edit( Make( content, Settings( "DXT1" ) ) ).Inputs;
		Assert.IsTrue( inputs.Any( x => x.Path == "a.tga" ) );
		Assert.IsTrue( inputs.Any( x => x.Path == "a.tga.meta" ) );
	}

	[TestMethod]
	public void OtherSizesHaveNoStreamingOfBlocks()
	{
		using var content = Content( Pictures.Photo( 48, 20 ) );
		Assert.IsTrue( Flags( Make( content, Settings( "DXT1" ) ) ).HasFlag( TextureResource.Flag.NoLod ) );
		Assert.IsFalse( Flags( Make( content, Settings( "RGBA8888" ) ) ).HasFlag( TextureResource.Flag.NoLod ) );
	}

	[TestMethod]
	public void FillingShowsOnlyThePicture()
	{
		using var content = Content( Pictures.Photo( 50, 20 ) );
		var settings = Settings( "RGBA8888" );
		settings.Inputs[0].Processors.Add( new( "FillToPowerOfTwo" ) );
		var file = Make( content, settings );
		Assert.AreEqual( (64, 32), (TextureFile.Read( file ).Width, TextureFile.Read( file ).Height) );
		var resource = TextureHeader.Read( file );
		Assert.AreEqual( 64, resource.Width );
		CollectionAssert.AreEqual( new[] { 50, 20 }, DisplaySize( file ) );
	}

	/// <summary>The part of a texture that shows, from its extra data.</summary>
	static int[] DisplaySize( byte[] file ) => Extra( file, 3 ) is > 0 and var at ? [BitConverter.ToUInt16( file, at + 2 ), BitConverter.ToUInt16( file, at + 4 )] : null;

	/// <summary>Where a kind of extra data starts in a texture's file, or 0.</summary>
	static int Extra( byte[] file, int kind )
	{
		var data = ResourceFile.Read( file ).Find( "DATA" ).Offset;
		var extras = data + 32 + BitConverter.ToInt32( file, data + 32 );
		for ( var at = extras; at < extras + BitConverter.ToInt32( file, data + 36 ) * 12; at += 12 )
		{
			if ( BitConverter.ToInt32( file, at ) == kind ) return at + 4 + BitConverter.ToInt32( file, at + 4 );
		}
		return 0;
	}

	[TestMethod]
	public void CubesHaveSixFaces()
	{
		// A strip whose faces are each one color
		using var content = Content( Pictures.Make( 96, 16, ( x, _ ) => (x / 16 / 5.0, 0, 0, 1) ) );
		var settings = Settings( "RGBA8888", "None" );
		settings.Type = settings.Inputs[0].Type = "CUBE";
		var file = Make( content, settings );
		var texture = TextureFile.Read( file );
		Assert.AreEqual( (16, 16, 6), (texture.Width, texture.Height, texture.Slices) );
		Assert.AreEqual( TextureResource.Flag.Cube, Flags( file ) );
		for ( var face = 0; face < 6; face++ ) Assert.AreEqual( face * 51, texture.Mip( 0 )[face * 16 * 16 * 4] );

		settings.Inputs[0].File = "b.tga";
		content.Write( "b.tga", Pictures.Tga( Pictures.Photo( 50, 20 ) ) );
		StringAssert.Contains( Fails( content, settings ), "cube" );
	}

	[TestMethod]
	public void VolumesComeFromSlices()
	{
		using var content = new TestContent();
		for ( var z = 0; z < 4; z++ ) content.Write( $"smoke_z{z:000}.tga", Pictures.Tga( Pictures.Make( 8, 8, ( _, _ ) => (z / 3.0, 0, 0, 1) ) ) );
		var settings = Settings( "RGBA8888", file: "smoke_z000.tga" );
		settings.Type = "3D";
		var texture = Build( content, settings );
		Assert.AreEqual( (8, 8, 4, 4), (texture.Width, texture.Height, texture.Depth, texture.Mips) );
		Assert.AreEqual( 170, texture.Mip( 0 )[2 * 8 * 8 * 4] );
		Assert.AreEqual( 42, texture.Mip( 1 )[0], 1 );

		// Or a flat picture of all of them
		content.Write( "a.tga", Pictures.Tga( Pictures.Make( 32, 8, ( x, _ ) => (x / 8 / 3.0, 0, 0, 1) ) ) );
		settings.Inputs[0].File = "a.tga";
		(settings.Inputs[0].SliceCount, settings.Inputs[0].SliceWidth, settings.Inputs[0].SliceHeight) = (4, 8, 8);
		CollectionAssert.AreEqual( texture.Mip( 0 ).ToArray(), Build( content, settings ).Mip( 0 ).ToArray() );
	}

	/// <summary>An array's layers are pictures of their own, which are there however small a mip is.</summary>
	[TestMethod]
	public void ArraysHaveEveryLayerInEachMip()
	{
		using var content = new TestContent();
		for ( var z = 0; z < 4; z++ ) content.Write( $"dirt_z{z:000}.tga", Pictures.Tga( Pictures.Make( 16, 8, ( _, _ ) => (z / 3.0, 0, 0, 1) ) ) );
		var settings = Settings( "RGBA8888", file: "dirt_z000.tga" );
		settings.Type = "2DARRAY";
		var file = Make( content, settings );
		Assert.AreEqual( TextureResource.Flag.Array, Flags( file ) );
		static void Check( TextureFile texture, int width, int mips )
		{
			Assert.AreEqual( (width, width / 2, 4, mips), (texture.Width, texture.Height, texture.Slices, texture.Mips) );
			for ( var mip = 0; mip < mips; mip++ )
			{
				var size = Math.Max( 1, width >> mip ) * Math.Max( 1, width / 2 >> mip ) * 4;
				Assert.AreEqual( size * 4, texture.Mip( mip ).Length );
				for ( var layer = 0; layer < 4; layer++ ) Assert.AreEqual( layer * 85, texture.Mip( mip )[layer * size] );
			}
		}
		Check( TextureFile.Read( file ), 16, 5 );

		// Being made smaller or larger doesn't change how many there are
		settings.Reduce = 2;
		Check( Build( content, settings ), 8, 4 );
		(settings.Reduce, settings.MaxSize) = (0, 2);
		Check( Build( content, settings ), 2, 2 );
		(settings.MaxSize, settings.MinSize) = (0, 16);
		Check( Build( content, settings ), 32, 1 );
	}

	[TestMethod]
	public void TexturesCanHaveOneDimension()
	{
		using var content = Content( Pictures.Make( 16, 1, ( x, _ ) => (x / 15.0, 0, 0, 1) ) );
		content.Write( "b.tga", Pictures.Tga( Pictures.Make( 1, 16, ( _, y ) => (y / 15.0, 0, 0, 1) ) ) );
		var settings = Settings( "RGBA8888" );
		settings.Type = "1D";
		var texture = Build( content, settings );
		Assert.AreEqual( (16, 1, 1, 5), (texture.Width, texture.Height, texture.Slices, texture.Mips) );
		Assert.AreEqual( 17 * 15, texture.Mip( 0 )[15 * 4] );
		settings.Inputs[0].File = "b.tga";
		Assert.AreEqual( (1, 16), (Build( content, settings ).Width, Build( content, settings ).Height) );

		using var other = Content();
		settings.Inputs[0].File = "a.tga";
		StringAssert.Contains( Fails( other, settings ), "64x32" );
	}

	[TestMethod]
	public void SaysWhenPicturesOfAnSvgAreLeftOut()
	{
		using var content = new TestContent();
		content.Write( "a.svg", """<svg xmlns="http://www.w3.org/2000/svg" width="8" height="8"><image href="b.png" width="8" height="8"/></svg>""" );
		var session = content.Compile( content.Write( "t.vtex", Settings( "RGBA8888", file: "a.svg" ).Write() ) );
		Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
		StringAssert.Contains( session.Messages.Single().Text, "a.svg" );
	}

	[TestMethod]
	public void SheetsSayWhereEachFrameIs()
	{
		using var content = new TestContent();
		content.Write( "a.tga", Pictures.Tga( Pictures.Make( 64, 32, ( x, _ ) => (x < 32 ? 1 : 0, 0, 0, 1) ) ) );
		content.Write( "b.tga", Pictures.Tga( Pictures.Make( 32, 32, ( _, _ ) => (0, 1, 0, 1) ) ) );
		var session = content.Compile( content.Write( "t.vtex", """
			{
				"Sequences": [
					{ "Source": "a.tga", "FlipBook": true, "Columns": 2, "Rows": 1, "Frames": 2, "IsLooping": true },
					{ "Source": "missing.tga" },
					{ "Source": "b.tga" }
				],
				"OutputFormat": "RGBA8888"
			}
			""" ) );
		Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
		StringAssert.Contains( session.Messages.Single().Text, "missing.tga" );
		var file = session.Outputs[^1].Data;
		var texture = TextureFile.Read( file );
		Assert.AreEqual( 64, Math.Max( texture.Width, texture.Height ) );
		Assert.AreEqual( 2, Edit( file ).Ints.Single( x => x.Name == "sheet_sequences" ).Value );
		Assert.AreEqual( 1, Edit( file ).Ints.Single( x => x.Name == "sheet_animations" ).Value );

		// The one that doesn't loop only has a frame, which shows for as long as any
		CollectionAssert.AreEqual( new[] { 2f, 1f }, SequenceTimes( file ) );

		// Every frame is there once
		var texels = texture.Mip( 0 ).ToArray().Chunk( 4 ).ToList();
		Assert.AreEqual( 32 * 32, texels.Count( x => x[0] == 255 ) );
		Assert.AreEqual( 32 * 32, texels.Count( x => x[1] == 255 ) );
	}

	/// <summary>How long each sequence of a sheet takes, from a texture's extra data.</summary>
	static float[] SequenceTimes( byte[] file )
	{
		var at = Extra( file, 2 );
		var sequences = at + BitConverter.ToInt32( file, at );
		return [.. Enumerable.Range( 0, BitConverter.ToInt32( file, at + 4 ) ).Select( i => BitConverter.ToSingle( file, sequences + i * 32 + 16 ) )];
	}

	/// <summary>Particles stop at the last frame of a sequence that doesn't loop, and get there as it starts.</summary>
	[TestMethod]
	public void TheLastFrameTakesNoTimeWithoutLooping()
	{
		using var content = new TestContent();
		content.Write( "a.tga", Pictures.Tga( photo ) );
		var session = content.Compile( content.Write( "t.vtex", """{ "Sequences": [{ "Source": "a.tga", "FlipBook": true, "Columns": 4, "Rows": 1 }], "OutputFormat": "RGBA8888" }""" ) );
		CollectionAssert.AreEqual( new[] { 3f }, SequenceTimes( session.Outputs[^1].Data ) );
	}

	/// <summary>The first and last texel across that a sheet says can be seen of its only frame.</summary>
	static (float First, float Last) Seen( byte[] file, int width )
	{
		int Follow( int at ) => at + BitConverter.ToInt32( file, at );
		var image = Follow( Follow( Follow( Extra( file, 2 ) ) + 8 ) + 4 );
		return (BitConverter.ToSingle( file, image ) * width - 0.5f, BitConverter.ToSingle( file, image + 8 ) * width - 0.5f);
	}

	/// <summary>Pictures of 16 bits often have a little alpha everywhere, which would make every particle as large as its frame.</summary>
	[TestMethod]
	public void FramesAreCroppedToWhatCanBeSeen()
	{
		(float, float) Crop( string name, byte[] picture )
		{
			using var content = new TestContent();
			content.Write( name, picture );
			var session = content.Compile( content.Write( "t.vtex", $$"""{ "Sequences": [{ "Source": "{{name}}" }], "OutputFormat": "RGBA8888" }""" ) );
			Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
			return Seen( session.Outputs[^1].Data, 8 );
		}

		static bool IsInside( int x ) => x is >= 2 and < 6;
		byte[] Png( byte high, byte low )
		{
			var row = Enumerable.Range( 0, 8 ).SelectMany( x => (byte[])[255, 255, 255, 255, 255, 255, IsInside( x ) ? (byte)255 : high, IsInside( x ) ? (byte)255 : low] );
			return Pictures.Png( 8, 8, 16, 6, [.. Enumerable.Repeat( row.Prepend( (byte)0 ), 8 ).SelectMany( x => x )] );
		}
		Assert.AreEqual( (2, 5), Crop( "a.png", Png( 0, 255 ) ) );
		Assert.AreEqual( (0, 7), Crop( "a.png", Png( 1, 0 ) ) );

		// What's in a float picture is meant
		byte[] Exr( double alpha ) => Pictures.Exr( Pictures.Make( 8, 8, ( x, _ ) => (1, 1, 1, IsInside( x ) ? 1 : alpha) ), "RGBA", false );
		Assert.AreEqual( (2, 5), Crop( "a.exr", Exr( 0 ) ) );
		Assert.AreEqual( (0, 7), Crop( "a.exr", Exr( 0.001 ) ) );
		Assert.AreEqual( (0, 7), Crop( "a.exr", Exr( -0.001 ) ) );
	}

	[TestMethod]
	public void SheetsWithoutPicturesAreEmpty()
	{
		using var content = new TestContent();
		var session = content.Compile( content.Write( "t.vtex", """{ "Sequences": [{ "Source": "missing.tga" }], "OutputFormat": "DXT5" }""" ) );
		Assert.IsFalse( session.Failed );
		Assert.AreEqual( 1, session.Messages.Count );
		Assert.AreEqual( 4, TextureFile.Read( session.Outputs[^1].Data ).Width );
		Assert.AreEqual( 0, SequenceTimes( session.Outputs[^1].Data ).Length );
	}

	[TestMethod]
	public void PicturesCanBeKeptAsTheirFile()
	{
		using var content = new TestContent();
		var png = Pictures.Png( 4, 4, 8, 0, [.. Enumerable.Repeat( (byte[])[0, 1, 2, 3, 4], 4 ).SelectMany( x => x )] );
		content.Write( "a.png", png );
		var settings = Settings( "RGBA8888", "None", "a.png" );
		settings.Inputs[0].PassThrough = true;
		var file = Make( content, settings );
		CollectionAssert.AreEqual( png, file[^png.Length..] );
		StringAssert.Contains( Fails( content, With( settings, x => x.Channels[0].Mips = new( "Box" ) ) ), "mips" );
	}

	static TextureSettings With( TextureSettings settings, Action<TextureSettings> change )
	{
		change( settings );
		return settings;
	}

	[TestMethod]
	public void SaysWhatIsWrong()
	{
		using var content = Content();
		StringAssert.Contains( Fails( content, Settings( "DXT1", file: "missing.tga" ) ), "missing.tga" );
		StringAssert.Contains( Fails( content, Settings( "DXT9" ) ), "DXT9" );
		StringAssert.Contains( Fails( content, Settings( "DXT1", "Sideways" ) ), "Sideways" );
		StringAssert.Contains( Fails( content, With( Settings( "DXT1" ), x => x.Channels[0].Inputs[0] = "nothing" ) ), "nothing" );
		StringAssert.Contains( Fails( content, With( Settings( "DXT1" ), x => x.Channels[0].To = "rgbx" ) ), "x" );
		StringAssert.Contains( Fails( content, With( Settings( "DXT1" ), x => x.Channels[0].To = "rg" ) ), "rg" );
		StringAssert.Contains( Fails( content, With( Settings( "DXT1" ), x => x.Type = "4D" ) ), "4D" );
		content.Write( "a.tga", "not a picture" );
		StringAssert.Contains( Fails( content, Settings( "DXT1" ) ), "a.tga" );
	}

	/// <summary>Stands in for a compiler that makes a texture from its own texels, as the model compiler does.</summary>
	sealed class TexelCompiler( FloatImage texels, string format ) : TypeCompiler
	{
		public override string Identifier => "TestTexels";
		public override string Extension => "texels";
		public override IReadOnlyList<(string, uint)> Versions => [("Test", 1)];
		public override void Compile( CompileContext context ) => context.Data.Write( Encoding.UTF8.GetBytes( Image.CompileChild( context, "made/atlas.vtex", texels, format ) ) );
	}

	[TestMethod]
	[DataRow( "RGBA32323232F" )]
	[DataRow( "RGBA8888" )]
	public void OtherCompilersCanGiveTexels( string format )
	{
		using var content = new TestContent();
		var texels = Pictures.Photo( 24, 12, true );
		var before = texels[0].ToArray();
		var session = content.Compile( content.Write( "a.texels", "" ), null, new TexelCompiler( texels, format ), new TextureCompiler() );
		Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
		CollectionAssert.AreEqual( before, texels[0] );

		var child = session.Outputs.Single( x => x.Path.Contains( "atlas" ) );
		var texture = TextureFile.Read( child.Data );
		Assert.AreEqual( (24, 12, 1), (texture.Width, texture.Height, texture.Mips) );
		if ( format == "RGBA8888" ) CollectionAssert.AreEqual( Pictures.Bytes( texels ), texture.Mip( 0 ).ToArray() );
		else Assert.AreEqual( texels[1, 30], BitConverter.ToSingle( texture.Mip( 0 )[(30 * 16 + 4)..] ) );
		Assert.AreEqual( "made/atlas.vtex", Encoding.UTF8.GetString( session.Outputs.Single( x => x != child ).Data[^15..] ) );
	}

	/// <summary>Reads a picture's colors, as a compiler that isn't for textures does.</summary>
	sealed class PictureCompiler : TypeCompiler
	{
		public override string Identifier => "TestPicture";
		public override string Extension => "picture";
		public override IReadOnlyList<(string, uint)> Versions => [("Test", 1)];
		public override void Compile( CompileContext context ) => context.Data.Write( BitConverter.GetBytes( Image.Load( context, "a.tga", ColorSpace.Linear )[0, 0] ) );
	}

	[TestMethod]
	public void OtherCompilersCanLoadPictures()
	{
		using var content = Content( Pictures.Make( 2, 2, ( _, _ ) => (0.2, 0, 0, 1) ) );
		content.Write( "a.tga.meta", """{ "brightness": 2 }""" );
		var file = content.Compile( content.Write( "a.picture", "" ), null, new PictureCompiler() ).Outputs[^1].Data;
		Assert.AreEqual( 0.4f, BitConverter.ToSingle( file, file.Length - 4 ), 1e-3f );
		CollectionAssert.AreEquivalent( new[] { "a.picture", "a.tga", "a.tga.meta" }, Edit( file ).Inputs.Select( x => x.Path ).ToArray() );
	}
}
