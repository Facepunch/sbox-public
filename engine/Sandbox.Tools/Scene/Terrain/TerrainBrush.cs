using System;

namespace Editor.TerrainEditor;

/// <summary>
/// What sculpting does to the ground, as cs_terrain_sculpt numbers it.
/// </summary>
public enum SculptMode
{
	RaiseLower,
	Flatten,
	Smooth,
	Hole,
	Noise,
	Ramp,
	Erode,

	/// <summary>Not an edit: keeps the heights as they were, for the ones that read their neighbours.</summary>
	[Hide] Copy
}

/// <summary>
/// One touch of a brush, at a terrain-local position. A negative strength takes away what a positive one adds.
/// </summary>
public readonly record struct TerrainDab( Vector3 Position, float Rotation, float Strength );

/// <summary>
/// Edits a terrain's maps on the GPU. Each edit returns the texels it touched, for <see cref="Terrain.SyncCPUTexture"/> to
/// read back when the stroke ends. Without dabs an edit covers the whole terrain.
/// </summary>
public sealed class TerrainBrush : IDisposable
{
	/// <summary>Matches TerrainDab in brush.slangh.</summary>
	struct GpuDab
	{
		public Vector2 Center;
		public float Rotation;
		public float Strength;
	}

	static ComputeShader _sculpt, _paint, _copy;

	GpuBuffer<GpuDab> _dabs;
	Texture _before;

	/// <summary>How the brush's strength varies across it.</summary>
	public Texture Texture { get; set; }

	/// <summary>In world units.</summary>
	public float Radius { get; set; } = 200;

	/// <summary>Raise or lower, smooth, roughen, or cut holes.</summary>
	public RectInt Sculpt( Terrain terrain, SculptMode mode, ReadOnlySpan<TerrainDab> dabs )
	{
		var cs = Sculptor( mode );
		var region = Begin( terrain, cs, dabs, 1 );
		return Edit( terrain, cs, region, mode == SculptMode.Hole ? Terrain.SyncFlags.Control : Terrain.SyncFlags.Height, readsNeighbours: mode == SculptMode.Smooth );
	}

	/// <summary>Level the ground to a plane, given in the terrain's space.</summary>
	public RectInt Flatten( Terrain terrain, Vector3 point, Vector3 normal, ReadOnlySpan<TerrainDab> dabs, float strength = 1 )
	{
		var cs = Sculptor( SculptMode.Flatten );
		var units = UnitsPerTexel( terrain );
		var gradient = MathF.Abs( normal.z ) > 0.001f ? new Vector2( normal.x, normal.y ) / -normal.z * units / terrain.Storage.TerrainHeight : Vector2.Zero;

		cs.Attributes.Set( "TargetHeight", point.z / terrain.Storage.TerrainHeight );
		cs.Attributes.Set( "PlaneOrigin", Texel( terrain, point ) );
		cs.Attributes.Set( "PlaneGradient", gradient );
		return Edit( terrain, cs, Begin( terrain, cs, dabs, strength ), Terrain.SyncFlags.Height );
	}

	/// <summary>
	/// Slope the ground evenly from one point to another, as wide as the brush. <paramref name="falloff"/> is how much of its
	/// half width blends into the ground beside it.
	/// </summary>
	public RectInt Ramp( Terrain terrain, Vector3 start, Vector3 end, float strength, float falloff )
	{
		var cs = Sculptor( SculptMode.Ramp );
		var height = terrain.Storage.TerrainHeight;
		Vector2 from = Texel( terrain, start ), to = Texel( terrain, end );

		cs.Attributes.Set( "RampStart", new Vector3( from, start.z / height ) );
		cs.Attributes.Set( "RampEnd", new Vector3( to, end.z / height ) );
		cs.Attributes.Set( "RampFalloff", falloff.Clamp( 0, 1 ) );
		Begin( terrain, cs, default, strength );

		var around = Radius / UnitsPerTexel( terrain );
		return Edit( terrain, cs, Texels( terrain, Vector2.Min( from, to ) - around, Vector2.Max( from, to ) + around ), Terrain.SyncFlags.Height );
	}

	/// <summary>Let ground steeper than <paramref name="restingAngle"/> degrees slide down until it rests.</summary>
	public RectInt Erode( Terrain terrain, float restingAngle, ReadOnlySpan<TerrainDab> dabs, float strength = 1 )
	{
		var cs = Sculptor( SculptMode.Erode );
		cs.Attributes.Set( "RestingRise", MathF.Tan( restingAngle.Clamp( 0, 89 ).DegreeToRadian() ) * UnitsPerTexel( terrain ) / terrain.Storage.TerrainHeight );

		// Ground at the brush's edge slides out onto the texels beside it
		var region = Grow( terrain, Begin( terrain, cs, dabs, strength ), 1 );
		return Edit( terrain, cs, region, Terrain.SyncFlags.Height, readsNeighbours: true );
	}

