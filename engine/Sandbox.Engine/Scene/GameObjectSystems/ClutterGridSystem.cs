namespace Sandbox.Clutter;

/// <summary>
/// Game object system that manages clutter generation.
/// Handles infinite streaming layers and executes generation jobs.
/// </summary>
public sealed partial class ClutterGridSystem : GameObjectSystem
{
	/// <summary>
	/// Mapping of clutter components to their respective layers
	/// </summary>
	private readonly Dictionary<ClutterComponent, ClutterLayer> _componentToLayer = [];

	private const int MAX_JOBS_PER_FRAME = 8;
	private const int MAX_PENDING_JOBS = 100;
	private const int MAX_BODY_MS_PER_FRAME = 1;

	/// <summary>
	/// Clutter only has collision within this distance of the camera. 0 keeps collision everywhere.
	/// Every clutter instance in range keeps its own physics body, so a larger radius (or 0) increases RAM usage.
	/// </summary>
	[Property]
	public float PhysicsRadius { get; set; } = 4096f;

	private readonly List<ClutterGenerationJob> _pendingJobs = [];
	private readonly HashSet<ClutterTile> _pendingTiles = [];

	// Where each one's ground is too: when that changes, what's on the old ground has to go
	private readonly Dictionary<Terrain, (Action<Terrain.SyncFlags, RectInt> Handler, TerrainStorage Storage, Transform Transform, BBox Bounds)> _subscribedTerrains = [];
	private readonly HashSet<MapInstance> _subscribedMaps = [];
	private Vector3 _lastCameraPosition;
	private BBox? _sceneBounds;

	// Reused by the update path so an idle scene doesn't allocate.
	private readonly List<ClutterComponent> _activeInfinite = [];
	private readonly List<ClutterComponent> _componentsToRemove = [];
	private readonly List<Terrain> _sceneTerrains = [];
	private readonly List<MapInstance> _sceneMaps = [];
	private readonly HashSet<ClutterLayer> _layersToRebuild = [];
	private readonly List<ClutterLayer> _collisionLayers = [];
	private int _firstCollisionLayer;

	/// <summary>
	/// Storage for painted clutter model instances.
	/// Serialized with the scene - this is the source of truth for painted clutter.
	/// </summary>
	[Property, Hide]
	public ClutterStorage Storage
	{
		get;
		set
		{
			field = value ?? new();
			_dirty = true;
		}
	} = new();

	/// <summary>
	/// Layer for rendering painted model instances from Storage.
	/// This is transient - rebuilt from Storage on scene load.
	/// </summary>
	private ClutterLayer _painted;

	private bool _dirty = false;

	public ClutterGridSystem( Scene scene ) : base( scene )
	{
		Listen( Stage.FinishUpdate, 0, OnUpdate, "ClutterGridSystem.Update" );
		Listen( Stage.SceneLoaded, 0, RestorePaintedLayer, "ClutterGridSystem.RestorePainted" );
	}

	public override void Dispose()
	{
		base.Dispose();

		foreach ( var (terrain, (handler, _, _, _)) in _subscribedTerrains )
			if ( terrain.IsValid() ) terrain.OnTerrainModified -= handler;
		_subscribedTerrains.Clear();

		foreach ( var map in _subscribedMaps )
		{
			if ( !map.IsValid() ) continue;
			map.OnMapLoaded -= InvalidateSceneBounds;
			map.OnMapUnloaded -= InvalidateSceneBounds;
		}
		_subscribedMaps.Clear();

		_painted?.ClearAllTiles();
		_painted = null;

		foreach ( var layer in _componentToLayer.Values )
			layer.ClearAllTiles();

		_componentToLayer.Clear();
	}

	/// <summary>
	/// Check for new terrains, queue generation/cleanup jobs, and process pending jobs.
	/// </summary>
	private void OnUpdate()
	{
		var camera = GetActiveCamera();
		if ( camera is not null )
		{
			_lastCameraPosition = camera.WorldPosition;
			SubscribeToWorldGeometry();
			UpdateInfiniteLayers( _lastCameraPosition );
			ProcessJobs();
		}

		if ( _dirty )
		{
			RebuildPaintedLayer();
			_dirty = false;
		}

		_painted?.RebuildIfDirty();

		foreach ( var (component, layer) in _componentToLayer )
		{
			if ( component.IsValid() && !component.Infinite )
				layer.RebuildIfDirty();
		}

		// Collision follows the camera. Without one (dedicated server) every tile keeps its bodies.
		Vector3? collisionCenter = camera is null ? null : _lastCameraPosition;
		var deadline = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency * MAX_BODY_MS_PER_FRAME / 1000;

		_collisionLayers.Clear();
		if ( _painted is not null )
			_collisionLayers.Add( _painted );
		_collisionLayers.AddRange( _componentToLayer.Values );

		// Another one is first each time, so that one with a lot of bodies to make doesn't have the others wait for them all
		_firstCollisionLayer++;
		for ( int i = 0; i < _collisionLayers.Count; i++ )
			_collisionLayers[(int)((uint)(_firstCollisionLayer + i) % _collisionLayers.Count)].UpdateCollision( collisionCenter, PhysicsRadius, deadline );
	}

