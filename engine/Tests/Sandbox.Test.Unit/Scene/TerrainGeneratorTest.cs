using System;
using System.Linq;
using System.Threading;
using Editor.TerrainEditor;

namespace SceneTests;

[TestClass]
public class TerrainGeneratorTest
{
	const int Size = TerrainRegion.Size;
	const float Units = 20000f / Size;

	static TerrainGenerator Generator( TerrainPreset preset, int side = 2 ) => new() { Preset = preset, Seed = 5, Regions = TerrainGenerator.Square( side ), UnitsPerTexel = Units };

	static TerrainStorage Make( TerrainGenerator generator )
	{
		var storage = new TerrainStorage();
		generator.Generate().ApplyTo( storage );
		return storage;
	}

	[TestMethod]
	[DataRow( TerrainPreset.Hills )]
	[DataRow( TerrainPreset.Mountains )]
	[DataRow( TerrainPreset.Island )]
	[DataRow( TerrainPreset.Canyons )]
	[DataRow( TerrainPreset.Dunes )]
	public void GroundFitsItsRange( TerrainPreset preset )
	{
		var generator = Generator( preset );
		var storage = Make( generator );
		Assert.AreEqual( Size * 2, storage.Resolution );
		Assert.AreEqual( generator.Size, storage.TerrainSize );
		Assert.AreEqual( Units, storage.TerrainSize / storage.Resolution, 0.001f );

		var units = storage.TerrainHeight / ushort.MaxValue;
		float low = TerrainMaps.Heights( storage ).Min() * units, high = TerrainMaps.Heights( storage ).Max() * units;
		Assert.IsTrue( low >= TerrainGenerator.LowestGround - units, $"The lowest is {low}" );
		Assert.IsTrue( high <= TerrainGenerator.LowestGround + generator.Relief + units && high < storage.TerrainHeight, $"The highest is {high} of {generator.Relief}" );
		Assert.IsTrue( high - low > generator.Relief * 0.4f, $"Only uses {high - low} of {generator.Relief}" );
	}

	[TestMethod]
	[DataRow( TerrainPreset.Hills )]
	[DataRow( TerrainPreset.Mountains )]
	[DataRow( TerrainPreset.Island )]
	[DataRow( TerrainPreset.Canyons )]
	[DataRow( TerrainPreset.Dunes )]
	public void RegionsMeet( TerrainPreset preset )
	{
		var storage = Make( Generator( preset ) );
		var heights = TerrainMaps.Heights( storage );
		int side = storage.Resolution, across = 0, inside = 0;
		for ( int y = 0; y < side; y++ )
		{
			int Step( int x ) => Math.Abs( heights[y * side + x] - heights[y * side + x - 1] );
			across = Math.Max( across, Step( Size ) );
			for ( int x = 1; x < side; x++ ) if ( x != Size ) inside = Math.Max( inside, Step( x ) );
		}

		Assert.IsTrue( across <= inside, $"A step of {across} between regions, and {inside} at most in them" );
	}

	[TestMethod]
	public void MaterialsBlendByHeight()
	{
		var storage = new TerrainStorage();
		storage.MaterialSettings.HeightBlendEnabled = false;
		storage.MaterialSettings.HeightBlendSharpness = 0.4f;
		(Generator( TerrainPreset.Hills, 1 ) with { Regions = [Vector2Int.Zero] }).Generate().ApplyTo( storage );

		Assert.IsTrue( storage.MaterialSettings.HeightBlendEnabled );
		Assert.AreEqual( 0.4f, storage.MaterialSettings.HeightBlendSharpness, "How sharply is left as it was" );
	}

	[TestMethod]
	public void RegionsAreTheSameWithGaps()
	{
		var generator = Generator( TerrainPreset.Mountains ) with { Materials = new( 0, 1, 2, 3, 4, 5 ) };
		var whole = Make( generator );
		var gap = Make( generator with { Regions = [new( 0, 0 ), new( 1, 1 )] } );
		Assert.AreEqual( 2, gap.Regions.Count );
		foreach ( var at in gap.Regions )
		{
			var part = new RectInt( at.x * Size, at.y * Size, Size, Size );
			CollectionAssert.AreEqual( whole.Source.Heights.Read( part ), gap.Source.Heights.Read( part ) );
			CollectionAssert.AreEqual( whole.Source.Control.Read( part ), gap.Source.Control.Read( part ) );
		}
	}

	/// <summary>A ridge narrower than a texel would be a row of spikes. Only a few corners of cliffs are as sharp.</summary>
	[TestMethod]
	[DataRow( TerrainPreset.Hills )]
	[DataRow( TerrainPreset.Mountains )]
	[DataRow( TerrainPreset.Island )]
	[DataRow( TerrainPreset.Canyons )]
	[DataRow( TerrainPreset.Dunes )]
	public void NothingSticksOut( TerrainPreset preset )
	{
		var storage = Make( Generator( preset, 4 ) );
		var heights = TerrainMaps.Heights( storage );
		int side = storage.Resolution, spikes = 0;
		var limit = Units * 2 / storage.TerrainHeight * ushort.MaxValue;
		for ( int i = side; i < heights.Length - side; i++ )
		{
			if ( i % side == 0 || i % side == side - 1 ) continue;

			int Bend( int step ) => Math.Abs( heights[i] * 2 - heights[i - step] - heights[i + step] );
			if ( Math.Min( Bend( 1 ), Bend( side ) ) > limit ) spikes++;
		}

		Assert.IsTrue( spikes < 150, $"{spikes} texels of {heights.Length} stick out further than the next one is away" );
	}

