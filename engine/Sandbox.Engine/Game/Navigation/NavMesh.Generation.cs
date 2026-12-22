using Nav;
using System.Buffers;
using System.Collections.Concurrent;
using System.Threading;
using NVector3 = System.Numerics.Vector3;

namespace Sandbox.Navigation;

public sealed partial class NavMesh
{
	static readonly ProfileScope CpuUpdateCache = new( "Navigation.UpdateTileCache" );
	static readonly ProfileScope CpuLoadTiles = new( "Navigation.LoadTiles" );
	static readonly ProfileScope CpuBuildTile = new( "Navigation.BuildTile" );

	private readonly record struct TileBuild( TileJob Job, Task Task, NVector3[] Vertices, int[] Indices );

	// A library mesh with the areas and links it was given, by component, and its builds under way
	private sealed class MeshWork( Nav.NavMesh mesh )
	{
		public readonly Nav.NavMesh Mesh = mesh;
		public readonly Dictionary<NavMeshArea, (int Id, NavVolume Volume)> Areas = new();
		public readonly Dictionary<NavMeshLink, (int Id, NavLink Link)> Links = new();
		public NavMeshLink[] LinkComponents = [];
		public readonly List<TileBuild> Builds = new();
		public readonly List<List<(int X, int Y)>> Waiters = new();

		// A later request can mark an out-of-order finish dirty again before the earlier
		// caller reaches it. Retire those finishes while they're still visible.
		public void RetireCompletedTiles()
		{
			foreach ( var waiting in Waiters )
				waiting.RemoveAll( Completed );
		}

		bool Completed( (int X, int Y) tile ) => !Mesh.IsPending( tile.X, tile.Y );

		// The world an awaited call named for a tile, until that tile is given its geometry
		public readonly Dictionary<(int X, int Y), PhysicsWorld> Worlds = new();

		// For a mesh built aside: the tiles marked before its first update, less the ones built since
		public readonly HashSet<(int X, int Y)> FirstPass = new();
		public bool Started;

		// Its settings changed again: it takes no more tiles and never takes over
		public bool Abandoned;

		// Tiles whose generated links are compared with the components next, and those whose components came from a bake
		public readonly HashSet<(int X, int Y)> LinkTiles = new(), BakedLinkTiles = new();
		// Completed local changes that can invalidate a ladder's landings or clearance.
		public readonly HashSet<(int X, int Y)> LadderTiles = new();
	}

	// The mesh in use, and the one being built aside. Tile calls go to the second while there is one.
	private MeshWork live, next;

	private MeshWork Target => next ?? live;

	private readonly TileJob[] jobs = new TileJob[MaxBuilds];
	private int failedBuilds;

	// Builders own tens of MiB of working arrays each. They go when a navmesh is cleared (a
	// build under way then doesn't put its back), and all but IdleBuilders go once no build has started for IdleSeconds, or
	// once a load's screen has gone (LoadEnded).
	private static readonly ConcurrentQueue<NavBuilder> builders = new();
	private static int builderEpoch, runningBuilds;
	private static long lastBuildStart;
	internal const int IdleBuilders = 2;
	internal const double IdleSeconds = 10;

	internal static int PooledBuilders => builders.Count;

	private static int MaxBuilds => Math.Max( 2, Environment.ProcessorCount - 1 );

	// Loading a map overlaps tile geometry and builder scratch space with texture and model uploads.
	internal static int TileBudget( int available, bool loadingGame ) => loadingGame ? Math.Min( available, 8 ) : available;

	private static void RunBuild( TileJob job )
	{
		using var cpu = CpuBuildTile.Start();
		var epoch = Volatile.Read( ref builderEpoch );
		if ( !builders.TryDequeue( out var builder ) ) builder = new NavBuilder();
		try { builder.Build( job ); }
		finally
		{
			if ( Volatile.Read( ref builderEpoch ) == epoch ) builders.Enqueue( builder );
			Interlocked.Decrement( ref runningBuilds );
		}
	}

