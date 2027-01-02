using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox;

public partial class TerrainStorage
{
	/// <summary>How many regions a terrain can span either way. Its collision covers the square around them all.</summary>
	public const int MaxRegionsPerSide = 16;

	/// <summary>Texels a side a stored terrain can have. That's more than its regions can span, as older ones could be bigger, and two
	/// people adding regions either side of the same ones can leave a file with nearly twice as many across.</summary>
	internal const int MaxResolution = 16384;

	private const int RegionSize = TerrainRegion.Size;

	// Which regions there are. Their ground is in one of these, the first that's there: the whole maps, which may be changed at any time
	// once something's asked for them, the maps as an older engine stored them, or the regions
	private SortedDictionary<Vector2Int, TerrainRegion> _regions = new( ByRow );
	private ushort[] _heightMap;
	private uint[] _controlMap;
	private TerrainMapBlob _old;

	// A hash of what each region had when the whole maps were read or last stored. The whole maps are in memory if this is there
	private volatile Dictionary<Vector2Int, ulong> _whole;

	// Something outside has the whole maps, and may write to them. Without that they needn't stay in memory once the regions have it all
	private bool _shared;

	// The regions to read, and what they were before some changed, which has much of what the next ones need
	private volatile TerrainMapSource _tiles;
	private TerrainMapSource _previousTiles;

	// Traces read the maps from many threads, which must find them all from before a change or all from after it
	private readonly Lock _reading = new();

	private static readonly IComparer<Vector2Int> ByRow = Comparer<Vector2Int>.Create( ( a, b ) => a.y != b.y ? a.y.CompareTo( b.y ) : a.x.CompareTo( b.x ) );

	/// <summary>
	/// The squares of ground the terrain is made of, by position. Each is <see cref="TerrainRegion.Size"/> texels a side, and the one at 0, 0
	/// starts where the terrain's object is.
	/// </summary>
	[JsonIgnore, Hide]
	public IReadOnlyCollection<Vector2Int> Regions => _regions.Keys;

	/// <summary>The position of the region that the maps start at, which is 0, 0 unless there are regions before it. There may be a gap there.</summary>
	[JsonIgnore, Hide]
	public Vector2Int Origin { get; private set; }

	/// <summary>Whether there's a region at a position.</summary>
	public bool HasRegion( Vector2Int position ) => _regions.ContainsKey( position );

	/// <summary>Whether a texel of the maps is in a region.</summary>
	internal bool IsGround( int x, int y ) => _regions.ContainsKey( Origin + new Vector2Int( x / RegionSize, y / RegionSize ) );

	/// <summary>Whether some of the square around the regions has none.</summary>
	internal bool HasGaps => _regions.Count < RegionsPerSide( Resolution ) * RegionsPerSide( Resolution );

	private static int RegionsPerSide( int resolution ) => (Math.Max( resolution, 0 ) + RegionSize - 1) / RegionSize;

	/// <summary>
	/// The maps' regions, to read a tile at a time. Null when the whole maps are in memory, where <see cref="HeightMap"/> and
	/// <see cref="ControlMap"/> put them and an older engine's go until they're saved or edited.
	/// </summary>
	internal TerrainMapSource Tiles
	{
		get
		{
			if ( _whole is not null || _old is not null || _regions.Count == 0 ) return null;
			return _tiles is { } tiles && tiles.Heights.Resolution == Resolution ? tiles : OpenTiles();
		}
	}

	private TerrainMapSource OpenTiles()
	{
		lock ( _reading )
		{
			if ( _tiles is { } tiles && tiles.Heights.Resolution == Resolution ) return tiles;

			var regions = Placed();
			var previous = _previousTiles;
			_previousTiles = null;
			return _tiles = new( new( Resolution, regions.Select( x => x?.Heights ).ToArray(), previous?.Heights ),
				new( Resolution, regions.Select( x => x?.Control ).ToArray(), previous?.Control ) );
		}
	}

	// The regions in the square around them, row by row, with null for each gap
	private TerrainRegion[] Placed()
	{
		int side = RegionsPerSide( Resolution );
		var regions = new TerrainRegion[side * side];
		foreach ( var (position, region) in _regions )
		{
			var at = position - Origin;
			regions[at.y * side + at.x] = region;
		}

		return regions;
	}

	// The next to read the regions gets what they are now
	private void RegionsMoved()
	{
		_previousTiles = _tiles ?? _previousTiles;
		_tiles = null;
	}

	/// <summary>What to read the maps from a tile at a time: the regions, or the whole maps when those are in memory.</summary>
	internal TerrainMapSource Source
	{
		get
		{
			if ( Tiles is { } tiles ) return tiles;

			lock ( _reading )
			{
				// They can have been let go of since
				if ( Tiles is { } now ) return now;

				Unpack();
				var gaps = HasGaps ? Placed() : null;
				return new( new( _heightMap, Resolution, gaps?.Select( x => x?.Heights ).ToArray() ), new( _controlMap, Resolution, gaps?.Select( x => x?.Control ).ToArray() ) );
			}
		}
	}

	/// <summary>A texel of the control map, without needing the whole of it.</summary>
	internal CompactTerrainMaterial ControlAt( int x, int y ) => new( Tiles is { } tiles ? tiles.Control.At( x, y ) : WholeMaps.Control[y * Resolution + x] );

