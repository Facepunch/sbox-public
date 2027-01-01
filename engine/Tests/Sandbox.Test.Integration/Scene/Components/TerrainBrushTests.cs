using Editor.TerrainEditor;
using System;
using System.Linq;

namespace SceneTests.Components;

/// <summary>The terrain editor's brushes on a GPU: what each does to the maps, and that it stays inside the texels it says it touched.</summary>
[TestClass]
public class TerrainBrushTest
{
	const int Size = 128;
	const float Units = 100;
	const float Height = 1000;

	static readonly SculptMode[] HeightModes = [SculptMode.RaiseLower, SculptMode.Smooth, SculptMode.Noise];

	static void WithTerrain( Func<int, int, float> height, Action<Terrain, TerrainBrush> test )
	{
		TestGraphics.Require();

		var scene = new Scene();
		using var sceneScope = scene.Push();
		var storage = new TerrainStorage();
		storage.SetResolution( Size );
		storage.TerrainSize = Size * Units;
		storage.TerrainHeight = Height;
		for ( int y = 0; y < Size; y++ )
			for ( int x = 0; x < Size; x++ ) storage.HeightMap[y * Size + x] = Sample( height( x, y ) );

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;
		terrain.Enabled = true;

		using var white = Texture.Create( 32, 32, ImageFormat.I8 ).WithData( Enumerable.Repeat( (byte)255, 32 * 32 ).ToArray() ).Finish();
		using var brush = new TerrainBrush { Texture = white, Radius = 1000 };
		try
		{
			test( terrain, brush );
		}
		finally
		{
			go.Destroy();
			scene.ProcessDeletes();
		}
	}

	static ushort Sample( float worldHeight ) => (ushort)MathF.Round( worldHeight / Height * 65535 );
	static float World( ushort sample ) => sample / 65535f * Height;

	static Vector3 At( float x, float y ) => new( x * Units, y * Units, 0 );

	/// <summary>Read the edit back, checking that nothing outside its region changed.</summary>
	static ushort[] Heights( Terrain terrain, RectInt region )
	{
		var before = terrain.Storage.HeightMap.ToArray();
		var all = new RectInt( 0, 0, Size, Size );
		terrain.SyncCPUTexture( Terrain.SyncFlags.Height, all );

		var after = terrain.Storage.HeightMap.ToArray();
		for ( int i = 0; i < after.Length; i++ )
		{
			int x = i % Size, y = i / Size;
			if ( x < region.Left || x >= region.Right || y < region.Top || y >= region.Bottom )
				Assert.AreEqual( before[i], after[i], $"outside the region at {x},{y}" );
		}

		return after;
	}

	static CompactTerrainMaterial[] Control( Terrain terrain )
	{
		terrain.SyncCPUTexture( Terrain.SyncFlags.Control, new RectInt( 0, 0, Size, Size ) );
		return terrain.Storage.ControlMap.Select( x => new CompactTerrainMaterial( x ) ).ToArray();
	}

	[TestMethod]
	public void DabsTogetherDoWhatTheyDoApart() => WithTerrain( ( x, y ) => 500, ( terrain, brush ) =>
	{
		TerrainDab[] dabs = [new( At( 40, 40 ), 0, 1 ), new( At( 44, 41 ), 30, 1 ), new( At( 48, 42 ), 60, 0.5f ), new( At( 44, 41 ), 0, -0.25f )];
		var region = brush.Sculpt( terrain, SculptMode.RaiseLower, dabs );
		var together = Heights( terrain, region );
		Assert.IsTrue( together[41 * Size + 44] > Sample( 500 ) + 100 );

		var apart = new ushort[Size * Size];
		Array.Fill( apart, Sample( 500 ) );
		apart.CopyTo( terrain.Storage.HeightMap, 0 );
		terrain.ApplyStorageChanges( Terrain.SyncFlags.Height, new RectInt( 0, 0, Size, Size ) );
		foreach ( var dab in dabs )
		{
			region = brush.Sculpt( terrain, SculptMode.RaiseLower, [dab] );
			apart = Heights( terrain, region );
		}

		// A dab alone rounds to the map's 16 bits before the next
		for ( int i = 0; i < apart.Length; i++ ) Assert.AreEqual( apart[i], together[i], 4, $"at {i % Size},{i / Size}" );
	} );