	private void RestorePaintedLayer()
	{
		InvalidateSceneBounds();
		RebuildPaintedLayer();
		_dirty = false;
	}

	/// <summary>
	/// The scene's bounds, the vertical span of clutter ground traces. Walking the scene for them takes milliseconds on
	/// a big map, once per tile, so they're kept until a terrain or map appears, changes or leaves.
	/// </summary>
	internal BBox SceneBounds => _sceneBounds ??= Scene.GetBounds();

	internal void InvalidateSceneBounds() => _sceneBounds = null;

	private void SubscribeToWorldGeometry()
	{
		_sceneTerrains.Clear();
		Scene.GetAll( _sceneTerrains );

		foreach ( var terrain in _sceneTerrains )
		{
			if ( !terrain.Active ) continue;

			var (transform, bounds) = (terrain.WorldTransform, GetWorldBounds( terrain ));
			if ( _subscribedTerrains.TryGetValue( terrain, out var last ) )
			{
				if ( last.Storage == terrain.Storage && last.Transform == transform && last.Bounds == bounds ) continue;

				InvalidateTilesInBounds( last.Bounds );
			}
			else
			{
				var modified = terrain;
				last.Handler = ( _, region ) => OnTerrainModified( modified, region );
				terrain.OnTerrainModified += last.Handler;
			}

			_subscribedTerrains[terrain] = (last.Handler, terrain.Storage, transform, bounds);
			InvalidateSceneBounds();
			InvalidateTilesInBounds( bounds );
		}

		foreach ( var (terrain, (handler, _, _, bounds)) in _subscribedTerrains )
		{
			if ( terrain.IsValid() && terrain.Active ) continue;

			_subscribedTerrains.Remove( terrain );
			terrain.OnTerrainModified -= handler;
			InvalidateSceneBounds();
			InvalidateTilesInBounds( bounds );
		}

		// Maps load lazily, after the scene
		_sceneMaps.Clear();
		Scene.GetAll( _sceneMaps );

		foreach ( var map in _sceneMaps )
		{
			if ( _subscribedMaps.Add( map ) )
			{
				map.OnMapLoaded += InvalidateSceneBounds;
				map.OnMapUnloaded += InvalidateSceneBounds;
				InvalidateSceneBounds();
			}
		}

		if ( _subscribedMaps.RemoveWhere( m => !m.IsValid() ) > 0 )
			InvalidateSceneBounds();
	}

	private void UpdateActiveComponents( List<ClutterComponent> components, Vector3 cameraPosition )
	{
		foreach ( var component in components )
		{
			var settings = component.GetCurrentSettings();
			if ( !settings.IsValid )
				continue;

			var layer = GetOrCreateLayer( component, settings );
			layer.UpdateSettings( settings );

			foreach ( var job in layer.UpdateTiles( cameraPosition ) )
				QueueJob( job );
		}
	}

	private void RemoveInactiveComponents( List<ClutterComponent> activeInfiniteComponents )
	{
		_componentsToRemove.Clear();

		foreach ( var component in _componentToLayer.Keys )
		{
			if ( !component.IsValid() || (component.Infinite && !activeInfiniteComponents.Contains( component )) )
				_componentsToRemove.Add( component );
		}

		foreach ( var component in _componentsToRemove )
		{
			_componentToLayer[component].ClearAllTiles();
			_componentToLayer.Remove( component );
		}
	}

	private void UpdateInfiniteLayers( Vector3 cameraPosition )
	{
		_activeInfinite.Clear();
		Scene.GetAll( _activeInfinite );
		_activeInfinite.RemoveAll( static c => !c.Active || !c.Infinite );

		RemoveInactiveComponents( _activeInfinite );
		UpdateActiveComponents( _activeInfinite, cameraPosition );
	}

	/// <summary>
	/// Queues a generation job for processing.
	/// </summary>
	internal void QueueJob( ClutterGenerationJob job )
	{
		if ( !job.Parent.IsValid() )
			return;

		// Prevent duplicate jobs for the same tile
		if ( job.Tile is not null && !_pendingTiles.Add( job.Tile ) )
			return;

		_pendingJobs.Add( job );
	}