	/// <summary>The whole maps, which nothing outside the engine gets from here.</summary>
	internal (ushort[] Heights, uint[] Control) WholeMaps
	{
		get
		{
			// Every trace reads these, so they only wait for each other if the maps aren't there
			if ( _whole is not null && _heightMap is { } heights && _controlMap is { } control ) return (heights, control);

			lock ( _reading )
			{
				Unpack();
				return (_heightMap, _controlMap);
			}
		}
	}

	/// <summary>
	/// Raw heights, 0 at the bottom and 65535 at <see cref="TerrainHeight"/>, of the square around all the regions. Reading this unpacks both
	/// whole maps and keeps them in memory. What's written where there's no region isn't saved.
	/// </summary>
	[JsonIgnore, Hide]
	public ushort[] HeightMap
	{
		get { Share(); return _heightMap; }
		set { Share(); _heightMap = value; MapsChanged(); }
	}

	/// <summary>
	/// A <see cref="CompactTerrainMaterial"/> a texel, of the square around all the regions: holes where there's none. Reading this unpacks
	/// both whole maps and keeps them in memory.
	/// </summary>
	[JsonIgnore, Hide]
	public UInt32[] ControlMap
	{
		get { Share(); return _controlMap; }
		set { Share(); _controlMap = value; MapsChanged(); }
	}

	private void Share()
	{
		_shared = true;
		Unpack();
	}

	private void Unpack()
	{
		if ( _whole is not null ) return;

		lock ( _reading )
		{
			if ( _whole is not null ) return;

			(_heightMap, _controlMap) = ReadMaps();
			_whole = Hash( _heightMap, _controlMap );
			RegionsMoved();
		}
	}

	private (ushort[] Heights, uint[] Control) ReadMaps()
	{
		if ( Resolution <= 0 ) return ([], []);
		if ( Tiles is { } tiles ) return (tiles.Heights.ToArray(), tiles.Control.ToArray());

		ushort[] heights = [];
		uint[] control = [];
		try
		{
			(heights, control) = _old.Read( Resolution );
		}
		catch ( Exception e )
		{
			// Their id couldn't tell. They're kept by it from here on, like any that can't be read
			Log.Warning( e, "Terrain data can't be read" );
			_old = _old.Unread();
		}

		return (Fit( heights, Resolution ), Fit( control, Resolution ));
	}

	// A map with as many texels as it should have. A script can give it one that hasn't, and so can an old file
	private static T[] Fit<T>( T[] map, int resolution ) where T : unmanaged
	{
		if ( map?.Length == resolution * resolution ) return map;

		map ??= [];
		var fitted = new T[resolution * resolution];
		int side = (int)Math.Sqrt( map.Length );
		if ( side * side != map.Length )
		{
			map.AsSpan( 0, Math.Min( map.Length, fitted.Length ) ).CopyTo( fitted );
			return fitted;
		}

		for ( int y = 0; y < Math.Min( side, resolution ); y++ )
			map.AsSpan( y * side, Math.Min( side, resolution ) ).CopyTo( fitted.AsSpan( y * resolution ) );

		return fitted;
	}

	private Dictionary<Vector2Int, ulong> Hash( ushort[] heights, uint[] control )
	{
		var positions = _regions.Keys.ToArray();
		var hashes = new ulong[positions.Length];
		Parallel.For( 0, positions.Length, i =>
		{
			var (left, top, columns, rows) = InMaps( positions[i] );
			ulong hash = 0;
			for ( int y = top; y < top + rows; y++ )
			{
				hash = Hashing.XxHash3.HashToUInt64( MemoryMarshal.AsBytes( heights.AsSpan( y * Resolution + left, columns ) ), (long)hash );
				hash = Hashing.XxHash3.HashToUInt64( MemoryMarshal.AsBytes( control.AsSpan( y * Resolution + left, columns ) ), (long)hash );
			}

			hashes[i] = hash;
		} );

		return positions.Zip( hashes ).ToDictionary( x => x.First, x => x.Second );
	}

	// A region's texels in the whole maps, which can end inside the last ones
	private (int Left, int Top, int Columns, int Rows) InMaps( Vector2Int position )
	{
		var at = (position - Origin) * RegionSize;
		return (at.x, at.y, Math.Min( RegionSize, Resolution - at.x ), Math.Min( RegionSize, Resolution - at.y ));
	}

	// A region's part of the whole maps. What's past their edges is as their edges are
	private TerrainRegion Cut( ushort[] heights, uint[] control, Vector2Int position, Guid? from )
	{
		var (left, top, _, _) = InMaps( position );
		return new( Cut( heights, position ), Cut( control, position ), from is { } maps ? new( maps, Resolution, left, top ) : null );
	}

	private T[] Cut<T>( T[] map, Vector2Int position )
	{
		if ( map is null ) return null;

		var (left, top, columns, rows) = InMaps( position );
		var texels = new T[RegionSize * RegionSize];
		for ( int y = 0; y < rows; y++ )
			map.AsSpan( (top + y) * Resolution + left, columns ).CopyTo( texels.AsSpan( y * RegionSize ) );

		return Extend( texels, columns, rows );
	}