	/// <summary>
	/// With regions before the terrain's object, brushes still land where they're put, and ones that make ground don't make it in gaps.
	/// </summary>
	[TestMethod]
	public void BrushesLandOnEveryRegion() => WithTerrain( ( x, y ) => 0, ( terrain, brush ) =>
	{
		const int region = TerrainRegion.Size;
		var storage = terrain.Storage;
		storage.SetResolution( region );
		storage.TerrainSize = region * Units;
		storage.HeightMap.AsSpan().Fill( Sample( 500 ) );
		storage.AddRegion( new( -1, 1 ) );
		terrain.Create();
		int size = storage.Resolution;
		Assert.AreEqual( region * 2, size );

		// How far each edit reaches, by what it changed, around a place on the first region and one on the second
		foreach ( var (x, y) in new[] { (100, 200), (-100, 700) } )
		{
			void Changed( string what, Func<RectInt> edit )
			{
				var before = storage.HeightMap.ToArray();
				var edited = edit();
				terrain.SyncCPUTexture( Terrain.SyncFlags.Height, new RectInt( 0, 0, size, size ) );
				var texels = Enumerable.Range( 0, size * size ).Where( i => before[i] != storage.HeightMap[i] ).Select( i => new Vector2( i % size - region + 0.5f, i / size + 0.5f ) ).ToArray();
				Assert.IsTrue( texels.Length > 20, what );
				var middle = texels.Aggregate( Vector2.Zero, ( a, b ) => a + b ) / texels.Length;
				Assert.IsTrue( middle.Distance( new Vector2( x, y ) ) < 1.5f, $"{what} at {x}, {y} was at {middle}" );
				Assert.IsTrue( texels.All( t => t.x + region >= edited.Left && t.x + region < edited.Right && t.y >= edited.Top && t.y < edited.Bottom ), what );
			}

			var at = At( x, y ).WithZ( 500 );
			Changed( "raise", () => brush.Sculpt( terrain, SculptMode.RaiseLower, [new( at, 0, 1 )] ) );
			Changed( "flatten", () => brush.Flatten( terrain, at.WithZ( 300 ), Vector3.Up, [new( at, 0, 1 )] ) );
			Changed( "ramp", () => brush.Ramp( terrain, at + new Vector3( -500, 0, 100 ), at + new Vector3( 500, 0, 300 ), 1, 0.5f ) );
		}

		// The corner the two regions meet at, with a gap on either side
		var all = new RectInt( 0, 0, size, size );
		var corner = At( 0, region );
		brush.Sculpt( terrain, SculptMode.Hole, [new( corner, 0, 1 )] );
		terrain.SyncCPUTexture( Terrain.SyncFlags.Control, all );
		int holes = Enumerable.Range( 0, size * size ).Count( i => storage.IsGround( i % size, i / size ) && new CompactTerrainMaterial( storage.ControlMap[i] ).IsHole );
		Assert.IsTrue( holes > 150, $"{holes}" );

		brush.Sculpt( terrain, SculptMode.Hole, [new( corner, 0, -1 )] );
		brush.Paint( terrain, 3, new Vector2( 0, 90 ), new Vector2( 0, Height ), default );
		terrain.SyncCPUTexture( Terrain.SyncFlags.Control, all );
		for ( int i = 0; i < size * size; i++ )
			Assert.AreEqual( !storage.IsGround( i % size, i / size ), new CompactTerrainMaterial( storage.ControlMap[i] ).IsHole, $"{i % size}, {i / size}" );
	} );

