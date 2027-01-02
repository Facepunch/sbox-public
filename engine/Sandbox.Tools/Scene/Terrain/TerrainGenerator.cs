using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;

namespace Editor.TerrainEditor;

/// <summary>
/// Makes a terrain's ground from a preset. Its rivers are worked out first, for all of it. Regions are made on their own from those, on
/// many threads, so it can be as big as a terrain gets without its whole maps in memory.
/// </summary>
public sealed record TerrainGenerator
{
	/// <summary>How far up its height range a terrain's lowest ground starts, in units, so there's something to dig into.</summary>
	public const float LowestGround = 2000;

	const float LeastHeight = 10000;

	// How many cells a side its rivers are worked out in
	const int RiverCells = 1024;

	/// <summary>The materials to paint ground with, by their index. A negative one is left out.</summary>
	/// <param name="Ground">All of it that has none of the others.</param>
	/// <param name="Steep">Cliffs.</param>
	/// <param name="Low">The lowest ground: beaches, and the floors of canyons.</param>
	/// <param name="High">The highest ground, where it's not too steep to lie on.</param>
	/// <param name="Dry">Where water runs off, high up and on ridges, and patches of the rest.</param>
	/// <param name="Loose">What falls off cliffs and gathers under them.</param>
	public sealed record Paint( int Ground, int Steep = -1, int Low = -1, int High = -1, int Dry = -1, int Loose = -1 );

	public TerrainPreset Preset { get; init; }

	/// <summary>Each has other ground.</summary>
	public int Seed { get; init; }

	/// <summary>How big its features are, 1 being the usual size for how big the terrain is. An island is always as big as the terrain.</summary>
	public float Scale { get; init; } = 1;

	/// <summary>How tall its features are, 1 being the usual for how big they are.</summary>
	public float Tallness { get; init; } = 1;

	/// <summary>The regions to make, by position.</summary>
	public required IReadOnlyCollection<Vector2Int> Regions { get; init; }

	public required float UnitsPerTexel { get; init => field = value > 0 ? value : throw new ArgumentOutOfRangeException( nameof( UnitsPerTexel ) ); }

	/// <summary>The materials to paint it with.</summary>
	public Paint Materials { get; init; } = new( 0 );

	/// <summary>A square of regions from a terrain's object on.</summary>
	public static Vector2Int[] Square( int side ) => [.. Enumerable.Range( 0, side * side ).Select( i => new Vector2Int( i % side, i / side ) )];

	(Vector2Int First, int Side) Around => TerrainStorage.Around( Regions );

	/// <summary>How far across it is, in units.</summary>
	public float Size => Around.Side * TerrainRegion.Size * UnitsPerTexel;

	/// <summary>How far its highest ground can be above its lowest, in units.</summary>
	public float Relief => Shape( Size ).Relief * Tallness;

	// Room to build it up some more too
	float TerrainHeight => MathF.Max( MathF.Ceiling( (LowestGround + Relief * 1.1f) / 1000 ) * 1000, LeastHeight );

	TerrainShape Shape( float size ) => new( Preset, Seed, size, Scale );

	/// <summary>Ground that's been made, to give to a terrain.</summary>
	public sealed class Ground
	{
		internal Dictionary<Vector2Int, TerrainRegion> Regions { get; init; }
		internal float Size { get; init; }
		internal float Height { get; init; }

		/// <summary>
		/// Replace all of a terrain's ground, its size and its height range, and blend its materials by height. Call
		/// <see cref="Terrain.Create()"/> for it to show.
		/// </summary>
		public void ApplyTo( TerrainStorage storage )
		{
			storage.TerrainSize = Size;
			storage.TerrainHeight = Height;
			storage.SetRegions( Regions );
			storage.MaterialSettings.HeightBlendEnabled = true;
		}
	}