	// Give a region what's past the maps' edges
	private static T[] Extend<T>( T[] texels, int columns, int rows )
	{
		for ( int y = 0; columns < RegionSize && y < rows; y++ )
			texels.AsSpan( y * RegionSize + columns, RegionSize - columns ).Fill( texels[y * RegionSize + columns - 1] );

		for ( int y = rows; y < RegionSize; y++ )
			texels.AsSpan( (rows - 1) * RegionSize, RegionSize ).CopyTo( texels.AsSpan( y * RegionSize ) );

		return texels;
	}

	// Put what's changed in the whole maps in the regions, so those have it all. An older engine's maps that haven't changed stay
	// as they are unless they're wanted in regions. What's missing isn't replaced by what's written there, as it may yet be found
	private void StoreMaps( bool inRegions )
	{
		bool inMemory = _whole is not null;
		if ( Resolution <= 0 || _old?.MissingId is not null || (!inMemory && (_old is null || !inRegions)) ) return;

		var (heights, control) = inMemory ? (Fit( _heightMap, Resolution ), Fit( _controlMap, Resolution )) : ReadMaps();
		if ( _old?.MissingId is not null ) return;

		var hashes = inMemory ? Hash( heights, control ) : null;
		var changed = _regions.Where( x => x.Value.MissingId is null ).Select( x => x.Key ).Where( x => _old is not null || _whole[x] != hashes[x] ).ToArray();
		Guid? from = null;
		if ( _old is not null )
		{
			bool same = !inMemory || changed.All( x => _whole[x] == hashes[x] );
			if ( same && !inRegions ) return;
			if ( same ) from = _old.Id;
		}

		var stored = new TerrainRegion[changed.Length];
		Parallel.For( 0, changed.Length, i => stored[i] = _old is not null ? Cut( heights, control, changed[i], from ) : _regions[changed[i]].With( Cut( heights, changed[i] ), Cut( control, changed[i] ) ) );
		lock ( _reading )
		{
			for ( int i = 0; i < changed.Length; i++ ) _regions[changed[i]] = stored[i];

			_whole = hashes;
			_old = null;
			RegionsMoved();
			if ( !_shared ) LetGoOfMaps();
		}
	}

	/// <summary>
	/// Change part of one of the maps to these texels, row by row. Only the regions it's in are unpacked and stored again, and missing ones
	/// stay as they are. Returns the part that isn't what it was, or null when it all is. Call <see cref="MapsChanged"/> after.
	/// </summary>
	internal RectInt? Write( RectInt part, ushort[] heights ) => Write( part, heights, null );

	/// <inheritdoc cref="Write(RectInt, ushort[])"/>
	internal RectInt? Write( RectInt part, uint[] control ) => Write( part, null, control );

	private RectInt? Write( RectInt part, ushort[] heights, uint[] control )
	{
		if ( part.Width <= 0 || part.Height <= 0 ) return null;

		if ( _old is not null ) StoreMaps( inRegions: true );
		if ( _old is not null ) return null;
		if ( _whole is not null )
		{
			Unpack();
			var all = new RectInt( 0, 0, Resolution, Resolution );
			var written = heights is not null ? Copy( heights, part, _heightMap, all, Resolution ) : Copy( control, part, _controlMap, all, Resolution );
			return written is { } texels ? LevelGaps( texels ) : null;
		}

		var positions = _regions.Where( x => x.Value.MissingId is null ).Select( x => x.Key ).Where( x => InMaps( x ) is var at && at.Left < part.Right && at.Left + at.Columns > part.Left && at.Top < part.Bottom && at.Top + at.Rows > part.Top ).ToArray();
		var edits = new (TerrainRegion Region, RectInt? Changed)[positions.Length];
		Parallel.For( 0, positions.Length, i =>
		{
			var (left, top, columns, rows) = InMaps( positions[i] );
			var at = new RectInt( left, top, columns, rows );
			var region = _regions[positions[i]];
			if ( heights is not null )
			{
				var texels = region.Heights.ToArray();
				if ( Copy( heights, part, texels, at, RegionSize ) is { } changed ) edits[i] = (region.With( Extend( texels, columns, rows ), null ), changed);
			}
			else
			{
				var texels = region.Control.ToArray();
				if ( Copy( control, part, texels, at, RegionSize ) is { } changed ) edits[i] = (region.With( null, Extend( texels, columns, rows ) ), changed);
			}
		} );

		RectInt? union = null;
		lock ( _reading )
		{
			for ( int i = 0; i < positions.Length; i++ )
			{
				if ( edits[i].Changed is not { } changed ) continue;

				_regions[positions[i]] = edits[i].Region;
				if ( union is { } before ) changed.Add( before );
				union = changed;
			}

			if ( union is null ) return null;

			RegionsMoved();
		}

		return LevelGaps( union.Value );
	}

	// Copy the texels of one part of a map that are in another part of it. Returns those around all that weren't already there
	private static RectInt? Copy<T>( T[] from, RectInt fromPart, T[] to, RectInt toPart, int toStride ) where T : unmanaged, IEquatable<T>
	{
		int left = Math.Max( fromPart.Left, toPart.Left ), width = Math.Min( fromPart.Right, toPart.Right ) - left;
		int first = int.MaxValue, last = -1, top = -1, bottom = -1;
		for ( int y = Math.Max( fromPart.Top, toPart.Top ); y < Math.Min( fromPart.Bottom, toPart.Bottom ); y++ )
		{
			var source = from.AsSpan( (y - fromPart.Top) * fromPart.Width + left - fromPart.Left, width );
			var row = to.AsSpan( (y - toPart.Top) * toStride + left - toPart.Left, width );
			int same = source.CommonPrefixLength( row );
			if ( same == width ) continue;

			int end = width;
			while ( source[end - 1].Equals( row[end - 1] ) ) end--;

			source.CopyTo( row );
			first = Math.Min( first, same );
			last = Math.Max( last, end );
			if ( top < 0 ) top = y;
			bottom = y + 1;
		}

		return top < 0 ? null : new RectInt( left + first, top, last - first, bottom - top );
	}

