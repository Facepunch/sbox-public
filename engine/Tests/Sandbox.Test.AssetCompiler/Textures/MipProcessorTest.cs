using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Textures;

namespace TestAssetCompiler.Textures;

[TestClass]
public class MipProcessorTest
{
	static List<FloatImage> Mips( string algorithm, params FloatImage[] pictures ) =>
		MipProcessors.Run( new( algorithm ), [.. pictures.Select( x => (FloatImage[])[x] )], TextureOptions.None, _ => { } )[0];

	/// <summary>How much of a mask shows when it's drawn larger, so between its texels too.</summary>
	static float Covered( FloatImage image )
	{
		const int Steps = 8;
		var covered = 0;
		for ( var y = 0; y < (image.Height - 1) * Steps; y++ )
		{
			for ( var x = 0; x < (image.Width - 1) * Steps; x++ )
			{
				var (column, row) = (x / Steps, y / Steps);
				var (right, down) = ((x % Steps + 0.5f) / Steps, (y % Steps + 0.5f) / Steps);
				var above = float.Lerp( image[0, image.Index( column, row )], image[0, image.Index( column + 1, row )], right );
				var below = float.Lerp( image[0, image.Index( column, row + 1 )], image[0, image.Index( column + 1, row + 1 )], right );
				if ( float.Lerp( above, below, down ) >= 0.5f ) covered++;
			}
		}
		return covered / (float)((image.Width - 1) * (image.Height - 1) * Steps * Steps);
	}

	[TestMethod]
	public void MipsGoDownToOneTexel()
	{
		var mips = Mips( "Box", Pictures.Photo( 32, 8 ) );
		CollectionAssert.AreEqual( new[] { (32, 8), (16, 4), (8, 2), (4, 1), (2, 1), (1, 1) }, mips.Select( x => (x.Width, x.Height) ).ToArray() );
		Assert.AreEqual( mips[0].Average().Y, mips[^1][1, 0], 1e-5f );
		Assert.AreEqual( 3, Mips( "Box3", Pictures.Photo( 32, 8 ) ).Count );
		Assert.AreEqual( 1, Mips( "None", Pictures.Photo( 32, 8 ) ).Count );
	}

	[TestMethod]
	public void CutoutsKeepTheirCoverage()
	{
		// Lines of different widths, thin enough for averages to make them vanish
		var lines = Pictures.Make( 128, 128, ( x, _ ) => (x % 32 is 0 or 1 or 9 or 10 or 11 or 22 ? 1 : 0, 0, 0, 1) );
		var wanted = Covered( lines );
		var mips = Mips( "PreserveCoverage", lines );
		var averages = Mips( "Box", lines );
		for ( var i = 1; i < 4; i++ ) Assert.AreEqual( wanted, Covered( mips[i] ), 0.06f, $"mip {i}" );
		Assert.AreEqual( 0, Covered( averages[3] ) );
	}

	/// <summary>Coverage is measured between texels, and a single row has nothing between them.</summary>
	[TestMethod]
	public void SingleRowsAreAverages()
	{
		var mips = Mips( "PreserveCoverage", Pictures.Make( 32, 8, ( x, y ) => (x % 4 == 0 ? 1 : 0.1, 0, 0, 1) ) );
		for ( var i = mips.FindIndex( x => x.Height == 1 ); i < mips.Count; i++ ) Assert.AreEqual( mips[i - 1].Average().X, mips[i].Average().X, 1e-5f );
	}

	[TestMethod]
	public void SaysWhichSizesDontWork()
	{
		StringAssert.Contains( Assert.ThrowsException<CompileException>( () => Mips( "PreserveCoverage", Pictures.Photo( 12, 8 ) ) ).Message, "12x8" );
		StringAssert.Contains( Assert.ThrowsException<CompileException>( () => Mips( "MultiplyBox", Pictures.Photo( 8, 8 ) ) ).Message, "2" );
	}

	/// <summary>Colors of texels that can't be seen don't bleed into smaller mips.</summary>
	[TestMethod]
	public void HiddenColorsDontCount()
	{
		var color = Pictures.Make( 4, 4, ( x, _ ) => (x % 2 == 0 ? 1 : 0, 0, 0, 1) );
		var mask = Pictures.Make( 4, 4, ( x, _ ) => (x % 2 == 0 ? 1 : 0, 0, 0, 1) );
		Assert.AreEqual( 1, Mips( "AlphaWeighted", color, mask )[1][0, 0], 0.01f );
	}