	/// <summary>Make it. Safe on any thread.</summary>
	/// <param name="progress">Called from many threads with how much is done, up to 1.</param>
	/// <param name="cancel">Stops it with an exception.</param>
	public Ground Generate( Action<float> progress = null, CancellationToken cancel = default )
	{
		var positions = Regions.ToArray();
		var regions = new TerrainRegion[positions.Length];
		var (first, _) = Around;
		var (size, height) = (Size, TerrainHeight);

		// The rivers are about half of the work
		var shape = Shape( size );
		shape.Wear( RiverCells, x => progress?.Invoke( x * 0.5f ), cancel );
		var painter = new Painter( this, shape, height );
		int done = 0;

		Parallel.For( 0, positions.Length, new ParallelOptions { CancellationToken = cancel }, i =>
		{
			var at = (positions[i] - first) * TerrainRegion.Size;
			regions[i] = MakeRegion( painter, at.x * UnitsPerTexel - size / 2, at.y * UnitsPerTexel - size / 2, cancel );
			progress?.Invoke( 0.5f + Interlocked.Increment( ref done ) * 0.5f / positions.Length );
		} );

		return new() { Regions = positions.Zip( regions ).ToDictionary( x => x.First, x => x.Second ), Size = size, Height = height };
	}

	TerrainRegion MakeRegion( Painter painter, float left, float top, CancellationToken cancel )
	{
		const int size = TerrainRegion.Size;
		var heights = new ushort[size * size];
		var control = new uint[size * size];
		var units = UnitsPerTexel;
		painter.Run( size, left, top, units, cancel, ( first, row, above, below ) =>
		{
			for ( int x = 0; x < size; x++ )
			{
				heights[first + x] = painter.Stored( Soften( row, above, below, x + 1, units ) );
				control[first + x] = painter.Paint( left + x * units, top + first / size * units, row[x + 1], Slope( row, above, below, x + 1, units ).Length );
			}
		} );

		return new( heights, control );
	}

	// Ridges and gullies narrower than a texel come out as a row of teeth unless they run straight along the texels, so what sticks out of
	// the ground around it is brought back to it. Once leaves some of the sharpest, so it's done as they're made and again as they're stored
	static float Soften( ReadOnlySpan<float> row, ReadOnlySpan<float> above, ReadOnlySpan<float> below, int x, float units )
	{
		var height = row[x];
		var sharpness = MathF.Min( MathF.Abs( height * 2 - row[x - 1] - row[x + 1] ), MathF.Abs( height * 2 - above[x] - below[x] ) ) / (units * 2);
		if ( sharpness <= 0.5f ) return height;

		var around = (row[x - 1] + row[x + 1] + above[x - 1] + above[x] + above[x + 1] + below[x - 1] + below[x] + below[x + 1]) / 8;
		return MathX.Lerp( height, around, TerrainShape.Smooth( 0.5f, 1.5f, sharpness ) );
	}

	static Vector2 Slope( ReadOnlySpan<float> row, ReadOnlySpan<float> above, ReadOnlySpan<float> below, int x, float units ) =>
		new Vector2( row[x + 1] - row[x - 1], below[x] - above[x] ) / (units * 2);

	/// <summary>
	/// What it'll look like from above, <paramref name="pixels"/> RGBA8 pixels a side, clear where there's no region. Its materials are
	/// these colours.
	/// </summary>
	public byte[] Picture( int pixels, IReadOnlyList<Color> colors )
	{
		var (first, side) = Around;
		var there = Regions.ToHashSet();
		var size = Size;
		var units = size / pixels;
		var shape = Shape( size );
		shape.Wear( Math.Max( pixels, 128 ) );
		var painter = new Painter( this, shape, TerrainHeight );
		var sun = new Vector3( -0.6f, -0.45f, 0.62f ).Normal;
		var picture = new byte[pixels * pixels * 4];
		painter.Run( pixels, -size / 2, -size / 2, units, default, ( start, row, above, below ) =>
		{
			int y = start / pixels;
			for ( int x = 0; x < pixels; x++ )
			{
				if ( !there.Contains( first + new Vector2Int( x * side / pixels, y * side / pixels ) ) ) continue;

				var slope = Slope( row, above, below, x + 1, units );
				var normal = new Vector3( -slope.x, -slope.y, 1 ).Normal;
				var texel = new CompactTerrainMaterial( painter.Paint( x * units - size / 2, y * units - size / 2, row[x + 1], slope.Length ) );
				var color = Color.Lerp( ColorOf( texel.BaseTextureId ), ColorOf( texel.OverlayTextureId ), texel.BlendFactor / 255f );
				var light = 0.25f + 1.05f * MathF.Max( Vector3.Dot( normal, sun ), 0 );
				var shown = (color * light).ToColor32();
				(picture[(start + x) * 4], picture[(start + x) * 4 + 1], picture[(start + x) * 4 + 2], picture[(start + x) * 4 + 3]) = (shown.r, shown.g, shown.b, 255);
			}
		} );

		return picture;

		Color ColorOf( int material ) => material < colors.Count ? colors[material] : new Color( 0.6f );
	}