	/// <summary>Replace whole maps, without keeping them in memory. Null leaves one as it is, and missing ground too.</summary>
	internal void SetMaps( ushort[] heights, uint[] control )
	{
		StoreMaps( inRegions: true );
		if ( _old is not null && (heights is null || control is null) ) return;

		heights = heights is null ? null : Fit( heights, Resolution );
		control = control is null ? null : Fit( control, Resolution );
		var positions = _regions.Keys.ToArray();
		var stored = new TerrainRegion[positions.Length];
		Parallel.For( 0, positions.Length, i => stored[i] = _regions[positions[i]].With( Cut( heights, positions[i] ), Cut( control, positions[i] ) ) );
		lock ( _reading )
		{
			for ( int i = 0; i < positions.Length; i++ ) _regions[positions[i]] = stored[i];

			_old = null;
			LetGoOfMaps();
		}

		MapsChanged();
	}

	/// <summary>
	/// Make the whole maps have in gaps what they'd have when they're read from regions, where some texels have changed: holes, which carry
	/// on from the ground beside them. Ground is drawn half a texel past a region's last ones, on its way to the next. Returns the texels
	/// that may have changed.
	/// </summary>
	internal RectInt LevelGaps( RectInt changed )
	{
		if ( HasGaps && _whole is null && _old is null )
		{
			int left = Math.Max( changed.Left - 1, 0 ), top = Math.Max( changed.Top - 1, 0 );
			return new RectInt( left, top, Math.Min( changed.Right + 1, Resolution ) - left, Math.Min( changed.Bottom + 1, Resolution ) - top );
		}

		if ( !HasGaps || _heightMap?.Length != Resolution * Resolution || _controlMap?.Length != _heightMap.Length ) return changed;

		int side = RegionsPerSide( Resolution );
		Parallel.For( 0, side * side, i =>
		{
			var position = Origin + new Vector2Int( i % side, i / side );
			if ( HasRegion( position ) ) return;

			var (left, top, columns, rows) = InMaps( position );
			int x0 = Math.Max( changed.Left, left ), x1 = Math.Min( changed.Right, left + columns );
			for ( int y = Math.Max( changed.Top, top ); y < Math.Min( changed.Bottom, top + rows ); y++ )
				for ( int x = x0; x < x1; x++ )
					_controlMap[y * Resolution + x] = new CompactTerrainMaterial( _controlMap[y * Resolution + x] ) { IsHole = true }.Packed;
		} );

		var all = changed;
		var map = Source.Heights;
		foreach ( var position in Regions )
		{
			var (left, top, columns, rows) = InMaps( position );
			int right = left + columns, bottom = top + rows;
			int x0 = Math.Max( changed.Left, left ), x1 = Math.Min( changed.Right, right ), y0 = Math.Max( changed.Top, top ), y1 = Math.Min( changed.Bottom, bottom );
			if ( x0 >= x1 || y0 >= y1 ) continue;

			for ( int dy = -1; dy <= 1; dy++ )
			{
				for ( int dx = -1; dx <= 1; dx++ )
				{
					if ( (dx < 0 && (x0 > left || left == 0)) || (dx > 0 && (x1 < right || right == Resolution)) ) continue;
					if ( (dy < 0 && (y0 > top || top == 0)) || (dy > 0 && (y1 < bottom || bottom == Resolution)) ) continue;
					if ( HasRegion( position + new Vector2Int( dx, dy ) ) ) continue;

					var beside = new RectInt( dx < 0 ? left - 1 : dx > 0 ? right : x0, dy < 0 ? top - 1 : dy > 0 ? bottom : y0, dx == 0 ? x1 - x0 : 1, dy == 0 ? y1 - y0 : 1 );
					for ( int y = beside.Top; y < beside.Bottom; y++ )
					{
						for ( int x = beside.Left; x < beside.Right; x++ )
						{
							// More than one region can be beside the first and last of these
							bool shared = dx != 0 && dy != 0 || (dx == 0 ? x == left || x == right - 1 : y == top || y == bottom - 1);
							var ground = shared ? map.NearestGround( x, y ).Value : new Vector2Int( x - dx, y - dy );
							int to = y * Resolution + x, from = ground.y * Resolution + ground.x;
							_heightMap[to] = _heightMap[from];
							_controlMap[to] = new CompactTerrainMaterial( _controlMap[from] ) { IsHole = true }.Packed;
						}
					}

					all.Add( beside );
				}
			}
		}

		return all;
	}

	/// <summary>
	/// Replace both terrain maps with empty maps at the given resolution, in as many regions as that takes.
	/// </summary>
	public void SetResolution( int resolution )
	{
		ArgumentOutOfRangeException.ThrowIfGreaterThan( resolution, MaxResolution );
		SetRegions( Square( resolution ), null, resolution );
	}