	[TestMethod]
	public void EveryBrushStaysOnTheMap() => WithTerrain( ( x, y ) => 300 + x * 3, ( terrain, brush ) =>
	{
		foreach ( var corner in new[] { At( 0, 0 ), At( Size, 0 ), At( 0, Size ), At( Size, Size ) } )
		{
			TerrainDab[] dabs = [new( corner, 45, 1 )];
			foreach ( var mode in HeightModes ) Heights( terrain, brush.Sculpt( terrain, mode, dabs ) );
			Heights( terrain, brush.Erode( terrain, 5, dabs ) );
			Heights( terrain, brush.Flatten( terrain, corner.WithZ( 400 ), Vector3.Up, dabs ) );
			Heights( terrain, brush.Ramp( terrain, corner, corner + 500, 1, 0.5f ) );
		}

		var off = brush.Sculpt( terrain, SculptMode.RaiseLower, [new( At( -100, -100 ), 0, 1 )] );
		Assert.IsTrue( off.Width <= 0 || off.Height <= 0 );
	} );

	[TestMethod]
	public void FillingSetsTheWholeMap() => WithTerrain( ( x, y ) => x * 5, ( terrain, brush ) =>
	{
		var region = brush.Flatten( terrain, new Vector3( 0, 0, 250 ), Vector3.Up, default );
		foreach ( var height in Heights( terrain, region ) ) Assert.AreEqual( Sample( 250 ), height, 1 );
	} );

	[TestMethod]
	public void FlatteningFollowsTheStrokesPlane() => WithTerrain( ( x, y ) => 500, ( terrain, brush ) =>
	{
		var region = brush.Flatten( terrain, At( 64, 64 ).WithZ( 500 ), new Vector3( -0.1f, 0, 1 ).Normal, [new( At( 64, 64 ), 0, 1 )] );
		var heights = Heights( terrain, region );

		// Texels stand on their centres
		foreach ( var x in new[] { 58, 62, 64, 69 } ) Assert.AreEqual( 500 + (x + 0.5f - 64) * Units * 0.1f, World( heights[64 * Size + x] ), 0.5f );
	} );

	[TestMethod]
	public void SmoothingSpreadsASpikeEvenly() => WithTerrain( ( x, y ) => x == 64 && y == 64 ? 900 : 100, ( terrain, brush ) =>
	{
		var heights = Heights( terrain, brush.Sculpt( terrain, SculptMode.Smooth, [new( At( 64.5f, 64.5f ), 0, 1 )] ) );
		for ( int y = 63; y <= 65; y++ )
			for ( int x = 63; x <= 65; x++ ) Assert.AreEqual( 100 + 800 / 9f, World( heights[y * Size + x] ), 0.2f, $"at {x},{y}" );
		Assert.AreEqual( Sample( 100 ), heights[64 * Size + 66] );
	} );

	[TestMethod]
	public void ASmallHoleIsOneTexelAndFillsAgain() => WithTerrain( ( x, y ) => 100, ( terrain, brush ) =>
	{
		brush.Radius = 20;
		var before = Control( terrain );

		brush.Sculpt( terrain, SculptMode.Hole, [new( At( 30.9f, 20.05f ), 0, 1 )] );
		var cut = Control( terrain );
		Assert.AreEqual( 20 * Size + 30, Array.FindIndex( cut, x => x.IsHole ) );
		Assert.AreEqual( 1, cut.Count( x => x.IsHole ) );

		brush.Sculpt( terrain, SculptMode.Hole, [new( At( 30.1f, 20.9f ), 0, -1 )] );
		CollectionAssert.AreEqual( before, Control( terrain ) );
	} );