	/// <summary>
	/// Removes a tile from pending set (called when tile is destroyed).
	/// </summary>
	internal void RemovePendingTile( ClutterTile tile )
	{
		_pendingTiles.Remove( tile );
		_pendingJobs.RemoveAll( job => job.Tile == tile );
	}

	/// <summary>
	/// Clears all tiles for a specific component.
	/// </summary>
	public void ClearComponent( ClutterComponent component )
	{
		// Remove any pending jobs for this component (both tile and volume jobs)
		_pendingJobs.RemoveAll( job => job.Parent == component.GameObject );

		if ( _componentToLayer.Remove( component, out var layer ) )
		{
			layer.ClearAllTiles();
		}
	}

	/// <summary>
	/// Invalidates the tile at the given world position for a component, causing it to regenerate.
	/// </summary>
	public void InvalidateTileAt( ClutterComponent component, Vector3 worldPosition )
	{
		if ( _componentToLayer.TryGetValue( component, out var layer ) )
		{
			layer.InvalidateTile( worldPosition );
		}
	}

	/// <summary>
	/// Invalidates all tiles within the given bounds for a component, causing them to regenerate.
	/// </summary>
	public void InvalidateTilesInBounds( ClutterComponent component, BBox bounds )
	{
		if ( _componentToLayer.TryGetValue( component, out var layer ) )
		{
			layer.InvalidateTilesInBounds( bounds );
		}
	}

	/// <summary>
	/// Invalidates all tiles within the given bounds for ALL infinite clutter components.
	/// Useful for terrain painting where you want to refresh all clutter layers.
	/// </summary>
	public void InvalidateTilesInBounds( BBox bounds )
	{
		foreach ( var layer in _componentToLayer.Values )
		{
			layer.InvalidateTilesInBounds( bounds );
		}
	}

	private void OnTerrainModified( Terrain terrain, RectInt region )
	{
		// Sculpting moves the terrain's height, which ground traces span
		InvalidateSceneBounds();

		InvalidateTilesInBounds( TerrainRegionToWorldBounds( terrain, region ) );
	}

	private static BBox GetWorldBounds( Terrain terrain )
	{
		if ( terrain.Storage is not { } storage )
			return new BBox( terrain.WorldPosition, terrain.WorldPosition );

		return TerrainRegionToWorldBounds( terrain, new RectInt( 0, 0, storage.Resolution, storage.Resolution ) );
	}

	private static BBox TerrainRegionToWorldBounds( Terrain terrain, RectInt region )
	{
		var terrainTransform = terrain.MapTransform;
		var storage = terrain.Storage;

		// Convert pixel coordinates to normalized (0-1) coordinates
		var minNorm = new Vector2(
			(float)region.Left / storage.Resolution,
			(float)region.Top / storage.Resolution
		);
		var maxNorm = new Vector2(
			(float)region.Right / storage.Resolution,
			(float)region.Bottom / storage.Resolution
		);

		var terrainSize = storage.TerrainSize;
		var minLocal = new Vector3( minNorm.x * terrainSize, minNorm.y * terrainSize, 0f );
		var maxLocal = new Vector3( maxNorm.x * terrainSize, maxNorm.y * terrainSize, storage.TerrainHeight );

		return new BBox( minLocal, maxLocal ).Transform( terrainTransform );
	}

	internal CameraComponent GetActiveCamera()
	{
		if ( Scene.IsEditor )
		{
			var editorCamera = Application.Editor?.Camera;
			if ( editorCamera.IsValid() )
				return editorCamera;
		}

		return Scene.Camera;
	}

	internal ClutterLayer GetOrCreateLayer( ClutterComponent component, ClutterSettings settings )
	{
		if ( _componentToLayer.TryGetValue( component, out var layer ) )
			return layer;

		layer = new ClutterLayer( settings, component.GameObject, this );
		_componentToLayer[component] = layer;
		return layer;
	}

	private int _lastSortedJobCount = 0;