	/// <summary>Replace both maps with empty ones, in regions at these positions.</summary>
	internal void SetRegions( IReadOnlyCollection<Vector2Int> positions ) => SetRegions( positions.ToDictionary( x => x, _ => new TerrainRegion() ) );

	/// <summary>Replace all the ground with these regions.</summary>
	internal void SetRegions( Dictionary<Vector2Int, TerrainRegion> regions )
	{
		if ( !CanStore( regions.Keys ) )
			throw new ArgumentException( "A terrain can't have regions so far away", nameof( regions ) );

		SetRegions( new( regions, ByRow ), null, Around( regions.Keys ).Side * RegionSize );
	}

	private void SetRegions( SortedDictionary<Vector2Int, TerrainRegion> regions, TerrainMapBlob old, int resolution )
	{
		lock ( _reading )
		{
			_old = old;
			LetGoOfMaps();
			Resolution = resolution;
			_regions = regions;
			Origin = regions.Count > 0 ? Around( regions.Keys ).First : default;
		}

		MapsChanged();
	}

	/// <summary>The maps as they are now, to put back. It shares what's stored with the terrain, so it's quick and takes next to nothing.</summary>
	internal sealed class Ground
	{
		private readonly SortedDictionary<Vector2Int, TerrainRegion> _regions;
		private readonly TerrainMapBlob _old;
		private readonly Vector2Int _origin;
		private readonly int _resolution;
		private readonly float _size;

		public Ground( TerrainStorage storage )
		{
			storage.StoreMaps( inRegions: true );
			_regions = new( storage._regions, ByRow );
			_old = storage._old;
			_origin = storage.Origin;
			_resolution = storage.Resolution;
			_size = storage.TerrainSize;
		}

		/// <summary>Whether a terrain has its regions and their texels in the same places as this has. It can have the same ones at another size.</summary>
		public bool Fits( TerrainStorage storage ) => storage.Resolution == _resolution && IsNear( storage.TerrainSize, _size ) && storage._regions.Keys.SequenceEqual( _regions.Keys );

		/// <summary>The part of the maps that isn't the same in another, which is empty if it all is. Null if the maps aren't in the same place.</summary>
		public RectInt? Changed( Ground other )
		{
			if ( other._resolution != _resolution || other._size != _size || other._origin != _origin ) return null;
			if ( other._old != _old ) return new RectInt( 0, 0, _resolution, _resolution );

			RectInt? all = null;
			foreach ( var position in Differ( other ) )
			{
				var at = (position - _origin) * RegionSize;
				var part = new RectInt( at.x, at.y, Math.Min( RegionSize, _resolution - at.x ), Math.Min( RegionSize, _resolution - at.y ) );
				if ( all is { } before ) part.Add( before );
				all = part;
			}

			return all ?? default;
		}

		private IEnumerable<Vector2Int> Differ( Ground other ) =>
			_regions.Keys.Union( other._regions.Keys ).Where( x => !AreSame( _regions.GetValueOrDefault( x ), other._regions.GetValueOrDefault( x ) ) );

		private static bool AreSame( TerrainRegion a, TerrainRegion b ) => a is null || b is null ? a == b : a.IsSame( b );

		private float Spacing => _size / _resolution;
		private bool IsLost => _old is not null || _regions.Values.Any( x => x.Unread is not null );

		/// <summary>Whether another is all the same, wherever either came from.</summary>
		public bool IsSame( Ground other ) => _old?.MissingId == other._old?.MissingId && _resolution == other._resolution && _size == other._size
			&& _regions.Keys.SequenceEqual( other._regions.Keys ) && _regions.All( x => x.Value.IsSame( other._regions[x.Key] ) );

		public void Restore( TerrainStorage storage )
		{
			storage.TerrainSize = _size;
			storage.SetRegions( new( _regions, ByRow ), _old, _resolution );
		}

		/// <summary>
		/// Put this back in place of another, which the terrain had right after it or before it. What's changed since then stays, as another scene
		/// can have the same terrain: only regions that aren't the same in the two are put back, and in one that's changed since, only the texels
		/// that aren't. Returns false without doing anything if some of what's changed would be lost, or some of the ground is now.
		/// </summary>
		public bool Restore( TerrainStorage storage, Ground other )
		{
			var now = new Ground( storage );
			if ( now.IsSame( this ) ) return true;
			if ( now.IsSame( other ) )
			{
				Restore( storage );
				return true;
			}

			// Without knowing what's there, or if its texels were somewhere else, there's nothing to put only some of it back in
			if ( IsLost || other.IsLost || now.IsLost || !IsNear( Spacing, other.Spacing ) || !IsNear( now.Spacing, other.Spacing ) ) return false;

			var regions = new SortedDictionary<Vector2Int, TerrainRegion>( now._regions, ByRow );
			foreach ( var position in Differ( other ) )
			{
				var (region, from, current) = (_regions.GetValueOrDefault( position ), other._regions.GetValueOrDefault( position ), regions.GetValueOrDefault( position ));
				if ( AreSame( current, region ) ) continue;
				if ( !AreSame( current, from ) )
				{
					if ( region is not { MissingId: null } || from is not { MissingId: null } || current is not { MissingId: null } ) return false;
					region = current.With( from, region );
					if ( region is null ) return false;
				}

				if ( region is null ) regions.Remove( position );
				else regions[position] = region;
			}

			bool asNow = regions.Keys.SequenceEqual( now._regions.Keys ), asThis = regions.Keys.SequenceEqual( _regions.Keys );
			if ( !asNow && !asThis && (regions.Count == 0 || Around( regions.Keys ).Side > MaxRegionsPerSide) ) return false;

			// This can end inside its last regions, where there's ground now
			int resolution = asNow ? now._resolution : Around( regions.Keys ).Side * RegionSize;
			if ( asThis && _resolution != other._resolution && _resolution < resolution ) return false;

			float size = now.Spacing * resolution;
			storage.TerrainSize = IsNear( size, _size ) ? _size : IsNear( size, now._size ) ? now._size : size;
			storage.SetRegions( regions, null, resolution );
			return true;
		}