	[TestMethod]
	public void ARampRunsEvenlyBetweenItsEnds() => WithTerrain( ( x, y ) => 100, ( terrain, brush ) =>
	{
		var region = brush.Ramp( terrain, At( 20.5f, 64.5f ).WithZ( 100 ), At( 100.5f, 64.5f ).WithZ( 900 ), 1, 0.25f );
		var heights = Heights( terrain, region );

		for ( int x = 20; x <= 100; x++ )
		{
			Assert.AreEqual( 100 + (x - 20) * 10, World( heights[64 * Size + x] ), 0.5f, $"along it at {x}" );
			Assert.AreEqual( World( heights[64 * Size + x] ), World( heights[70 * Size + x] ), 0.5f, "level across" );
		}

		Assert.AreEqual( Sample( 100 ), heights[76 * Size + 60], "past its side" );
	} );

	[TestMethod]
	public void ErosionWearsCliffsAndKeepsTheirGround() => WithTerrain( ( x, y ) => x < 64 ? 800 : 200, ( terrain, brush ) =>
	{
		var before = terrain.Storage.HeightMap.Sum( x => (long)x );
		for ( int i = 0; i < 200; i++ ) brush.Erode( terrain, 45, default );
		var heights = Heights( terrain, new RectInt( 0, 0, Size, Size ) );

		// 45 degrees is a texel's width of rise a texel. It takes many more steps to get all the way there
		float steepest = 0;
		for ( int x = 1; x < Size; x++ ) steepest = MathF.Max( steepest, World( heights[64 * Size + x - 1] ) - World( heights[64 * Size + x] ) );
		Assert.IsTrue( steepest < 130, $"the cliff still drops {steepest} in a texel" );
		Assert.AreEqual( before, heights.Sum( x => (long)x ), Size * Size * 2.0, "the ground that fell is at the bottom" );

		// What rests stays
		var region = brush.Erode( terrain, 89, default );
		CollectionAssert.AreEqual( heights, Heights( terrain, region ) );
	} );

	[TestMethod]
	public void AnErosionBrushKeepsTheGroundItMoves() => WithTerrain( ( x, y ) => x < 64 ? 800 : 200, ( terrain, brush ) =>
	{
		var before = terrain.Storage.HeightMap.Sum( x => (long)x );
		var region = default( RectInt );
		for ( int i = 0; i < 50; i++ ) region = brush.Erode( terrain, 30, [new( At( 64, 64 ), 0, 1 )] );
		var heights = Heights( terrain, region );

		Assert.AreEqual( before, heights.Sum( x => (long)x ), region.Width * region.Height * 2.0 );
		Assert.IsTrue( heights[64 * Size + 63] < Sample( 700 ) );
	} );

	[TestMethod]
	public void PaintKeepsToItsSlopesAndHeights() => WithTerrain( ( x, y ) => x < 64 ? 100 : 100 + (x - 64) * 14, ( terrain, brush ) =>
	{
		// Flat, then about 8 degrees
		var anywhere = new Vector2( 0, Height );
		brush.Paint( terrain, 3, new Vector2( 7, 90 ), anywhere, default );
		var control = Control( terrain );
		Assert.AreEqual( 0, control[64 * Size + 20].BaseTextureId );
		Assert.AreEqual( 0, control[64 * Size + 20].BlendFactor );
		Assert.AreEqual( 3, control[64 * Size + 90].BaseTextureId );
		Assert.AreEqual( 0, control[64 * Size + 90].BlendFactor );

		brush.Paint( terrain, 4, new Vector2( 0, 90 ), new Vector2( 600, Height ), default );
		control = Control( terrain );
		Assert.AreEqual( 0, control[64 * Size + 20].BaseTextureId );
		Assert.AreEqual( 3, control[64 * Size + 80].BaseTextureId );
		Assert.AreEqual( 4, control[64 * Size + 120].BaseTextureId );

		// A brush, everywhere under it and nowhere else
		brush.Paint( terrain, 5, new Vector2( 0, 90 ), anywhere, [new( At( 20, 20 ), 0, 1 )] );
		control = Control( terrain );
		Assert.AreEqual( 5, control[20 * Size + 20].BaseTextureId );
		Assert.AreEqual( 0, control[20 * Size + 40].BaseTextureId );
	} );
}
