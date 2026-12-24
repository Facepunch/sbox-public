using BitOperations = System.Numerics.BitOperations;

namespace Borealis.Shadows;

internal partial class ShadowMapper
{
	/// <summary>
	/// Cache static and settled casters on a wrapped grid for the outermost of multiple sun cascades.
	/// Camera translation exposes new strips, caster changes dirty individual cells, and moving casters draw over the cache each frame.
	/// </summary>
	internal static bool FarCascadeCache { get; set; } = true;

	/// <summary>
	/// A check (the lab's <c>-capture-walk</c>): draw the far cascade's cache whole every frame, at the window it would have
	/// kept, so a frame drawn from strips can be compared with one drawn whole.
	/// </summary>
	internal static bool FarCacheRedrawWhole { get; set; }

	/// <summary>
	/// This view's far cascade cache, for the shadow map debug view; null when its last cascade isn't cached.
	/// </summary>
	internal ShadowMap FarCacheMap { get; private set; }

	/// <summary>
	/// Cells along each side of the cached far cascade: the grid its centre snaps to and the unit it's redrawn in.
	/// </summary>
	internal const int FarCacheCells = 8;

	/// <summary>
	/// How far the sun turns, in degrees, before the cached far cascade is drawn again facing its new way. A 2,000 unit tall
	/// caster's shadow moves under one of its texels.
	/// </summary>
	const float FarCacheSunDegrees = 0.25f;

	/// <summary>
	/// How long one camera's cache is kept without being used.
	/// </summary>
	internal const float FarCacheEvictionTime = 2.0f;

	/// <summary>
	/// Half the light-space depth range about the world origin. A fixed range keeps cached texel depths comparable across camera positions.
	/// </summary>
	internal const float FarCacheDepthRange = 262144f;

	/// <summary>
	/// One camera's cached far cascade.
	/// </summary>
	internal sealed class FarCascade
	{
		internal WeakReference<object> Camera;
		internal int Level;
		internal ShadowMap Cache;

		/// <summary>
		/// The render systems that drew it (<see cref="ShadowMapper.Owner"/>): it's freed once they've all left the cache.
		/// </summary>
		internal readonly List<object> Users = new( 1 );

		/// <summary>
		/// Whether <see cref="Cache"/> holds what the rest describes.
		/// </summary>
		internal bool Valid;

		// What it was drawn for
		internal object Light;
		internal float Side, DepthRange;
		internal Rotation Rotation;
		internal Vector3 Direction;
		internal StaticFilter Filter;
		internal uint[] RenderTags, ExcludeTags;
		internal ulong SubWorlds;
		internal RenderWorldChanges Changes;
		internal long StaticRevision, SettledRevision;

		/// <summary>
		/// The cell the window it holds is centred on, in light space.
		/// </summary>
		internal long CellX, CellY;

		/// <summary>
		/// The <see cref="SettledCasters"/> stamp it was drawn at: casters that moved after it are drawn on top each frame.
		/// </summary>
		internal ulong SettledStamp, RestlessStamp;

		internal float DrawnAt;
		internal ulong DrawnFrame;
		internal ShadowMapper DrawnBy;
		internal float LastUsed;

		/// <summary>
		/// The casters drawn on top last frame that have settled since: drawn again, the cache would hold them.
		/// </summary>
		internal readonly CasterCount NewlySettled = new();

		/// <summary>
		/// Whole redraws, and cells redrawn in parts, for tests and the lab.
		/// </summary>
		internal int Draws, CellsDrawn;
	}

	/// <summary>
	/// A world's change rings the cache was drawn against.
	/// </summary>
	internal readonly record struct RenderWorldChanges( StaticCasterChanges Static, StaticCasterChanges Settled );

	/// <summary>
	/// Cells of the cached far cascade to draw this frame, [X0, X1) by [Y0, Y1) in light-space cells.
	/// </summary>
	readonly record struct CellRect( long X0, long Y0, long X1, long Y1 )
	{
		public bool Empty => X1 <= X0 || Y1 <= Y0;
		public CellRect Clip( CellRect o ) => new( Math.Max( X0, o.X0 ), Math.Max( Y0, o.Y0 ), Math.Min( X1, o.X1 ), Math.Min( Y1, o.Y1 ) );
	}

	/// <summary>
	/// What <see cref="FitFarCascade"/> decided for <see cref="RenderFarCascade"/>.
	/// </summary>
	struct FarFit
	{
		public bool Whole;
		public float Grid, Near, Range;
	}