	// Tiles' geometry, rented when a job is taken and returned when it's committed. Pools of their own rather than the shared
	// ones, which keep a load's large arrays for good: these are let go of with the builders.
	private static ArrayPool<NVector3> vertexPool = NewPool<NVector3>();
	private static ArrayPool<int> indexPool = NewPool<int>();
	private static ArrayPool<NVector3> VertexPool => Volatile.Read( ref vertexPool );
	private static ArrayPool<int> IndexPool => Volatile.Read( ref indexPool );
	private static ArrayPool<T> NewPool<T>() => ArrayPool<T>.Create( 1 << 24, 16 );

	// Every pooled builder and geometry array goes; builds under way drop theirs when they end
	internal static void ReleaseBuilders()
	{
		Interlocked.Increment( ref builderEpoch );
		builders.Clear();
		Volatile.Write( ref vertexPool, NewPool<NVector3>() );
		Volatile.Write( ref indexPool, NewPool<int>() );
	}

	// A load has ended: its builders and geometry go as soon as nothing builds, not IdleSeconds after
	private static bool loadEnded;

	/// <summary>
	/// A loading screen has gone. Pooled builders and tile geometry would stay live through the collection that follows a load, only to
	/// become garbage IdleSeconds later. All but <see cref="IdleBuilders"/> go now, or once the builds under way are done.
	/// Main thread.
	/// </summary>
	internal static void LoadEnded()
	{
		loadEnded = true;
		TrimIdleBuilders();
	}

	private static void TrimIdleBuilders()
	{
		if ( Volatile.Read( ref runningBuilds ) > 0 ) return;
		if ( loadEnded )
		{
			loadEnded = false;
		}
		else
		{
			if ( builders.Count <= IdleBuilders ) return;
			if ( System.Diagnostics.Stopwatch.GetElapsedTime( Interlocked.Read( ref lastBuildStart ) ).TotalSeconds < IdleSeconds ) return;
		}
		while ( builders.Count > IdleBuilders && builders.TryDequeue( out _ ) ) { }
		Volatile.Write( ref vertexPool, NewPool<NVector3>() );
		Volatile.Write( ref indexPool, NewPool<int>() );
	}

	/// <summary>
	/// Generates or regenerates the navmesh tile at the given world position.
	/// This function is thread safe but can only be called from the main thread.
	/// </summary>
	///
	/// <remarks>
	/// While most of the generation happens in parallel, this function also requires some time on the main thread.
	/// If you need to update many tiles, consider spreading the updates accross multiple frames.
	/// </remarks>
	public async Task GenerateTile( PhysicsWorld world, Vector3 worldPosition )
	{
		ThreadSafe.AssertIsMainThread();

		if ( !IsEnabled ) return;

		var waiting = new List<(int X, int Y)>();
		MarkDirty( new RectInt( WorldPositionToTilePosition( worldPosition ) ), waiting, world: world );
		await BuildTiles( world, waiting );
	}

	/// <summary>
	/// Generates or regenerates the navmesh tiles overlapping with the given bounds.
	/// This function is thread safe but can only be called from the main thread.
	/// </summary>
	///
	/// <remarks>
	/// While most of the generation happens in parallel, this function also requires some time on the main thread.
	/// If you need to update many tiles, consider spreading the updates accross multiple frames.
	/// </remarks>
	public async Task GenerateTiles( PhysicsWorld world, BBox bounds )
	{
		ThreadSafe.AssertIsMainThread();

		if ( !IsEnabled ) return;

		var waiting = new List<(int X, int Y)>();
		MarkDirty( CalculateMinMaxTileCoords( bounds ), waiting, world: world );
		await BuildTiles( world, waiting );
	}