		// Sizes are worked out from each other, which rounds them
		private static bool IsNear( float a, float b ) => MathF.Abs( a - b ) <= MathF.Abs( b ) * 1e-5f;
	}

	private void LetGoOfMaps()
	{
		_whole = null;
		_heightMap = null;
		_controlMap = null;
		_shared = false;
		RegionsMoved();
	}

	private static SortedDictionary<Vector2Int, TerrainRegion> Square( int resolution )
	{
		var regions = new SortedDictionary<Vector2Int, TerrainRegion>( ByRow );
		int side = RegionsPerSide( resolution );
		for ( int y = 0; y < side; y++ )
			for ( int x = 0; x < side; x++ )
				regions.Add( new( x, y ), new() );

		return regions;
	}

	/// <summary>The square around some regions.</summary>
	internal static (Vector2Int First, int Side) Around( IReadOnlyCollection<Vector2Int> regions )
	{
		var first = new Vector2Int( regions.Min( x => x.x ), regions.Min( x => x.y ) );
		return (first, Math.Max( regions.Max( x => x.x ) - first.x, regions.Max( x => x.y ) - first.y ) + 1);
	}

	/// <summary>Whether <see cref="AddRegion"/> can put a region at a position: there's none there, and it's not too far from the others.</summary>
	public bool CanAddRegion( Vector2Int position ) =>
		IsPosition( position ) && !HasRegion( position ) && !IsAllMissing && Around( [.. Regions, position] ).Side <= MaxRegionsPerSide;

	// Near enough to the terrain's object that the texels between regions can be counted, and further than anyone needs
	private static bool IsPosition( Vector2Int position ) => position.x is >= -Furthest and <= Furthest && position.y is >= -Furthest and <= Furthest;
	private const int Furthest = 1 << 20;

	/// <summary>
	/// Add a region: new ground that carries on from what's beside it, or one that <see cref="RemoveRegion"/> took out. The maps and
	/// <see cref="TerrainSize"/> grow to have it in them, and what's there already stays where it is in the world. Call <see cref="Terrain.Create()"/>
	/// for it to show.
	/// </summary>
	public void AddRegion( Vector2Int position, TerrainRegion region = null )
	{
		if ( !CanAddRegion( position ) )
			throw new ArgumentException( $"A terrain region can't be added at {position}", nameof( position ) );

		// The maps may end inside the last regions, or be in memory
		StoreMaps( inRegions: true );
		ChangeRegions( new( _regions, ByRow ) { { position, region ?? NewRegion( position ) } } );
	}

	/// <summary>Remove a region and return it, for <see cref="AddRegion"/> to put back. Returns null if it's the only one or there isn't one there.</summary>
	public TerrainRegion RemoveRegion( Vector2Int position )
	{
		if ( _regions.Count < 2 || IsAllMissing || !HasRegion( position ) ) return null;

		StoreMaps( inRegions: true );
		var regions = new SortedDictionary<Vector2Int, TerrainRegion>( _regions, ByRow );
		regions.Remove( position, out var region );
		ChangeRegions( regions );
		return region;
	}

	// The maps are the square around these now, and the ground in them stays where it is in the world
	private void ChangeRegions( SortedDictionary<Vector2Int, TerrainRegion> regions )
	{
		int resolution = Around( regions.Keys ).Side * RegionSize;
		if ( Resolution > 0 ) TerrainSize *= resolution / (float)Resolution;
		SetRegions( regions, _old, resolution );
	}

	/// <summary>
	/// Whether all the ground was found and could be read. What wasn't is flat, and stays as it is in the file until it's replaced or its
	/// region is removed: edits don't change it.
	/// </summary>
	internal bool IsComplete => Missing is null;

	/// <summary>The data a terrain's file has the id of but that wasn't found, or isn't what the id was made from.</summary>
	private Guid? Missing => AllMissing().Select( x => (Guid?)x ).FirstOrDefault();

	private IEnumerable<Guid> AllMissing() =>
		_old is not null ? _old.MissingId is { } id ? [id] : [] : _regions.Values.Select( x => x.MissingId ).OfType<Guid>();

	// What's missing and would be lost by saving. A region that's only hidden, as it's painted with materials past those texels can have, is
	// stored with the data it had
	private Guid? Lost => _old is not null ? _old.MissingId : _regions.Values.Where( x => x.MissingData is null ).Select( x => x.MissingId ).FirstOrDefault( x => x is not null );

	/// <summary>Whether all the ground is there to save, though some may not show until there are fewer materials.</summary>
	internal bool CanSave => Lost is null;

	// There's nothing to say which regions there should be
	private bool IsAllMissing => _old?.MissingId is not null || _regions.Values.Any( x => x.Unread is not null );