	// Each byte holds one row of the 8 by 8 window, independent of its position in the world.
	ulong dirtyCells;
	readonly List<CellRect> farRegions = new();
	readonly List<(Vector3 Min, Vector3 Max)> farChanges = new();

	/// <summary>
	/// Each camera's cached far cascade, for tests and the lab.
	/// </summary>
	internal static IReadOnlyList<FarCascade> FarCaches => (IReadOnlyList<FarCascade>)ShadowCache.OfCurrent?.FarCascades ?? [];

	/// <summary>
	/// The camera's cached far cascade, made if it has none.
	/// </summary>
	FarCascade FarCascadeFor( object camera, int resolution, int level = 0 )
	{
		FarCascade found = null;
		foreach ( var far in cache.FarCascades )
		{
			if ( far.Level == level && far.Camera.TryGetTarget( out var c ) && c == camera ) { found = far; break; }
		}

		if ( found is null )
		{
			found = new FarCascade { Level = level, Camera = new WeakReference<object>( camera ) };
			cache.FarCascades.Add( found );
		}

		if ( !found.Users.Contains( Owner ) ) found.Users.Add( Owner );
		if ( found.Cache is null || found.Cache.Resolution != resolution )
		{
			found.Cache?.Dispose();
			found.Cache = new ShadowMap( cache.Device, resolution, false, TextureFormat.D32 );
			found.Valid = false;
		}

		found.LastUsed = RealTime.Now;
		return found;
	}

	/// <summary>
	/// Fit the camera's cached far cascade for this frame and work out which of its cells to draw: all of them when it's new,
	/// the sun has turned <see cref="FarCacheSunDegrees"/>, its settings or <paramref name="distance"/> changed, the camera moved a
	/// whole window or cast casters have settled; otherwise the strip the camera's move brought in, and the cells changed
	/// casters cover. Unlike the view-frustum splits, the cached sphere is centred on the camera, so its
	/// radius uses the full world distance with distant levels and the fitted distance otherwise.
	/// </summary>
	Cascade FitFarCascade( FarCascade far, in ShadowViewInfo view, in ShadowLight light, StaticFilter filter, RenderWorldChanges changes, float distance, bool extended, out FarFit fit )
	{
		// The camera can be half a cell from the centre on each axis, and a sphere of the distance around it must fit
		var side = distance * 2.0f / (1.0f - 1.0f / FarCacheCells);
		var grid = side / FarCacheCells;
		var depthRange = extended ? FarCacheDepthRange : CasterDistance;

		var renderTags = view.RenderTags ?? [];
		var excludeTags = view.ExcludeTags ?? [];

		var whole = !far.Valid || far.Light != light.Key || far.Side != side || far.DepthRange != depthRange || far.Filter != filter || far.SubWorlds != view.SubWorlds
			|| !SameTags( far.RenderTags, renderTags ) || !SameTags( far.ExcludeTags, excludeTags ) || far.Changes != changes;

		// The sun as it was drawn, until it has turned enough to show
		var turned = Vector3.Dot( far.Direction, light.Direction ) < MathF.Cos( FarCacheSunDegrees * MathF.PI / 180.0f );
		whole |= turned;
		var rotation = whole ? light.Direction.EulerAngles.ToRotation() : far.Rotation;

		Vector3 right = rotation.Right, up = rotation.Up, forward = rotation.Forward;
		var camera = view.CameraPosition;
		var cellX = (long)MathF.Round( Vector3.Dot( camera, right ) / grid );
		var cellY = (long)MathF.Round( Vector3.Dot( camera, up ) / grid );

		whole |= FarCacheRedrawWhole;
		whole |= Math.Abs( cellX - far.CellX ) >= FarCacheCells || Math.Abs( cellY - far.CellY ) >= FarCacheCells;

		// Casters drawn on top every frame have settled: draw them into the cache, but not more often than they settle
		whole |= far.NewlySettled.Value > 0 && RealTime.Now - far.DrawnAt >= SettledCasters.Seconds;

		const int half = FarCacheCells / 2;
		var window = new CellRect( cellX - half, cellY - half, cellX + half, cellY + half );
		farRegions.Clear();
		dirtyCells = 0;
		if ( !whole )
		{
			// The strip the move brought in: new columns over the whole window, then new rows (between the old and new Y edges)
			// over the columns it kept
			var old = new CellRect( far.CellX - half, far.CellY - half, far.CellX + half, far.CellY + half );
			if ( cellX > far.CellX ) MarkCells( window, window with { X0 = old.X1 } );
			if ( cellX < far.CellX ) MarkCells( window, window with { X1 = old.X0 } );
			var kept = window.Clip( old );
			if ( cellY > far.CellY ) MarkCells( window, kept with { Y0 = old.Y1, Y1 = window.Y1 } );
			if ( cellY < far.CellY ) MarkCells( window, kept with { Y0 = window.Y0, Y1 = old.Y0 } );

			// Cells changed casters cover, where they were and are
			whole |= !AddChangedCells( changes.Static, far.StaticRevision, window, right, up, grid );
			whole |= !AddChangedCells( changes.Settled, far.SettledRevision, window, right, up, grid );
			if ( far.Level != 0 && light.World is not null && view.Camera is RenderView root )
				AddNewlySettled( light.World, root, far, window, right, up, grid );

			if ( !whole ) CollectRegions( window );
		}

		if ( whole )
		{
			farRegions.Clear();
			farRegions.Add( window );
			far.Valid = true;
			far.Light = light.Key;
			far.Side = side;
			far.DepthRange = depthRange;
			far.Rotation = rotation;
			far.Direction = light.Direction;
			far.Filter = filter;
			far.RenderTags = renderTags.Length == 0 ? [] : (uint[])renderTags.Clone();
			far.ExcludeTags = excludeTags.Length == 0 ? [] : (uint[])excludeTags.Clone();
			far.SubWorlds = view.SubWorlds;
			far.Changes = changes;
			far.SettledStamp = SettledCasters.Stamp;
			far.RestlessStamp = SettledCasters.RestlessStamp;
			far.DrawnAt = RealTime.Now;
			far.Draws++;
		}

		if ( farRegions.Count > 0 )
		{
			far.DrawnFrame = FrameCount;
			far.DrawnBy = this;
		}

		far.CellX = cellX;
		far.CellY = cellY;
		if ( changes.Static is { } s ) far.StaticRevision = s.Revision;
		if ( changes.Settled is { } t ) far.SettledRevision = t.Revision;

		// One depth encoding for every window (FarCacheDepthRange)
		var near = -depthRange;
		var range = depthRange * 2.0f;
		fit = new FarFit { Whole = whole, Grid = grid, Near = near, Range = range };

		return new Cascade
		{
			Origin = right * (cellX * grid) + up * (cellY * grid) + forward * near,
			Angles = rotation.Angles(),
			Near = 0f,
			Far = range,
			Width = side,
			Height = side,
			SphereCenter = camera,
			SphereRadius = distance,
		};
	}

