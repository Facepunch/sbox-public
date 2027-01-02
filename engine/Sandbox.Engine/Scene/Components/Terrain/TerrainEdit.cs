using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// What's being edited on the GPU of a terrain whose maps stream. Each map that's edited, or read for it, has a texture of the part around
/// the edit, which grows as the edit does and goes once the CPU has read it back. The tiles that are drawn get copies of what's in them.
/// </summary>
internal sealed class TerrainEdit : IDisposable
{
	/// <summary>A texture with part of a map in it. A map that's whole on the GPU is lent its own.</summary>
	public readonly record struct Part( Texture Texture, RectInt Region, bool Lent = false );

	/// <summary>What the copy shader copies: D_COPY in terrain/cs_terrain_copy.</summary>
	public enum Copied { Heights, Control, Normals }

	/// <summary>Must match TerrainCopy in terrain/cs_terrain_copy.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private readonly record struct Copy( int Level, Vector2Int First, Vector2Int To );

	public Part Heights { get; private set; }
	public Part Control { get; private set; }

	private ComputeShader _shader;
	private GpuBuffer<Copy> _copies;
	private readonly List<Copy> _list = new();

	/// <summary>Use heights that are whole on the GPU as they are.</summary>
	public void Lend( Texture heights )
	{
		if ( !Heights.Lent ) Heights.Texture?.Dispose();
		Heights = new( heights, new( 0, 0, heights.Width, heights.Height ), Lent: true );
	}

	/// <summary>Have the heights that were lent for good. What lent them has no more use for them.</summary>
	public void Keep() => Heights = Heights with { Lent = false };

	/// <summary>Have these texels of the heights in the texture, and still what was edited in it.</summary>
	public void CoverHeights( TerrainMap<ushort> map, RectInt region ) => Heights = Cover( Heights, map, region, ImageFormat.R16, Copied.Heights );

	/// <summary>Have these texels of the control map in the texture, and still what was edited in it.</summary>
	public void CoverControl( TerrainMap<uint> map, RectInt region ) => Control = Cover( Control, map, region, ImageFormat.R32_UINT, Copied.Control );

	public static bool Contains( RectInt outer, RectInt inner ) => inner.Left >= outer.Left && inner.Right <= outer.Right && inner.Top >= outer.Top && inner.Bottom <= outer.Bottom;

	private Part Cover<T>( Part old, TerrainMap<T> map, RectInt region, ImageFormat format, Copied copied ) where T : unmanaged
	{
		if ( old.Texture is not null && Contains( old.Region, region ) ) return old;

		// In whole tiles, so a stroke doesn't need another texture every frame
		const int texels = TerrainTiles.Texels;
		if ( old.Texture is not null ) region.Add( old.Region );
		int left = region.Left / texels * texels, right = Math.Min( (region.Right + texels - 1) / texels * texels, map.Resolution );
		int top = region.Top / texels * texels, bottom = Math.Min( (region.Bottom + texels - 1) / texels * texels, map.Resolution );
		region = new RectInt( left, top, right - left, bottom - top );

		var create = Texture.Create( region.Width, region.Height, format ).WithUAVBinding().WithName( "terrain_edit" );
		if ( old.Texture is null )
			return new( create.WithData<T>( map.Read( region ) ).Finish(), region );

		var texture = create.Finish();
		var was = old.Region;
		Read( new( left, top, region.Width, was.Top - top ) );
		Read( new( left, was.Bottom, region.Width, bottom - was.Bottom ) );
		Read( new( left, was.Top, was.Left - left, was.Height ) );
		Read( new( was.Right, was.Top, right - was.Right, was.Height ) );
		CopyWhole( copied, old, texture, new( left, top ), map.Resolution );
		old.Texture.Dispose();
		return new( texture, region );

		void Read( RectInt part )
		{
			if ( part.Width > 0 && part.Height > 0 )
				texture.Update<T>( map.Read( part ), part.Left - left, part.Top - top, part.Width, part.Height );
		}
	}

	/// <summary>The CPU's texels changed in a region: put them in the textures too, where they have it.</summary>
	public void Update( TerrainMapSource maps, Terrain.SyncFlags changed, RectInt region )
	{
		if ( changed.HasFlag( Terrain.SyncFlags.Height ) ) Update( Heights, maps.Heights );
		if ( changed.HasFlag( Terrain.SyncFlags.Control ) ) Update( Control, maps.Control );

		void Update<T>( Part part, TerrainMap<T> map ) where T : unmanaged
		{
			if ( part.Texture is null || part.Lent ) return;

			var inside = Overlap( part.Region, region );
			if ( inside.Width > 0 && inside.Height > 0 )
				part.Texture.Update<T>( map.Read( inside ), inside.Left - part.Region.Left, inside.Top - part.Region.Top, inside.Width, inside.Height );
		}
	}