	/// <summary>
	/// Paint a material on ground of the given slopes (degrees) and heights (world units above the terrain's base).
	/// </summary>
	public RectInt Paint( Terrain terrain, int material, Vector2 slopes, Vector2 heights, ReadOnlySpan<TerrainDab> dabs, float strength = 1 )
	{
		ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual( material, TerrainMaps.MaxMaterials );
		_paint ??= new ComputeShader( "terrain/cs_terrain_splat" );
		var storage = terrain.Storage;

		// A range open at one end doesn't fade there
		var range = new Vector2( slopes.x <= 0 ? -10 : slopes.x, slopes.y >= 90 ? 100 : slopes.y );
		_paint.Attributes.Set( "PaintSlopes", new Vector3( range.x, range.y, 4 ) );
		range = new Vector2( heights.x <= 0 ? -1 : heights.x / storage.TerrainHeight, heights.y >= storage.TerrainHeight ? 2 : heights.y / storage.TerrainHeight );
		_paint.Attributes.Set( "PaintHeights", new Vector3( range.x, range.y, 0.005f ) );
		_paint.Attributes.Set( "SlopeScale", storage.TerrainHeight / UnitsPerTexel( terrain ) );
		_paint.Attributes.Set( "PaintMaterial", material );
		return Edit( terrain, _paint, Begin( terrain, _paint, dabs, strength ), Terrain.SyncFlags.Control );
	}

	static ComputeShader Sculptor( SculptMode mode )
	{
		_sculpt ??= new ComputeShader( "terrain/cs_terrain_sculpt" );
		_sculpt.Attributes.SetComboEnum( "D_SCULPT_MODE", mode );
		return _sculpt;
	}

	static float UnitsPerTexel( Terrain terrain ) => terrain.Storage.TerrainSize / terrain.Storage.Resolution;

	/// <summary>Where a position in the terrain's space is on its maps, which start at its first region.</summary>
	static Vector2 Texel( Terrain terrain, Vector3 position )
	{
		var origin = terrain.Storage.Origin;
		return new Vector2( position.x, position.y ) / UnitsPerTexel( terrain ) - new Vector2( origin.x, origin.y ) * TerrainRegion.Size;
	}

	/// <summary>Hand the shader its dabs, returning the texels they cover.</summary>
	RectInt Begin( Terrain terrain, ComputeShader cs, ReadOnlySpan<TerrainDab> dabs, float strength )
	{
		var diameter = Radius * 2 / UnitsPerTexel( terrain );

		// Smaller than the texels it may fall between them and touch none, so it's the texel it's on
		bool single = diameter < 2;
		if ( single ) diameter = 1;

		_dabs ??= new GpuBuffer<GpuDab>( 64 );
		if ( dabs.Length > _dabs.ElementCount ) throw new ArgumentException( $"At most {_dabs.ElementCount} dabs at once.", nameof( dabs ) );

		Span<GpuDab> data = stackalloc GpuDab[Math.Max( dabs.Length, 1 )];
		data.Clear();
		Vector2 low = float.MaxValue, high = float.MinValue;
		for ( int i = 0; i < dabs.Length; i++ )
		{
			var center = Texel( terrain, dabs[i].Position );
			if ( single ) center = new Vector2( MathF.Floor( center.x ) + 0.5f, MathF.Floor( center.y ) + 0.5f );

			var rotation = dabs[i].Rotation.DegreeToRadian();
			data[i] = new GpuDab { Center = center, Rotation = rotation, Strength = dabs[i].Strength };

			var half = diameter * 0.5f * (MathF.Abs( MathF.Sin( rotation ) ) + MathF.Abs( MathF.Cos( rotation ) ));
			low = Vector2.Min( low, center - half );
			high = Vector2.Max( high, center + half );
		}

		_dabs.SetData( data );
		cs.Attributes.Set( "Dabs", _dabs );
		cs.Attributes.Set( "DabCount", dabs.Length );
		cs.Attributes.Set( "FillStrength", strength );
		cs.Attributes.Set( "Diameter", diameter );
		cs.Attributes.Set( "Brush", Texture ?? Texture.White );

		var size = terrain.Storage.Resolution;
		return dabs.Length == 0 ? new RectInt( 0, 0, size, size ) : Texels( terrain, low, high );
	}