	/// <summary>
	/// Add the window's cells that changes since <paramref name="since"/> cover to <see cref="farRegions"/>; false when the
	/// changes are too old to know.
	/// </summary>
	bool AddChangedCells( StaticCasterChanges changes, long since, CellRect window, Vector3 right, Vector3 up, float grid )
	{
		if ( changes is null || changes.Revision == since ) return true;
		if ( !changes.ChangesSince( since, farChanges ) ) return false;

		foreach ( var (min, max) in farChanges )
			AddBounds( (min + max) * 0.5f, (max - min) * 0.5f, window, right, up, grid );

		return true;
	}

	// The box's extent across the light, in cells.
	void AddBounds( Vector3 center, Vector3 extents, CellRect window, Vector3 right, Vector3 up, float grid )
	{
		var x = Vector3.Dot( center, right );
		var y = Vector3.Dot( center, up );
		var ex = MathF.Abs( extents.x * right.x ) + MathF.Abs( extents.y * right.y ) + MathF.Abs( extents.z * right.z );
		var ey = MathF.Abs( extents.x * up.x ) + MathF.Abs( extents.y * up.y ) + MathF.Abs( extents.z * up.z );
		var cells = new CellRect( (long)MathF.Floor( (x - ex) / grid ), (long)MathF.Floor( (y - ey) / grid ), (long)MathF.Floor( (x + ex) / grid ) + 1, (long)MathF.Floor( (y + ey) / grid ) + 1 ).Clip( window );
		MarkCells( window, cells );
	}

	void MarkCells( CellRect window, CellRect cells )
	{
		if ( cells.Empty ) return;
		var row = ((1ul << (int)(cells.X1 - cells.X0)) - 1) << (int)(cells.X0 - window.X0);
		for ( var y = cells.Y0; y < cells.Y1; y++ )
			dirtyCells |= row << ((int)(y - window.Y0) * FarCacheCells);
	}

