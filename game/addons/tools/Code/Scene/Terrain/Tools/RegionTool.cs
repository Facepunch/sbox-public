namespace Editor.TerrainEditor;

/// <summary>
/// Adds ground beside what the terrain has, a square region at a time. Drag to add several. Generate, import, export and
/// resample the whole terrain here too.<br/> <br/>
/// <b>Ctrl</b> - remove them
/// </summary>
[Title( "Regions" )]
[Icon( "grid_on" )]
[Alias( "tools.terrain.regions" )]
[Group( "1" )]
[Order( 0 )]
public class RegionTool : EditorTool
{
	static readonly Vector2Int[] Sides = [new( -1, 0 ), new( 1, 0 ), new( 0, -1 ), new( 0, 1 )];

	readonly TerrainEditorTool _parent;

	// What's been dragged over so far, in order. Each one to add is beside the terrain or one before it
	readonly List<Vector2Int> _picked = new();
	Terrain _dragging;
	bool _removing;

	// Where more can go, with the height of the ground beside it
	readonly Dictionary<Vector2Int, float> _open = new();
	(TerrainStorage, int, float, float, int, bool) _openFor;

	public RegionTool( TerrainEditorTool parent )
	{
		_parent = parent;
	}

	public override void OnDisabled()
	{
		_picked.Clear();
		_dragging = null;
	}

	public override void OnUpdate()
	{
		var terrain = _parent.Terrain;
		if ( _dragging is not null && (terrain != _dragging || !Gizmo.IsLeftMouseDown) ) Apply();
		if ( !terrain.IsValid() || terrain.Storage is null ) return;

		if ( _dragging is null ) _removing = Gizmo.IsCtrlPressed;
		FindOpen( terrain );

		var hovered = Hovered( terrain );
		if ( hovered is { } region && Gizmo.IsLeftMouseDown )
		{
			_dragging = terrain;
			if ( CanPick( terrain.Storage, region ) ) _picked.Add( region );
		}

		Draw( terrain, hovered );
	}

	// There's always one left
	bool CanPick( TerrainStorage storage, Vector2Int region ) => !_picked.Contains( region )
		&& (_removing ? storage.HasRegion( region ) && _picked.Count + 1 < storage.Regions.Count : _open.ContainsKey( region ));

	void Apply()
	{
		var terrain = _dragging;
		var picked = _picked.ToArray();
		_dragging = null;
		_picked.Clear();
		if ( picked.Length == 0 || !terrain.IsValid() || terrain.Storage is null ) return;

		var title = $"{(_removing ? "Remove" : "Add")} Terrain Region{(picked.Length > 1 ? "s" : "")}";
		TerrainUndo.Change( terrain, title, Terrain.SyncFlags.Height | Terrain.SyncFlags.Control, storage =>
		{
			foreach ( var region in picked )
			{
				if ( _removing ) storage.RemoveRegion( region );
				else if ( storage.CanAddRegion( region ) ) storage.AddRegion( region );
			}
		}, replaces: true );
	}

	void FindOpen( Terrain terrain )
	{
		var storage = terrain.Storage;
		var now = (storage, storage.MapsRevision, storage.TerrainSize, storage.TerrainHeight, _picked.Count, _removing);
		if ( _openFor == now ) return;

		_openFor = now;
		var picked = _picked.ToDictionary( x => x, x => _open.GetValueOrDefault( x ) );
		_open.Clear();
		if ( _removing ) return;

		var all = storage.Regions.Concat( _picked ).ToArray();
		foreach ( var region in all )
		{
			foreach ( var side in Sides )
			{
				var beside = region + side;
				if ( storage.HasRegion( beside ) || _open.ContainsKey( beside ) || !Fits( all, beside ) ) continue;
				_open[beside] = picked.TryGetValue( beside, out var was ) ? was : picked.TryGetValue( region, out var height ) ? height : EdgeHeight( terrain, region, side );
			}
		}
	}

	static bool Fits( Vector2Int[] regions, Vector2Int another )
	{
		int Span( Func<Vector2Int, int> along ) => Math.Max( regions.Max( along ), along( another ) ) - Math.Min( regions.Min( along ), along( another ) ) + 1;
		return Math.Max( Span( x => x.x ), Span( x => x.y ) ) <= TerrainStorage.MaxRegionsPerSide;
	}