	// The terrain's file as it is for its maps: a region's data each by position, or what an older engine stored them as
	[JsonInclude, JsonPropertyName( "Maps" )]
	private StoredMaps Maps
	{
		get
		{
			StoreMaps( BlobDataSerializer.IsForSaving );
			NameMaterials();
			return new( _old, _old is null ? _regions : null );
		}
		set
		{
			lock ( _reading )
			{
				LetGoOfMaps();
				_old = value?.Old;
				if ( _old is not null ) Resolution = _old.FindResolution( Resolution );

				// If the file doesn't say which regions there are, they're those its resolution takes
				_regions = value?.Regions is { Count: > 0 } regions ? regions : Square( Resolution );
				Origin = _regions.Count > 0 ? Around( _regions.Keys ).First : default;
				FitToGround();
				FindMaterials();
			}
		}
	}

	// Maps that end inside the last regions have nothing past there but more of their edges. If there's something else, the terrain was made smaller
	// and a merge has that with ground from before. It's as big as its regions then, as it was, so none of its ground is lost
	private void FitToGround()
	{
		int whole = RegionsPerSide( Resolution ) * RegionSize;
		if ( _old is not null || Resolution == whole || _regions.All( x => IsInMaps( x.Value, InMaps( x.Key ) ) ) ) return;

		Log.Warning( $"'{ResourcePath}' has ground past the {Resolution} x {Resolution} its file says it is, so it's {whole} x {whole}" );
		Resolution = whole;

		// The file's data isn't what's here now
		_mapsContentId = Guid.Empty;
		_loadedOtherMaps = true;
		MapsRevision++;

		static bool IsInMaps( TerrainRegion region, (int Left, int Top, int Columns, int Rows) at )
		{
			if ( region.MissingId is not null || (at.Columns == RegionSize && at.Rows == RegionSize) ) return true;
			return IsExtended( region.Heights.ToArray(), at.Columns, at.Rows ) && IsExtended( region.Control.ToArray(), at.Columns, at.Rows );
		}

		static bool IsExtended<T>( T[] texels, int columns, int rows ) where T : IEquatable<T> => texels.AsSpan().SequenceEqual( Extend( texels.ToArray(), columns, rows ) );
	}

	// The materials that the file lists, which its regions were read with
	private TerrainMaterialNames _listed;

	// Each region says what its texels' materials are. One that does already is left as it is if it'd be read the same, so its data doesn't change.
	// Saving also has it say what they've been replaced with, as only that can be found once the list has been merged with another
	private void NameMaterials()
	{
		if ( _old is not null || TerrainMaterialNames.Of( Materials ) is not { } names ) return;

		bool isSaving = BlobDataSerializer.IsForSaving;
		var unnamed = _regions.Where( x => x.Value.MissingId is null && (x.Value.Materials is not { } its || its.IndicesIn( names ) is not null || (isSaving && !its.AreNamedAsIn( names ))) ).ToArray();
		if ( unnamed.Length == 0 ) return;

		var named = new TerrainRegion[unnamed.Length];
		Parallel.For( 0, unnamed.Length, i => named[i] = unnamed[i].Value.With( names ) );
		lock ( _reading )
		{
			for ( int i = 0; i < unnamed.Length; i++ ) _regions[unnamed[i].Key] = named[i];
			RegionsMoved();
		}

		// It's the same ground, but it's stored as something else
		_mapsContentId = Guid.Empty;
	}

	// A merge can have regions painted by someone who had the materials in other places. Their texels are made to have the ones they had
	private void FindMaterials()
	{
		if ( _listed is null ) return;

		var moved = _regions.Select( x => (Position: x.Key, Region: x.Value, Indices: x.Value.Materials?.IndicesIn( _listed )) ).Where( x => x.Indices is not null ).ToArray();
		if ( moved.Length == 0 ) return;

		var found = new TerrainRegion[moved.Length];
		Parallel.For( 0, moved.Length, i =>
		{
			var (_, region, indices) = moved[i];
			found[i] = region.Materials.CanBeAt( indices ) ? region.With( null, TerrainMaterialNames.Remap( region.Control.ToArray(), indices ) ) : region.Unshown();
		} );
		for ( int i = 0; i < moved.Length; i++ ) _regions[moved[i].Position] = found[i];
		if ( found.Any( x => x.MissingId is not null ) )
			Log.Warning( $"'{ResourcePath}' has more than {TerrainMaterialNames.Most} terrain materials, and ground that's painted with those past them. It's kept, and shows once there are fewer in the file's list." );

		// The file's data isn't what's here now
		_mapsContentId = Guid.Empty;
		_loadedOtherMaps = true;
		MapsRevision++;
	}

	/// <summary>Texels a side of the square around all the regions.</summary>
	[JsonInclude]
	public int Resolution
	{
		get;
		// A file can say anything, and there'd be a region for all of it
		private set => field = Math.Clamp( value, 0, MaxResolution );
	}