	// Take the first contiguous run and extend it down through every row that contains it.
	// Even a checkerboard has a bounded number of passes and never draws an unchanged cell.
	void CollectRegions( CellRect window )
	{
		while ( dirtyCells != 0 )
		{
			var first = BitOperations.TrailingZeroCount( dirtyCells );
			var x = first % FarCacheCells;
			var y = first / FarCacheCells;
			var width = Math.Min( FarCacheCells - x, BitOperations.TrailingZeroCount( ~(dirtyCells >> first) ) );
			var run = ((1ul << width) - 1) << first;
			var end = y;
			do
			{
				dirtyCells &= ~run;
				run <<= FarCacheCells;
				end++;
			}
			while ( run != 0 && (dirtyCells & run) == run );

			farRegions.Add( new CellRect( window.X0 + x, window.Y0 + y, window.X0 + x + width, window.Y0 + end ) );
		}
	}

	/// <summary>
	/// Draw dirty regions into the wrapped cache first, splitting regions at wrap boundaries.
	/// Unwrap the cache into the cascade before drawing moving casters.
	/// </summary>
	void RenderFarCascade( FarCascade far, ref ShadowViewDesc view, in FarFit fit, bool baked )
	{
		view.Rotation = far.Rotation;
		view.TexelSized = true;
		view.TexelLods = true;

		// A baked sun's cache holds no static caster, whose lightmaps do: a static caster that animates is drawn whole over it
		view.SplitsLods = !baked && far.Level == 0;

		var resolution = far.Cache.Resolution;
		var cellTexels = resolution / FarCacheCells;
		Vector3 right = far.Rotation.Right, up = far.Rotation.Up, forward = far.Rotation.Forward;

		var region = 0;
		foreach ( var cells in farRegions )
		{
			// Split where the cache wraps, at multiples of its cells
			for ( var x0 = cells.X0; x0 < cells.X1; )
			{
				var x1 = Math.Min( cells.X1, FloorTo( x0, FarCacheCells ) + FarCacheCells );
				for ( var y0 = cells.Y0; y0 < cells.Y1; )
				{
					var y1 = Math.Min( cells.Y1, FloorTo( y0, FarCacheCells ) + FarCacheCells );
					var part = view;
					part.Name = far.Level == 0 ? "CSM Far Cache" : "CSM Distant Cache";
					part.Target = far.Cache;
					part.Region = ++region;
					part.StaticFilter = far.Level != 0 ? StaticFilter.Distant : baked ? StaticFilter.SettledNoStatic : StaticFilter.Settled;
					part.SettledStamp = far.SettledStamp;
					part.RestlessStamp = far.RestlessStamp;
					part.Position = right * ((x0 + x1) * 0.5f * fit.Grid) + up * ((y0 + y1) * 0.5f * fit.Grid) + forward * fit.Near;
					part.Width = (x1 - x0) * fit.Grid;
					part.Height = (y1 - y0) * fit.Grid;
					part.Viewport = new Rect( Wrap( x0 ) * cellTexels, Wrap( -y1 ) * cellTexels, (x1 - x0) * cellTexels, (y1 - y0) * cellTexels );
					part.CacheOffset = default;
					Renderer.RenderShadowView( part );
					if ( !fit.Whole ) far.CellsDrawn += (int)((x1 - x0) * (y1 - y0));
					y0 = y1;
				}

				x0 = x1;
			}
		}

		// Distant levels stay wrapped and are sampled directly. No dynamic overlay or copy.
		if ( far.Level != 0 ) return;

		// The window's top left cell, wrapped, is where the cascade starts in the cache
		const int half = FarCacheCells / 2;
		view.CachedStatic = far.Cache;
		view.CacheOffset = new Vector2Int( (int)Wrap( far.CellX - half ) * cellTexels, (int)Wrap( -(far.CellY + half) ) * cellTexels );
		view.StaticFilter = StaticFilter.Unsettled;
		view.SettledStamp = far.SettledStamp;
		view.RestlessStamp = far.RestlessStamp;
		far.NewlySettled.Value = 0;
		view.NewlySettled = far.NewlySettled;
	}

	static long Wrap( long cell ) => ((cell % FarCacheCells) + FarCacheCells) % FarCacheCells;

	static long FloorTo( long value, long step ) => value - (((value % step) + step) % step);

	/// <summary>
	/// Forget the far cascades a frame that was never submitted drew.
	/// </summary>
	void AbandonFarCascades()
	{
		foreach ( var far in cache.FarCascades )
		{
			if ( far.DrawnBy == this && far.DrawnFrame == FrameCount ) far.Valid = false;
		}
	}
}