	/// <summary>
	/// Removes the navmesh tile at the given world position.
	/// </summary>
	public void UnloadTile( Vector3 worldPosition )
	{
		ThreadSafe.AssertIsMainThread();

		if ( !IsEnabled ) return;

		var tiles = new RectInt( WorldPositionToTilePosition( worldPosition ) );
		Unload( live, tiles );
		if ( next is not null ) Unload( next, tiles );
	}

	/// <summary>
	/// Removes all navmesh tiles overlapping with the given bounds.
	/// </summary>
	public void UnloadTiles( BBox bounds )
	{
		ThreadSafe.AssertIsMainThread();

		if ( !IsEnabled ) return;

		var tiles = CalculateMinMaxTileCoords( bounds );
		Unload( live, tiles );
		if ( next is not null ) Unload( next, tiles );
	}

	private static void Unload( MeshWork work, RectInt tiles )
	{
		for ( int x = tiles.Left; x <= tiles.Right; x++ )
		{
			for ( int y = tiles.Top; y <= tiles.Bottom; y++ ) UnloadTile( work, x, y );
		}
		work.Mesh.Commit();
	}

	// A full rebuild of these tiles: the ones the mesh has outside them, from bounds that have since shrunk, go
	private static void UnloadOutside( MeshWork work, RectInt tiles )
	{
		var had = new (int X, int Y)[work.Mesh.GetStats().Tiles];
		foreach ( var (x, y) in had.AsSpan( 0, work.Mesh.GetTiles( had ) ) )
		{
			if ( x < tiles.Left || x > tiles.Right || y < tiles.Top || y > tiles.Bottom ) UnloadTile( work, x, y );
		}
		work.Mesh.Commit();
	}

	private static void UnloadTile( MeshWork work, int x, int y )
	{
		work.Mesh.RemoveTile( x, y );
		work.LadderTiles.Add( (x, y) );
		work.FirstPass.Remove( (x, y) );
		work.Worlds.Remove( (x, y) );
		if ( work.BakedLinkTiles.Remove( (x, y) ) ) work.LinkTiles.Add( (x, y) );
	}

	/// <summary>
	/// Queues the navmesh tile at the given world position for incremental generation
	/// over subsequent frames. Fire-and-forget alternative to <see cref="GenerateTile"/>.
	/// </summary>
	public void RequestTileGeneration( Vector3 worldPosition )
	{
		ThreadSafe.AssertIsMainThread();

		if ( !IsEnabled ) return;

		MarkDirty( new RectInt( WorldPositionToTilePosition( worldPosition ) ) );
	}

	/// <summary>
	/// Queues all navmesh tiles overlapping with the given bounds for incremental generation
	/// over subsequent frames. Fire-and-forget alternative to <see cref="GenerateTiles"/>.
	/// </summary>
	public void RequestTilesGeneration( BBox bounds )
	{
		ThreadSafe.AssertIsMainThread();

		if ( !IsEnabled ) return;

		MarkDirty( CalculateMinMaxTileCoords( bounds ) );
	}

	internal Vector2Int WorldPositionToTilePosition( Vector3 worldPosition )
	{
		return new Vector2Int( (int)MathF.Floor( worldPosition.x / TileSizeXYWorldSpace ), (int)MathF.Floor( worldPosition.y / TileSizeXYWorldSpace ) );
	}

	internal Vector3 TilePositionToWorldPosition( Vector2Int tilePosition )
	{
		return new Vector3( (tilePosition.x + 0.5f) * TileSizeXYWorldSpace, (tilePosition.y + 0.5f) * TileSizeXYWorldSpace, 0 );
	}

	// Limits a box while there are no bounds: 512 tiles each way
	private static readonly BBox worldLimit = BBox.FromPositionAndSize( 0, 512 * TileSizeXYWorldSpace - CellSize );

	internal RectInt CalculateMinMaxTileCoords( BBox bounds )
	{
		var limit = CustomBounds || boundsKnown ? Bounds : worldLimit;
		var coordMin = WorldPositionToTilePosition( Vector3.Max( bounds.Mins, limit.Mins ) );
		var coordMax = WorldPositionToTilePosition( Vector3.Min( bounds.Maxs, limit.Maxs ) );

		return new RectInt( coordMin, coordMax - coordMin );
	}

