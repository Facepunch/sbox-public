using Editor.RectEditor;

namespace EditorTests;

[TestClass]
public class HotspotTests
{
	static RectAssetData Layout( params RectAssetData.Subrect[] rects ) => new()
	{
		RectangleSets = [new() { Rectangles = [.. rects] }]
	};

	[TestMethod]
	public void MissingOrInvalidRectanglesDoNotFitTheWholeSheet()
	{
		var layout = Layout( null, new(), new() { Min = [1, 0], Max = [1, 500] }, new() { Min = [0], Max = [20] } );
		Assert.IsFalse( layout.TryFindSubrect( 32, 128, 0, 1, false, out _ ) );
	}

	[TestMethod]
	public void CyclesBetweenEquallyGoodMatchesAndIgnoresMalformedEntries()
	{
		var layout = Layout(
			new() { Min = [0, 0], Max = [32768, 32768] },
			new() { Min = [0, 0], Max = [8192, 8192] },
			null,
			new() { Min = [8192, 0], Max = [16384, 8192] } );

		Assert.IsTrue( layout.TryFindSubrect( 32, 128, 0, 1, false, out var first ) );
		Assert.AreEqual( new Vector2( 0.25f ), first.Max );
		Assert.IsTrue( layout.TryFindSubrect( 32, 128, first.Min, first.Max, false, out var second ) );
		Assert.AreEqual( new Vector2( 0.5f, 0.25f ), second.Max );
		Assert.IsTrue( layout.TryFindSubrect( 32, 128, second.Min, second.Max, false, out var third ) );
		Assert.AreEqual( first, third );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void TiledStripsCycleDespiteOffsetAndRepeatCount( bool vertical )
	{
		int[] Point( int u, int v ) => vertical ? [v, u] : [u, v];
		Vector2 Uv( float u, float v ) => vertical ? new( v, u ) : new( u, v );

		var layout = Layout(
			new() { Min = Point( 0, 8192 ), Max = Point( 32768, 16384 ), Properties = new() { AllowTiling = true } },
			new() { Min = Point( 0, 16384 ), Max = Point( 32768, 24576 ), Properties = new() { AllowTiling = true } } );

		var min = Uv( 0.37f, 0.25f );
		var max = Uv( 2.62f, 0.5f );
		Assert.IsTrue( layout.TryFindSubrect( 32, 128, min, max, true, out var next ) );
		Assert.AreEqual( Uv( 0, 0.5f ), next.Min );
		Assert.IsTrue( layout.TryFindSubrect( 32, 128, min, max, false, out var fixedRect ) );
		Assert.AreEqual( Uv( 0, 0.25f ), fixedRect.Min );

		layout.RectangleSets[0].Rectangles[0].Properties.AllowTiling = false;
		Assert.IsTrue( layout.TryFindSubrect( 32, 128, min, max, true, out var disallowed ) );
		Assert.AreEqual( fixedRect, disallowed );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void LongFacesChooseTheTiledStripWithMatchingThickness( bool vertical )
	{
		int[] Point( int u, int v ) => vertical ? [v, u] : [u, v];
		var layout = Layout(
			new() { Min = Point( 0, 0 ), Max = Point( 32768, 4096 ), Properties = new() { AllowTiling = true } },
			new() { Min = Point( 0, 8192 ), Max = Point( 32768, 16384 ), Properties = new() { AllowTiling = true } } );

		var size = vertical ? new Vector2( 32, 384 ) : new Vector2( 384, 32 );
		Assert.IsTrue( layout.TryFindSubrect( size, 128, 0, 1, true, out var strip ) );
		Assert.AreEqual( vertical ? 0.25f : 0f, strip.Min.x );
		Assert.AreEqual( vertical ? 0f : 0.25f, strip.Min.y );
	}

	[TestMethod]
	public void MatchesNonSquareMaterialsInWorldUnitsAndRespectsRotationAndTiling()
	{
		var rect = new RectAssetData.Subrect { Min = [0, 0], Max = [32768, 8192], Properties = new() { AllowTiling = true } };
		var layout = Layout( rect );
		var size = new Vector2( 16, 128 );
		var mapping = new Vector2( 128, 64 );
		Assert.IsTrue( layout.TryFindSubrect( size, mapping, 0, 1, true, out var fixedRect ) );
		Assert.IsFalse( fixedRect.Rotated );
		rect.Properties.AllowRotation = true;
		Assert.IsTrue( layout.TryFindSubrect( size, mapping, 0, 1, true, out var rotated ) );
		Assert.IsTrue( rotated.Rotated );
		Assert.IsTrue( rotated.Tiling );
	}

	[TestMethod]
	public void SubUnitFacesAndThinStripsStillMatchButDegenerateIslandsDoNot()
	{
		var layout = Layout( new RectAssetData.Subrect { Min = [0, 0], Max = [32768, 16] } );
		Assert.IsTrue( layout.TryFindSubrect( new Vector2( 2, 0.1f ), 64, 0, 1, false, out var rect ) );
		Assert.AreEqual( 16f / 32768, rect.Max.y );
		Assert.IsFalse( layout.TryFindSubrect( new Vector2( 2, 0 ), 64, 0, 1, false, out _ ) );
		Assert.IsFalse( layout.TryFindSubrect( new Vector2( float.NaN, 2 ), 64, 0, 1, false, out _ ) );
	}
}