	[TestMethod]
	public void SeedsMakeOtherGround()
	{
		var generator = Generator( TerrainPreset.Hills, 1 );
		var heights = TerrainMaps.Heights( Make( generator ) );
		CollectionAssert.AreEqual( heights, TerrainMaps.Heights( Make( generator ) ) );
		CollectionAssert.AreNotEqual( heights, TerrainMaps.Heights( Make( generator with { Seed = 6 } ) ) );
	}

	[TestMethod]
	public void IslandsEndBeforeTheEdges()
	{
		for ( int seed = 0; seed < 20; seed++ )
		{
			var shape = new TerrainShape( TerrainPreset.Island, seed, 1000, 1 );
			shape.Wear( 128 );
			for ( int i = -500; i <= 500; i += 10 )
			{
				foreach ( var (x, y) in new[] { (i, -500), (i, 500), (-500, i), (500, i) } )
					Assert.AreEqual( 0, shape.Height( x, y ), 0.001f, $"Seed {seed} at {x}, {y}" );
			}
		}
	}

	[TestMethod]
	public void PaintFollowsTheGround()
	{
		var generator = Generator( TerrainPreset.Island ) with { Materials = new( 4, Steep: 9, Low: 7, Dry: 2 ) };
		var storage = Make( generator );
		var heights = TerrainMaps.Heights( storage );
		var units = storage.TerrainHeight / ushort.MaxValue;
		int side = storage.Resolution, steep = 0, rock = 0, low = 0, sand = 0;
		foreach ( var (texel, i) in TerrainMaps.Control( storage ).Select( ( x, i ) => (new CompactTerrainMaterial( x ), i) ) )
		{
			Assert.IsFalse( texel.IsHole );
			Assert.IsTrue( texel.BaseTextureId is 4 or 7 or 2 or 9 && texel.OverlayTextureId is 4 or 7 or 2 or 9 );

			int x = i % side, y = i / side;
			if ( x == 0 || y == 0 || x == side - 1 || y == side - 1 ) continue;

			var slope = new Vector2( heights[i + 1] - heights[i - 1], heights[i + side] - heights[i - side] ).Length * units / (Units * 2);
			if ( slope > 1.05f )
			{
				steep++;
				if ( texel.BaseTextureId == 9 ) rock++;
			}
			else if ( slope < 0.4f && heights[i] * units < TerrainGenerator.LowestGround + generator.Relief * 0.02f )
			{
				low++;
				if ( texel.BaseTextureId == 7 ) sand++;
			}
		}

		Assert.IsTrue( steep > 0 && rock > steep * 0.9f, $"{rock} of {steep} steep texels are rock" );
		Assert.IsTrue( low > 0 && sand > low * 0.95f, $"{sand} of {low} low texels are sand" );
	}

	/// <summary>Pictures work the rivers out more coarsely than the ground does.</summary>
	[TestMethod]
	[DataRow( TerrainPreset.Hills )]
	[DataRow( TerrainPreset.Mountains )]
	[DataRow( TerrainPreset.Island )]
	[DataRow( TerrainPreset.Canyons )]
	public void CoarseRiversRunInTheSamePlaces( TerrainPreset preset )
	{
		TerrainShape coarse = new( preset, 5, 80000, 1 ), fine = new( preset, 5, 80000, 1 );
		coarse.Wear( 128 );
		fine.Wear( 1024 );

		float apart = 0, spread = 0;
		var places = Enumerable.Range( 0, 64 * 64 ).Select( i => (X: (i % 64 - 31.5f) * 1200, Y: (i / 64 - 31.5f) * 1200) ).ToArray();
		var average = places.Average( at => fine.Height( at.X, at.Y ) );
		foreach ( var (x, y) in places )
		{
			apart += Math.Abs( coarse.Height( x, y ) - fine.Height( x, y ) );
			spread += Math.Abs( fine.Height( x, y ) - average );
		}

		Assert.IsTrue( apart < spread * 0.4f, $"{apart / places.Length} apart, of a spread of {spread / places.Length}" );
	}

	[TestMethod]
	public void PicturesAreClearInGaps()
	{
		var picture = (Generator( TerrainPreset.Dunes ) with { Regions = [new( 0, 0 ), new( 1, 1 )] }).Picture( 32, [Color.White] );
		for ( int y = 0; y < 32; y++ )
			for ( int x = 0; x < 32; x++ ) Assert.AreEqual( x / 16 == y / 16 ? 255 : 0, picture[(y * 32 + x) * 4 + 3] );
	}

	[TestMethod]
	public void GeneratingStopsWhenCancelled()
	{
		using var cancel = new CancellationTokenSource();
		Assert.ThrowsException<OperationCanceledException>( () => Generator( TerrainPreset.Hills, 4 ).Generate( _ => cancel.Cancel(), cancel.Token ) );
	}
}