	/// <summary>Works out heights, in units over the lowest ground, and what they're painted with.</summary>
	sealed class Painter( TerrainGenerator generator, TerrainShape shape, float range )
	{
		readonly float _relief = shape.Relief * generator.Tallness;

		// In the order of TerrainShape.Cover
		readonly int[] _materials = [Math.Max( generator.Materials.Ground, 0 ), generator.Materials.Dry, generator.Materials.Low, generator.Materials.Loose, generator.Materials.Steep, generator.Materials.High];
		readonly bool _covered = generator.Materials with { Ground = -1 } != new Paint( -1 );

		public delegate void Row( int first, ReadOnlySpan<float> row, ReadOnlySpan<float> above, ReadOnlySpan<float> below );

		/// <summary>Work out a square of heights and go over its rows, each with one more height before and after it, on many threads.</summary>
		public void Run( int size, float left, float top, float units, CancellationToken cancel, Row each )
		{
			int wide = size + 4, stride = size + 2;
			var raw = ArrayPool<float>.Shared.Rent( wide * wide );
			var heights = ArrayPool<float>.Shared.Rent( stride * stride );
			try
			{
				var options = new ParallelOptions { CancellationToken = cancel };
				Parallel.For( 0, wide, options, y =>
				{
					for ( int x = 0; x < wide; x++ )
						raw[y * wide + x] = shape.Height( left + (x - 2) * units, top + (y - 2) * units ) * _relief;
				} );
				Parallel.For( 0, stride, options, y =>
				{
					ReadOnlySpan<float> above = raw.AsSpan( y * wide, wide ), row = raw.AsSpan( (y + 1) * wide, wide ), below = raw.AsSpan( (y + 2) * wide, wide );
					for ( int x = 0; x < stride; x++ ) heights[y * stride + x] = Soften( row, above, below, x + 1, units );
				} );
				Parallel.For( 0, size, options, y => each( y * size, heights.AsSpan( (y + 1) * stride, stride ), heights.AsSpan( y * stride, stride ), heights.AsSpan( (y + 2) * stride, stride ) ) );
			}
			finally
			{
				ArrayPool<float>.Shared.Return( raw );
				ArrayPool<float>.Shared.Return( heights );
			}
		}

		public ushort Stored( float height ) => (ushort)MathF.Round( (LowestGround + height) / range * ushort.MaxValue );

		public uint Paint( float x, float y, float height, float slope )
		{
			if ( !_covered ) return new CompactTerrainMaterial( (byte)_materials[0], (byte)_materials[0] ).Packed;

			Span<float> covers = stackalloc float[TerrainShape.Covers], weights = stackalloc float[TerrainMaps.MaxMaterials];
			shape.CoverAt( x, y, height / _relief, slope, covers );
			weights.Clear();
			for ( int i = 0; i < covers.Length; i++ )
			{
				if ( _materials[i] < 0 || covers[i] <= 0 ) continue;

				foreach ( ref var weight in weights ) weight *= 1 - covers[i];
				weights[_materials[i]] += covers[i];
			}

			return TerrainMaps.Heaviest( weights, default ).Packed;
		}
	}
}