	// Rebuilds these tiles from geometry, apart from the ones a bake covers. An awaiting caller passes the list and its world.
	private void MarkDirty( RectInt tiles, List<(int X, int Y)> waiting = null, RectInt? baked = null, PhysicsWorld world = null )
	{
		var work = Target;
		work.RetireCompletedTiles();

		// Match the row order used by TakeJobs for generated links so progress follows the build.
		for ( int y = tiles.Top; y <= tiles.Bottom; y++ )
		{
			for ( int x = tiles.Left; x <= tiles.Right; x++ )
			{
				if ( baked is RectInt done && x >= done.Left && x <= done.Right && y >= done.Top && y <= done.Bottom ) continue;
				work.Mesh.MarkDirty( x, y );
				waiting?.Add( (x, y) );
				if ( world is not null ) work.Worlds[(x, y)] = world;
				if ( !work.Started ) work.FirstPass.Add( (x, y) );
			}
		}
	}

	// One round of the tile flow. A mesh built aside takes over once every tile it started with has been built.
	internal void UpdateCache( PhysicsWorld world )
	{
		using var cpu = CpuUpdateCache.Start();
		ThreadSafe.AssertIsMainThread();

		if ( live is null ) return;

		CurrentPrices();
		if ( generatedRoot is not null && (!generatedRoot.IsValid() || generatedRoot.IsDestroyed) ) RestoreGeneratedLinks();
		UpdateTiles( live, world );
		if ( next is not null )
		{
			UpdateTiles( next, world );
			if ( next.FirstPass.Count == 0 && !next.Abandoned )
			{
				live = next;
				next = null;
				bakedTiles = null;
				TakeOverLinks();
				Publish();
			}
		}

		UpdateLadderLinks( world );
		ReadLinkEnds();
		TrimIdleBuilders();
	}

	private void UpdateTiles( MeshWork work, PhysicsWorld world )
	{
		work.Started = true;
		UpdateAreas( work );
		UpdateLinks( work );

		int done = 0;
		for ( int i = work.Builds.Count - 1; i >= 0; i-- )
		{
			var build = work.Builds[i];
			if ( !build.Task.IsCompleted ) continue;
			work.Builds.RemoveAt( i );
			if ( build.Vertices is not null ) VertexPool.Return( build.Vertices );
			if ( build.Indices is not null ) IndexPool.Return( build.Indices );

			if ( build.Task.IsFaulted )
			{
				// The tile goes, or it would be built forever
				Log.Warning( build.Task.Exception, $"Navmesh: Exception while generating tile {build.Job.X},{build.Job.Y}" );
				work.Mesh.RemoveTile( build.Job.X, build.Job.Y );
				work.LadderTiles.Add( (build.Job.X, build.Job.Y) );
				failedBuilds++;
			}
			jobs[done++] = build.Job;
		}

		// Also publishes link changes and removed tiles
		using ( CpuLoadTiles.Start() )
			failedBuilds += work.Mesh.Commit( jobs.AsSpan( 0, done ) );

		for ( int i = 0; i < done; i++ )
		{
			var job = jobs[i];
			// Cached jobs with unchanged areas and seam-only jobs do not change ladder landings.
			if ( job.Status is TileJobStatus.Built or TileJobStatus.Failed ) work.LadderTiles.Add( (job.X, job.Y) );
			// A job that came back asking for geometry built nothing, and its tile gets another
			if ( job.Status != TileJobStatus.NeedsGeometry ) work.FirstPass.Remove( (job.X, job.Y) );
			if ( job.Status == TileJobStatus.Failed ) Log.Warning( $"Navmesh: tile {job.X},{job.Y} was not built: {job.Error}" );
			// The mesh reports nothing for a baked tile built again without links
			if ( job.NeedsGeometry && (job.Status is TileJobStatus.Built or TileJobStatus.Unchanged) && work.BakedLinkTiles.Remove( (job.X, job.Y) ) ) work.LinkTiles.Add( (job.X, job.Y) );
		}
		UpdateGeneratedLinks( work );

		var budget = TileBudget( jobs.Length, LoadingScreen.IsVisible && !Application.IsEditor && !Application.IsDedicatedServer && !Application.IsHeadless );
		int taken = work.Abandoned ? 0 : work.Mesh.TakeJobs( jobs.AsSpan( 0, Math.Max( 0, budget - work.Builds.Count ) ) );

		// Bodies are judged once per batch; a tag changed meanwhile counts from the next
		relevantBodies.Clear();
		for ( int i = 0; i < taken; i++ )
		{
			var job = jobs[i];
			if ( CustomBounds )
			{
				job.MinZ = Bounds.Mins.z;
				job.MaxZ = Bounds.Maxs.z;
			}

			// A job that only judges generated links across tile borders needs no geometry and is named after a tile it does not build
			NVector3[] vertices = null;
			int[] indices = null;
			if ( job.NeedsGeometry )
			{
				if ( !work.Worlds.Remove( (job.X, job.Y), out var tileWorld ) ) tileWorld = world;
				CollectGeometry( tileWorld, job, out vertices, out indices );
			}

			Interlocked.Increment( ref runningBuilds );
			Interlocked.Exchange( ref lastBuildStart, System.Diagnostics.Stopwatch.GetTimestamp() );
			var task = Task.Run( () => RunBuild( job ) );
			work.Builds.Add( new TileBuild( job, task, vertices, indices ) );
		}
		relevantBodies.Clear();
		Array.Clear( jobs );
	}