	/// <summary>How high the ground is on average along one side of a region.</summary>
	static float EdgeHeight( Terrain terrain, Vector2Int region, Vector2Int side )
	{
		const int count = 8;
		var bounds = terrain.RegionBounds( region );
		var size = bounds.Size.x;
		var total = 0f;
		for ( int i = 0; i < count; i++ )
		{
			var along = (i + 0.5f) / count;
			var at = new Vector3( side.x == 0 ? along : side.x < 0 ? 0.01f : 0.99f, side.y == 0 ? along : side.y < 0 ? 0.01f : 0.99f ) * size;
			var top = bounds.Mins + at.WithZ( bounds.Size.z * 1.01f );
			var ray = new Ray( top, Vector3.Down ).ToWorld( terrain.WorldTransform );
			var length = terrain.WorldTransform.PointToWorld( top ).Distance( terrain.WorldTransform.PointToWorld( top.WithZ( -bounds.Size.z * 0.01f ) ) );
			if ( terrain.RayIntersects( ray, length, out var position ) ) total += position.z;
		}

		return total / count;
	}

	/// <summary>The region under the cursor, or the place for one.</summary>
	Vector2Int? Hovered( Terrain terrain )
	{
		var ray = Gizmo.CurrentRay.ToLocal( terrain.WorldTransform );
		Vector2Int? hovered = null;
		var nearest = float.MaxValue;
		if ( terrain.RayIntersects( Gizmo.CurrentRay, Gizmo.RayDepth, out var position ) )
		{
			hovered = terrain.RegionAt( terrain.WorldTransform.PointToWorld( position ) );
			nearest = position.Distance( ray.Position );
		}

		foreach ( var (region, height) in _open )
		{
			var distance = (height - ray.Position.z) / ray.Forward.z;
			if ( !(distance > 0) || distance >= nearest ) continue;

			var at = ray.Project( distance );
			var bounds = terrain.RegionBounds( region );
			if ( at.x < bounds.Mins.x || at.x >= bounds.Maxs.x || at.y < bounds.Mins.y || at.y >= bounds.Maxs.y ) continue;

			hovered = region;
			nearest = distance;
		}

		return hovered;
	}

	void Draw( Terrain terrain, Vector2Int? hovered )
	{
		using var scope = Gizmo.Scope( "TerrainRegions", terrain.WorldTransform );
		Gizmo.Draw.IgnoreDepth = true;

		if ( _removing )
		{
			foreach ( var region in terrain.Storage.Regions )
			{
				if ( region != hovered && !_picked.Contains( region ) ) continue;

				Gizmo.Draw.Color = Theme.Red;
				Gizmo.Draw.LineThickness = 3;
				Gizmo.Draw.LineBBox( terrain.RegionBounds( region ) );
				Gizmo.Draw.Color = Theme.Red.WithAlpha( 0.12f );
				Gizmo.Draw.SolidBox( terrain.RegionBounds( region ) );
			}

			return;
		}

		foreach ( var (region, height) in _open )
		{
			var lit = region == hovered || _picked.Contains( region );
			var bounds = terrain.RegionBounds( region );
			var size = bounds.Size.x;
			var center = bounds.Center.WithZ( height );

			// Not quite touching, so squares beside each other are easy to tell apart
			Vector3 x = new( size * 0.49f, 0 ), y = new( 0, size * 0.49f );
			if ( lit )
			{
				Gizmo.Draw.Color = Color.White.WithAlpha( 0.15f );
				Gizmo.Draw.SolidTriangle( center - x - y, center + x - y, center + x + y );
				Gizmo.Draw.SolidTriangle( center - x - y, center + x + y, center - x + y );
			}

			Gizmo.Draw.Color = Color.White.WithAlpha( lit ? 0.9f : 0.3f );
			Gizmo.Draw.LineThickness = lit ? 3 : 1.5f;
			Gizmo.Draw.Line( center - x - y, center + x - y );
			Gizmo.Draw.Line( center + x - y, center + x + y );
			Gizmo.Draw.Line( center + x + y, center - x + y );
			Gizmo.Draw.Line( center - x + y, center - x - y );
			Gizmo.Draw.Line( center - x * 0.12f, center + x * 0.12f );
			Gizmo.Draw.Line( center - y * 0.12f, center + y * 0.12f );
		}
	}
}