	// A merge can leave a file with regions that its size doesn't go around
	private static void FitToRegions( JsonObject node )
	{
		if ( Number( "Resolution" ) < 1 ) node["Resolution"] = RegionSize;
		if ( node["Maps"] is null ) node["Maps"] = null;

		var maps = BlobDataSerializer.PropertiesOf( node["Maps"] as JsonObject );
		var regions = maps.Select( x => StoredMapsConverter.Position( x.Key ) ).OfType<Vector2Int>().ToArray();
		if ( regions.Length < maps.Length || !CanStore( regions ) ) return;

		// The maps are as big as the square around them, however few there are
		int side = Around( regions ).Side, whole = side * RegionSize;
		int resolution = Number( "Resolution" ) is { } r ? (int)r : 0;
		if ( resolution == whole || (resolution < whole && RegionsPerSide( resolution ) == side && regions.Length == side * side) ) return;

		node["Resolution"] = whole;
		if ( resolution > 0 && Number( "TerrainSize" ) is { } size ) node["TerrainSize"] = size * whole / resolution;

		float? Number( string name ) => node[name] is JsonValue value && float.TryParse( value.ToString(), CultureInfo.InvariantCulture, out var number ) ? number : null;
	}

	/// <summary>Whether a file with regions at these positions can be read. Any others in one are another version's, or damage.</summary>
	internal static bool CanStore( IReadOnlyCollection<Vector2Int> regions ) => regions.Count > 0 && regions.All( IsPosition ) && Around( regions ).Side <= MaxResolution / RegionSize;

	[JsonConverter( typeof( StoredMapsConverter ) )]
	private sealed record StoredMaps( TerrainMapBlob Old, SortedDictionary<Vector2Int, TerrainRegion> Regions );

	private sealed class StoredMapsConverter : JsonConverter<StoredMaps>
	{
		public static string Name( Vector2Int position ) => $"x{position.x}_y{position.y}";

		public static Vector2Int? Position( string name )
		{
			var parts = name.Split( "_y" );
			return parts.Length == 2 && parts[0].StartsWith( 'x' ) && int.TryParse( parts[0].AsSpan( 1 ), out int x ) && int.TryParse( parts[1], out int y )
				&& name == Name( new( x, y ) ) && IsPosition( new( x, y ) ) ? new( x, y ) : null;
		}

		public override StoredMaps Read( ref Utf8JsonReader reader, Type type, JsonSerializerOptions options )
		{
			if ( IsReference( reader ) )
				return new( ReadData( ref reader, options, x => new TerrainMapBlob { Lost = x } ), null );

			var start = reader;
			var regions = new SortedDictionary<Vector2Int, TerrainRegion>( ByRow );
			bool known = reader.TokenType == JsonTokenType.StartObject;
			if ( !known ) reader.Skip();
			while ( start.TokenType == JsonTokenType.StartObject && reader.Read() && reader.TokenType == JsonTokenType.PropertyName )
			{
				var position = Position( reader.GetString() );
				reader.Read();
				if ( position is { } at && IsReference( reader ) ) known &= regions.TryAdd( at, ReadData( ref reader, options, TerrainRegion.Missing ) );
				else
				{
					known = false;
					reader.Skip();
				}
			}

			if ( known && (regions.Count == 0 || CanStore( regions.Keys )) )
				return new( null, regions );

			// Reading some of it would lose the rest when it's saved
			Log.Warning( "A terrain's maps are stored in a way that can't be read. A newer version may have saved them. They're kept as they are." );
			using var json = JsonDocument.ParseValue( ref start );
			return new( null, new( ByRow ) { [default] = TerrainRegion.NotRead( json.Deserialize<JsonNode>() ) } );
		}

		// Whether what's next is a reference to some data and nothing else, which would be lost when it's saved
		private static bool IsReference( Utf8JsonReader reader ) => IdOf( reader ) is not null;

		private static Guid? IdOf( Utf8JsonReader reader )
		{
			if ( reader.TokenType != JsonTokenType.StartObject ) return null;

			// A merge can leave it with two
			Guid id = default;
			bool hasId = false;
			while ( reader.Read() && reader.TokenType == JsonTokenType.PropertyName )
			{
				bool isId = reader.ValueTextEquals( BlobDataSerializer.ReferenceKey );
				if ( isId ? hasId : !reader.ValueTextEquals( BlobDataSerializer.InlineKey ) ) return null;
				hasId |= isId;

				reader.Read();
				if ( isId && (reader.TokenType != JsonTokenType.String || !Guid.TryParse( reader.GetString(), out id )) ) return null;
				reader.Skip();
			}

			return id == default ? null : id;
		}

		// Data that isn't there, or can't be read, is kept by its id
		private static T ReadData<T>( ref Utf8JsonReader reader, JsonSerializerOptions options, Func<Guid, T> missing ) where T : BlobData, new()
		{
			var start = reader;
			try
			{
				if ( JsonSerializer.Deserialize<T>( ref reader, options ) is { } data ) return data;
			}
			catch ( Exception e )
			{
				Log.Warning( e, "Terrain data can't be read" );
				reader = start;
				reader.Skip();
			}

			return missing( IdOf( start ).Value );
		}

		public override void Write( Utf8JsonWriter writer, StoredMaps maps, JsonSerializerOptions options )
		{
			if ( maps.Old is not null )
			{
				JsonSerializer.Serialize( writer, maps.Old, options );
				return;
			}

			if ( maps.Regions.Values.FirstOrDefault( x => x.Unread is not null ) is { } unread )
			{
				unread.Unread.WriteTo( writer, options );
				return;
			}

			writer.WriteStartObject();
			foreach ( var (position, region) in maps.Regions )
			{
				writer.WritePropertyName( Name( position ) );
				JsonSerializer.Serialize( writer, region, options );
			}

			writer.WriteEndObject();
		}
	}
}