	// Runs the tile flow until these tiles are built and in the mesh in use
	private async Task BuildTiles( PhysicsWorld world, List<(int X, int Y)> waiting )
	{
		var work = Target;
		int total = waiting.Count;
		waiting.Reverse();
		work.Waiters.Add( waiting );
		try
		{
			while ( work == live || work == next )
			{
				UpdateCache( world );

				// One pending tile is enough to keep waiting. Pop in build order without
				// scanning and shifting the whole map every time a handful of jobs complete.
				while ( waiting.Count > 0 && !work.Mesh.IsPending( waiting[^1].X, waiting[^1].Y ) )
					waiting.RemoveAt( waiting.Count - 1 );

				if ( total > 0 && LoadingScreen.IsVisible ) LoadProgress.Report( (double)(total - waiting.Count) / total );
				if ( (waiting.Count == 0 && work == live) || work.Builds.Count == 0 ) return;

				await Task.WhenAny( work.Builds.Select( build => build.Task ) );
				await GameTask.MainThread();
			}
		}
		finally
		{
			work.Waiters.Remove( waiting );
		}
	}

	// For the debug draw and tests
	private readonly List<NVector3> polyVertices = new();
	private readonly List<int> polyVertexCounts = new();
	private readonly List<byte> polyAreas = new();

	internal int GetPolyCount( Vector2Int tilePosition )
	{
		ReadPolygons( tilePosition );
		return polyVertexCounts.Count;
	}

	internal IEnumerable<Vector3> GetPolyVerts( Vector2Int tilePosition, int polyIndex )
	{
		ReadPolygons( tilePosition );
		if ( polyIndex >= polyVertexCounts.Count ) return [];
		int first = polyVertexCounts.Take( polyIndex ).Sum();
		return polyVertices.Skip( first ).Take( polyVertexCounts[polyIndex] ).Select( vertex => (Vector3)vertex ).ToArray();
	}

	private void ReadPolygons( Vector2Int tilePosition )
	{
		polyVertices.Clear();
		polyVertexCounts.Clear();
		polyAreas.Clear();
		mesh?.GetPolygons( tilePosition.x, tilePosition.y, polyVertices, polyVertexCounts, polyAreas );
	}
}