	public static RectInt Overlap( RectInt a, RectInt b )
	{
		int left = Math.Max( a.Left, b.Left ), top = Math.Max( a.Top, b.Top );
		return new RectInt( left, top, Math.Max( Math.Min( a.Right, b.Right ) - left, 0 ), Math.Max( Math.Min( a.Bottom, b.Bottom ) - top, 0 ) );
	}

	/// <summary>Put what's in a map's texture into the whole map, now that that's on the GPU.</summary>
	public void CopyToWhole( Texture heights, Texture control )
	{
		if ( heights is not null && Heights is { Texture: not null, Lent: false } ) CopyWhole( Copied.Heights, Heights, heights, default, heights.Width );
		if ( control is not null && Control.Texture is not null ) CopyWhole( Copied.Control, Control, control, default, control.Width );
	}

	private void CopyWhole( Copied copied, Part from, Texture to, Vector2Int toFirst, int resolution )
	{
		var first = new Vector2Int( from.Region.Left, from.Region.Top );
		_list.Clear();
		_list.Add( new( 0, first, first - toFirst ) );
		Dispatch( copied, from, from.Region, to, new( from.Region.Width, from.Region.Height ), resolution, 0 );
	}

	/// <summary>Give the loaded tiles that have some of these texels what they have of them. <paramref name="spacing"/> is the distance between texels over the terrain's height.</summary>
	public void CopyToTiles( Copied copied, RectInt texels, TerrainTilePool pool, Texture to, float spacing )
	{
		var from = copied == Copied.Control ? Control : Heights;
		if ( pool is null || from.Texture is null ) return;

		_list.Clear();
		foreach ( var tile in pool.LoadedIn( texels ) )
		{
			var (level, x, y) = pool.Unpack( tile );
			var (toX, toY) = pool.SlotTexel( pool.Slot( tile ) );
			_list.Add( new( level, new Vector2Int( x, y ) * TerrainTiles.Texels, new( toX, toY ) ) );
		}

		Dispatch( copied, from, texels, to, new( TerrainTiles.Samples, TerrainTiles.Samples ), pool.Resolution, spacing );
	}

	private void Dispatch( Copied copied, Part from, RectInt texels, Texture to, Vector2Int size, int resolution, float spacing )
	{
		if ( _list.Count == 0 ) return;

		if ( _copies is null || _copies.ElementCount < _list.Count )
		{
			_copies?.Dispose();
			_copies = new GpuBuffer<Copy>( Math.Max( _list.Count, 64 ), debugName: "TerrainCopies" );
		}

		_copies.SetData( CollectionsMarshal.AsSpan( _list ) );
		_shader ??= new ComputeShader( "terrain/cs_terrain_copy" );
		var attributes = _shader.Attributes;
		attributes.SetComboEnum( "D_COPY", copied );
		attributes.Set( "Copies", _copies );
		attributes.Set( copied == Copied.Control ? "FromControl" : "FromHeights", from.Texture );
		attributes.Set( copied switch { Copied.Heights => "ToHeights", Copied.Control => "ToControl", _ => "ToNormals" }, to );
		attributes.Set( "FromFirst", new Vector2Int( from.Region.Left, from.Region.Top ) );
		attributes.Set( "FromSize", new Vector2Int( from.Region.Width, from.Region.Height ) );
		attributes.Set( "PartFirst", new Vector2Int( texels.Left, texels.Top ) );
		attributes.Set( "PartEnd", new Vector2Int( texels.Right, texels.Bottom ) );
		attributes.Set( "CopySize", size );
		attributes.Set( "MapSize", resolution );
		attributes.Set( "Spacing", spacing );
		_shader.Dispatch( size.x, size.y, _list.Count );
		attributes.Clear();
	}

	/// <summary>Let go of the textures. Nothing in them is waiting to be read.</summary>
	public void Clear()
	{
		if ( !Heights.Lent ) Heights.Texture?.Dispose();
		Control.Texture?.Dispose();
		Heights = default;
		Control = default;
	}

	public void Dispose()
	{
		Clear();
		_copies?.Dispose();
		_copies = null;
	}
}