	[TestMethod]
	public void NormalsPointTheSameWayOncePacked()
	{
		var mip = Mips( "HemiOctNormal", Pictures.Make( 8, 8, ( x, y ) => (0.5 + (x - 3.5) / 12, 0.5 + (y - 3.5) / 12, 1, 1) ) )[0];
		for ( var i = 0; i < 64; i++ )
		{
			// What shaders do to get them back
			var (a, b) = (mip[3, i] * 2 - 1, mip[1, i] * 2 - 1);
			var (x, y) = ((a + b) / 2, (a - b) / 2);
			var normal = System.Numerics.Vector3.Normalize( new( x, y, 1 - Math.Abs( x ) - Math.Abs( y ) ) );
			Assert.AreEqual( (i % 8 - 3.5f) / 6, normal.X, 1e-3f );
			Assert.AreEqual( (i / 8 - 3.5f) / 6, normal.Y, 1e-3f );
		}
	}

	/// <summary>A smaller mip of a bumpy surface looks rougher, one of a flat surface doesn't.</summary>
	[TestMethod]
	public void BumpsBecomeRoughness()
	{
		var gloss = Pictures.Make( 8, 8, ( _, _ ) => (0.8, 0.8, 0, 1) );
		var flat = Mips( "HemiOctIsoRoughness_RG_B", Pictures.Make( 8, 8, ( _, _ ) => (0.5, 0.5, 1, 1) ), gloss );
		var bumpy = Mips( "HemiOctIsoRoughness_RG_B", Pictures.Make( 8, 8, ( x, y ) => ((x + y) % 2 == 0 ? 0.3 : 0.7, 0.5, 1, 1) ), gloss );
		Assert.AreEqual( 0.2f, flat[0][2, 0], 1e-3f );
		Assert.AreEqual( 0.2f, flat[2][2, 0], 1e-3f );
		Assert.AreEqual( 0.2f, bumpy[0][2, 0], 1e-3f );
		Assert.IsTrue( bumpy[1][2, 0] > 0.25f );
	}

	[TestMethod]
	public void MipsCanSayHowLargeTheyAre()
	{
		CollectionAssert.AreEqual( new[] { 4 / 16f, 3 / 16f, 2 / 16f, 1 / 16f, 0 }, Mips( "MipWidth", Pictures.Photo( 16, 8 ) ).Select( x => x[0, 0] ).ToArray() );
	}

	[TestMethod]
	public void CubesGetBlurrierInSmallerMips()
	{
		static List<FloatImage>[] Blur( Func<int, FloatImage> face ) => MipProcessors.Run( new( "GGXCubeMapBlur" ), [[.. Enumerable.Range( 0, 6 ).Select( face )]], TextureOptions.None, _ => { } );

		// Light that's the same all around stays so
		foreach ( var texel in Blur( _ => Pictures.Make( 16, 16, ( _, _ ) => (1, 1, 1, 1) ) ).SelectMany( x => x ).SelectMany( x => x[0] ) ) Assert.AreEqual( 1, texel, 1e-3f );

		// What's left of stripes is less than averages leave of them
		static float Range( FloatImage image ) => image[0].Max() - image[0].Min();
		var stripes = Pictures.Make( 64, 64, ( x, _ ) => (x / 8 % 2, 0, 0, 1) );
		var blurred = Blur( _ => stripes.Clone() )[2];
		var averages = Mips( "Box", stripes );
		Assert.AreEqual( 1, Range( averages[3] ) );
		for ( var mip = 2; mip < 4; mip++ ) Assert.IsTrue( Range( blurred[mip] ) < 0.8f, $"mip {mip} has {Range( blurred[mip] )}" );
		Assert.IsTrue( Range( blurred[3] ) < Range( blurred[1] ) );
	}

	[TestMethod]
	public void MultipliesTwoPictures()
	{
		var made = Mips( "MultiplyNoMip", Pictures.Make( 4, 4, ( _, _ ) => (0.5, 1, 0, 1) ), Pictures.Make( 4, 4, ( _, _ ) => (0.5, 0.25, 1, 1) ) );
		Assert.AreEqual( 0.25f, made.Single()[0, 5], 1e-6f );
		Assert.AreEqual( 0.25f, made[0][1, 5], 1e-6f );
		Assert.AreEqual( 0, made[0][2, 5] );
	}
}