	private void ProcessJobs()
	{
		if ( _pendingJobs.Count == 0 )
			return;

		// Track which layers had tiles populated
		_layersToRebuild.Clear();

		_pendingJobs.RemoveAll( job =>
			!job.Parent.IsValid() ||
			job.Tile?.IsPopulated == true
		);

		// Only sort when job count changes significantly (avoid sorting every frame)
		if ( Math.Abs( _pendingJobs.Count - _lastSortedJobCount ) > 50 || _lastSortedJobCount == 0 )
		{
			_pendingJobs.Sort( ( a, b ) =>
			{
				// Use tile bounds for infinite mode, job bounds for volume mode
				var distA = a.Tile != null
					? a.Tile.Bounds.Center.Distance( _lastCameraPosition )
					: a.Bounds.Center.Distance( _lastCameraPosition );
				var distB = b.Tile != null
					? b.Tile.Bounds.Center.Distance( _lastCameraPosition )
					: b.Bounds.Center.Distance( _lastCameraPosition );
				return distA.CompareTo( distB );
			} );
			_lastSortedJobCount = _pendingJobs.Count;
		}

		// Process nearest tiles first
		int processed = 0;
		while ( processed < MAX_JOBS_PER_FRAME && _pendingJobs.Count > 0 )
		{
			var job = _pendingJobs[0];
			_pendingJobs.RemoveAt( 0 );

			if ( job.Tile != null )
				_pendingTiles.Remove( job.Tile );

			// Execute if still valid and not populated
			if ( job.Parent.IsValid() && job.Tile?.IsPopulated != true )
			{
				job.Execute( SceneBounds );
				processed++;

				if ( job.Layer != null )
					_layersToRebuild.Add( job.Layer );
			}
		}

		// Rebuild batches for layers that had tiles populated
		foreach ( var layer in _layersToRebuild )
		{
			layer.RebuildBatches();
		}

		var infiniteJobs = 0;
		foreach ( var job in _pendingJobs )
			if ( job.Tile != null ) infiniteJobs++;

		// Drop the furthest queued tiles. Sorted by distance, so walking back from the end takes those.
		for ( int i = _pendingJobs.Count - 1; i >= 0 && infiniteJobs > MAX_PENDING_JOBS; i-- )
		{
			var job = _pendingJobs[i];
			if ( job.Tile == null )
				continue;

			_pendingTiles.Remove( job.Tile );
			_pendingJobs.RemoveAt( i );
			infiniteJobs--;
		}
	}

	/// <summary>
	/// Paint instance. Rebuilds on next frame update.
	/// Models are batched, Prefabs become GameObjects.
	/// </summary>
	public void Paint( ClutterEntry entry, Vector3 pos, Rotation rot, float scale = 1f )
	{
		if ( entry == null || !entry.HasAsset ) return;

		if ( entry.Prefab != null )
		{
			var go = entry.Prefab.Clone( pos, rot );
			go.WorldScale = scale;
			go.SetParent( Scene );
			go.Tags.Add( "clutter_painted" );
		}
		else if ( entry.Model != null )
		{
			Storage.AddInstance( entry.Model.ResourcePath, pos, rot, scale, entry.EnablePhysics );
			_dirty = true;
		}
	}

	/// <summary>
	/// Erase instances. Rebuilds on next frame update.
	/// Erases both model batches and prefab GameObjects.
	/// </summary>
	public void Erase( Vector3 pos, float radius )
	{
		var radiusSquared = radius * radius;
		if ( Storage.Erase( pos, radius ) > 0 )
		{
			_dirty = true;
		}

		// Only erase painted prefabs, not streamed/volume clutter
		var paintedObjects = Scene.FindAllWithTag( "clutter_painted" )
			.Where( go => go.WorldPosition.DistanceSquared( pos ) <= radiusSquared )
			.ToList();

		foreach ( var go in paintedObjects )
		{
			go.Destroy();
		}
	}

	/// <summary>
	/// Clears all painted clutter (both model instances from storage and prefab GameObjects).
	/// Does not affect clutter owned by ClutterComponent volumes.
	/// </summary>
	public void ClearAllPainted()
	{
		Storage.ClearAll();

		var paintedObjects = Scene.FindAllWithTag( "clutter_painted" ).ToList();
		foreach ( var go in paintedObjects )
		{
			go.Destroy();
		}

		_painted?.ClearAllTiles();
		_dirty = false;
	}

	/// <summary>
	/// Flush painted changes and rebuild visual batches immediately.
	/// </summary>
	public void Flush()
	{
		RebuildPaintedLayer();
		_dirty = false;
	}

	/// <summary>
	/// Rebuild the painted clutter layer from stored instances in Storage.
	/// </summary>
	private void RebuildPaintedLayer()
	{
		if ( Storage.TotalCount == 0 )
		{
			_painted?.ClearAllTiles();
			return;
		}

		// Create or reuse painted layer
		if ( _painted == null )
		{
			var settings = new ClutterSettings( 0, new ClutterDefinition() );
			// Painted storage is replaced as a whole. Keep its per-model batch count low because streaming
			// other layers can rebuild the GPU-driven draw plans for the entire world.
			_painted = new ClutterLayer( settings, null, this, chunkTiles: 128 );
		}

		// The layer owns both rendering and collision for its instances.
		_painted.PopulateFromStorage( Storage );
	}
}