	static RectInt Texels( Terrain terrain, Vector2 low, Vector2 high )
	{
		int size = terrain.Storage.Resolution;
		int left = Math.Clamp( (int)MathF.Floor( low.x ), 0, size ), top = Math.Clamp( (int)MathF.Floor( low.y ), 0, size );
		int right = Math.Clamp( (int)MathF.Ceiling( high.x ), left, size ), bottom = Math.Clamp( (int)MathF.Ceiling( high.y ), top, size );
		return new RectInt( left, top, right - left, bottom - top );
	}

	static RectInt Grow( Terrain terrain, RectInt region, int texels )
	{
		if ( region.Width <= 0 || region.Height <= 0 ) return region;
		return Texels( terrain, new Vector2( region.Left - texels, region.Top - texels ), new Vector2( region.Right + texels, region.Bottom + texels ) );
	}

	/// <summary>Copy some heights, for an edit that reads its neighbours.</summary>
	void KeepHeights( in TerrainEdit.Part heights, RectInt region )
	{
		if ( _before is null || _before.Width < region.Width || _before.Height < region.Height )
		{
			int width = Math.Max( region.Width, _before?.Width ?? 256 ), height = Math.Max( region.Height, _before?.Height ?? 256 );
			_before?.Dispose();
			_before = Texture.Create( width, height, ImageFormat.R16 ).WithUAVBinding().WithName( "terrain_brush_heights" ).Finish();
		}

		var first = new Vector2Int( region.Left, region.Top );
		_copy ??= new ComputeShader( "terrain/cs_terrain_sculpt" );
		_copy.Attributes.SetComboEnum( "D_SCULPT_MODE", SculptMode.Copy );
		_copy.Attributes.Set( "Heightmap", heights.Texture );
		_copy.Attributes.Set( "HeightsFirst", new Vector2Int( heights.Region.Left, heights.Region.Top ) );
		_copy.Attributes.Set( "HeightsCopy", _before );
		_copy.Attributes.Set( "BeforeFirst", first );
		Dispatch( _copy, region );
		_copy.Attributes.Clear();

		_sculpt.Attributes.Set( "HeightsBefore", _before );
		_sculpt.Attributes.Set( "BeforeFirst", first );
	}

	RectInt Edit( Terrain terrain, ComputeShader cs, RectInt region, Terrain.SyncFlags flags, bool readsNeighbours = false )
	{
		if ( region.Width <= 0 || region.Height <= 0 ) return region;

		var (heights, control) = terrain.BeginEdit( flags, region );
		if ( readsNeighbours ) KeepHeights( heights, Grow( terrain, region, 1 ) );
		cs.Attributes.Set( "MapSize", terrain.Storage.Resolution );
		cs.Attributes.Set( "Heightmap", heights.Texture );
		cs.Attributes.Set( "HeightsFirst", new Vector2Int( heights.Region.Left, heights.Region.Top ) );
		cs.Attributes.Set( "ControlMap", control.Texture );
		cs.Attributes.Set( "ControlFirst", new Vector2Int( control.Region.Left, control.Region.Top ) );
		if ( flags.HasFlag( Terrain.SyncFlags.Height ) )
		{
			// Gaps too, as the ground at their edges goes on to meet theirs
			Dispatch( cs, region );
			terrain.InvalidateHeightMap( region );
			return region;
		}

		// A gap is holes that can't be filled
		var origin = terrain.Storage.Origin;
		foreach ( var position in terrain.Storage.Regions )
		{
			var corner = (position - origin) * TerrainRegion.Size;
			int left = Math.Max( region.Left, corner.x ), top = Math.Max( region.Top, corner.y );
			Dispatch( cs, new RectInt( left, top, Math.Min( region.Right, corner.x + TerrainRegion.Size ) - left, Math.Min( region.Bottom, corner.y + TerrainRegion.Size ) - top ) );
		}

		terrain.InvalidateControlMap( region );
		return region;
	}

	static void Dispatch( ComputeShader cs, RectInt region )
	{
		if ( region.Width <= 0 || region.Height <= 0 ) return;

		cs.Attributes.Set( "RegionX", region.Left );
		cs.Attributes.Set( "RegionY", region.Top );
		cs.Attributes.Set( "RegionWidth", region.Width );
		cs.Attributes.Set( "RegionHeight", region.Height );
		cs.Dispatch( region.Width, region.Height, 1 );
	}

	public void Dispose()
	{
		_dabs?.Dispose();
		_dabs = null;
		_before?.Dispose();
		_before = null;
	}
}
