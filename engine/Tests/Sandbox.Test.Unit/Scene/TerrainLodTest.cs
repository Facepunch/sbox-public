using System;
using Sandbox;

namespace SceneTests;

[TestClass]
public class TerrainLodTest
{
	const int Cells = TerrainLodSelection.Cells;

	// Rolling hills with a sheer cliff across the middle, and small ripples on top
	static ushort[] Heights( int resolution, bool cliff = true, float ripples = 0.03f )
	{
		var heights = new ushort[resolution * resolution];
		for ( int y = 0; y < resolution; y++ )
		{
			for ( int x = 0; x < resolution; x++ )
			{
				float h = 0.3f + 0.1f * MathF.Sin( x * 0.07f ) * MathF.Cos( y * 0.05f ) + ripples * MathF.Sin( x * 0.9f + y * 1.3f );
				if ( cliff && x > resolution / 2 + 10 * MathF.Sin( y * 0.1f ) ) h += 0.4f;
				heights[y * resolution + x] = (ushort)(Math.Clamp( h, 0, 1 ) * 65535);
			}
		}

		return heights;
	}

	static float Corner( ushort[] heights, int resolution, int x, int y )
	{
		int x0 = Math.Clamp( x - 1, 0, resolution - 1 ), x1 = Math.Clamp( x, 0, resolution - 1 );
		int y0 = Math.Clamp( y - 1, 0, resolution - 1 ), y1 = Math.Clamp( y, 0, resolution - 1 );
		return (heights[y0 * resolution + x0] + heights[y0 * resolution + x1] + heights[y1 * resolution + x0] + heights[y1 * resolution + x1]) * 0.25f;
	}

	/// <summary>
	/// A node's error holds every full-detail vertex's distance from the node's own triangles. An error below the truth
	/// would let a node be drawn coarse where it visibly isn't - the spikes this LOD exists to prevent.
	/// </summary>
	[TestMethod]
	[DataRow( 200, false )] // not a whole number of nodes, so edge nodes hang off the map
	[DataRow( 33, true )] // zigzags growing to the map's edge, a texel into the edge nodes' cells
	public void ErrorBoundsTheFullDetailSurface( int resolution, bool zigzag )
	{
		var heights = Heights( resolution );
		if ( zigzag )
			for ( int i = 0; i < heights.Length; i++ )
				heights[i] = (ushort)(32000 + (i % resolution % 2 == 0 ? 900 : -900) * (i % resolution));

		var tree = TerrainLodTree.Build( heights, resolution );
		var tiles = TerrainHeightBounds.TileCounts( resolution );

		for ( int level = 1; level < tiles.Length; level++ )
		{
			int step = 1 << level;
			for ( int ny = 0; ny < tiles[level]; ny++ )
			{
				for ( int nx = 0; nx < tiles[level]; nx++ )
				{
					int ox = nx * Cells * step, oy = ny * Cells * step;
					float worst = 0;
					for ( int y = oy; y <= Math.Min( oy + Cells * step, resolution ); y++ )
					{
						for ( int x = ox; x <= Math.Min( ox + Cells * step, resolution ); x++ )
						{
							// The node's triangle under (x, y): its quad split along the x0y0 - x1y1 diagonal
							float C( int cx, int cy ) => Corner( heights, resolution, ox + cx * step, oy + cy * step );
							int qx = Math.Min( (x - ox) / step, Cells - 1 ), qy = Math.Min( (y - oy) / step, Cells - 1 );
							float fx = (x - ox - qx * step) / (float)step, fy = (y - oy - qy * step) / (float)step;
							float surface = fx >= fy
								? C( qx, qy ) + (C( qx + 1, qy ) - C( qx, qy )) * fx + (C( qx + 1, qy + 1 ) - C( qx + 1, qy )) * fy
								: C( qx, qy ) + (C( qx, qy + 1 ) - C( qx, qy )) * fy + (C( qx + 1, qy + 1 ) - C( qx, qy + 1 )) * fx;

							worst = MathF.Max( worst, MathF.Abs( Corner( heights, resolution, x, y ) - surface ) );
						}
					}

					Assert.IsTrue( worst <= tree.Error( level, nx, ny ) * 65535 + 0.5f, $"level {level} node {nx},{ny}: off by {worst}, error {tree.Error( level, nx, ny ) * 65535}" );
				}
			}
		}
	}

	static TerrainLodSelection.View View( Vector3 camera, RectInt? dirty = null ) =>
		new( camera, UnitsPerTexel: 50, HeightScale: 20000, HeightMargin: 0, Scale: Vector3.One, ProjectionScale: 1000, PixelError: 1, DisplacementDistance: 0, Dirty: dirty );

	// The leaf level covering each finest tile, after checking leaves cover the map exactly once
	static int[,] LevelsByTile( TerrainLodSelection selection, int[] tiles )
	{
		int n = tiles[0];
		var levels = new int[n, n];
		for ( int y = 0; y < n; y++ ) for ( int x = 0; x < n; x++ ) levels[x, y] = -1;

		foreach ( var node in selection.Nodes )
		{
			int level = node.Meshlet.Level, span = 1 << level;
			int x0 = (int)node.Meshlet.BlockOffset.x / Cells << level, y0 = (int)node.Meshlet.BlockOffset.y / Cells << level;
			for ( int y = y0; y < Math.Min( y0 + span, n ); y++ )
			{
				for ( int x = x0; x < Math.Min( x0 + span, n ); x++ )
				{
					Assert.AreEqual( -1, levels[x, y], $"tile {x},{y} drawn twice" );
					levels[x, y] = level;
				}
			}
		}

		for ( int y = 0; y < n; y++ ) for ( int x = 0; x < n; x++ ) Assert.AreNotEqual( -1, levels[x, y], $"tile {x},{y} not drawn" );
		return levels;
	}

	/// <summary>
	/// From any camera, the leaves cover the map once, neighbours differ by at most a level, and a leaf flags exactly the
	/// edges that face a coarser neighbour. A missed flag or a two-level step leaves a crack the shader can't close.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void SelectionTilesTheMapBalancedAndFlagsCoarserEdges( bool spikes )
	{
		const int resolution = 520;
		var heights = Heights( resolution, ripples: 0 );

		// Sparse sharp spikes refine single spots deep, beside coarse ground: what makes balancing work hardest
		var random = new Random( 7 );
		if ( spikes )
			for ( int i = 0; i < 12; i++ )
				heights[random.Next( resolution ) * resolution + random.Next( resolution )] = 65535;

		var bounds = TerrainHeightBounds.Build( heights, resolution );
		var tree = TerrainLodTree.Build( heights, resolution );
		var tiles = TerrainHeightBounds.TileCounts( resolution );
		var selection = new TerrainLodSelection();
		int maxLevel = 0, minLevel = int.MaxValue;

		for ( int i = 0; i < 40; i++ )
		{
			float R( float min, float max ) => min + random.NextSingle() * (max - min);
			var camera = new Vector3( R( -100000, 126000 ), R( -100000, 126000 ), R( 0, 60000 ) );
			selection.Select( bounds, tree, View( camera ) );
			var levels = LevelsByTile( selection, tiles );
			int n = tiles[0];

			foreach ( var node in selection.Nodes )
			{
				var m = node.Meshlet;
				int level = m.Level, span = 1 << level;
				int x0 = (int)m.BlockOffset.x / Cells << level, y0 = (int)m.BlockOffset.y / Cells << level;
				int x1 = Math.Min( x0 + span, n ), y1 = Math.Min( y0 + span, n );
				maxLevel = Math.Max( maxLevel, level );
				minLevel = Math.Min( minLevel, level );

				void Edge( uint flag, int fromX, int fromY, int toX, int toY )
				{
					bool coarser = false;
					for ( int y = fromY; y < toY; y++ )
					{
						for ( int x = fromX; x < toX; x++ )
						{
							if ( x < 0 || y < 0 || x >= n || y >= n ) continue;
							Assert.IsTrue( Math.Abs( levels[x, y] - level ) <= 1, $"level {level} leaf at {x0},{y0} borders level {levels[x, y]}" );
							coarser |= levels[x, y] > level;
						}
					}

					Assert.AreEqual( coarser, (m.Pad & flag) != 0, $"level {level} leaf at {x0},{y0}, edge {flag}" );
				}

				Edge( TerrainLodSelection.EdgeMinX, x0 - 1, y0, x0, y1 );
				Edge( TerrainLodSelection.EdgeMaxX, x1, y0, x1 + 1, y1 );
				Edge( TerrainLodSelection.EdgeMinY, x0, y0 - 1, x1, y0 );
				Edge( TerrainLodSelection.EdgeMaxY, x0, y1, x1, y1 + 1 );
				Assert.AreEqual( (uint)Cells, m.Pad >> 4 );
			}
		}

		Assert.IsTrue( minLevel == 0 && maxLevel >= 3, $"levels {minLevel}..{maxLevel}: the views should span several" );
	}

	/// <summary>
	/// A game's own terrain shader, compiled when the terrain was rings of blocks around the camera, still draws: its vertex
	/// math puts each node's vertices on the node's texels, given the zero centre the terrain sets for it.
	/// </summary>
	[TestMethod]
	public void ShadersCompiledForTheRingsPlaceNodes()
	{
		const int resolution = 520;
		const float unitsPerTexel = 50;
		var heights = new ushort[resolution * resolution];
		heights[300 * resolution + 300] = 65535;
		var selection = new TerrainLodSelection();
		selection.Select( TerrainHeightBounds.Build( heights, resolution ), TerrainLodTree.Build( heights, resolution ), View( new Vector3( 3000, 9000, 20000 ) ) );
		Assert.IsTrue( selection.Nodes.Any( n => n.Meshlet.Level > 1 && n.Meshlet.BlockOffset.x > 0 ), "Some nodes away from the corner are coarse" );

		// As Terrain_ClipmapMeshlet was
		static Vector2 Rings( TerrainClipmap.Meshlet m, Vector2 blockLocal, Vector2 camera )
		{
			float vertexStep = unitsPerTexel * (1 << m.Level);
			return camera.SnapToGrid( vertexStep * 2 ) + (m.BlockOffset + blockLocal) * vertexStep;
		}

		foreach ( var node in selection.Nodes )
		{
			var mins = Rings( node.Meshlet, Vector2.Zero, Vector2.Zero );
			var maxs = Rings( node.Meshlet, new Vector2( Cells, Cells ), Vector2.Zero );
			Assert.AreEqual( node.Mins.x, mins.x );
			Assert.AreEqual( node.Mins.y, mins.y );

			// A node's box stops at the map's edge, which its mesh can hang over
			Assert.AreEqual( node.Maxs.x, MathF.Min( maxs.x, resolution * unitsPerTexel ) );
			Assert.AreEqual( node.Maxs.y, MathF.Min( maxs.y, resolution * unitsPerTexel ) );
		}
	}

	/// <summary>
	/// Detail follows error, not distance: flat ground is one node even with the camera on it, a cliff is drawn at full detail
	/// from far away, and a region edited on the GPU (heights unknown) is drawn at full detail.
	/// </summary>
	[TestMethod]
	public void DetailFollowsErrorNotDistance()
	{
		const int resolution = 512;
		var flat = new ushort[resolution * resolution];
		Array.Fill( flat, (ushort)20000 );
		var selection = new TerrainLodSelection();

		var flatBounds = TerrainHeightBounds.Build( flat, resolution );
		selection.Select( flatBounds, TerrainLodTree.Build( flat, resolution ), View( new Vector3( 12800, 12800, 6200 ) ) );
		Assert.AreEqual( 1, selection.Nodes.Count, "Flat ground under the camera is one node" );

		var dirty = new RectInt( 100, 100, 20, 20 );
		selection.Select( flatBounds, TerrainLodTree.Build( flat, resolution ), View( new Vector3( 12800, 12800, 6200 ), dirty ) );
		foreach ( var node in selection.Nodes )
		{
			var m = node.Meshlet;
			int size = Cells << m.Level;
			var corner = m.BlockOffset * (1 << m.Level);
			bool overlaps = corner.x <= dirty.Right && corner.x + size >= dirty.Left && corner.y <= dirty.Bottom && corner.y + size >= dirty.Top;
			if ( overlaps ) Assert.AreEqual( 0, m.Level, "An edited region is drawn at full detail" );
		}

		var cliff = Heights( resolution );
		selection.Select( TerrainHeightBounds.Build( cliff, resolution ), TerrainLodTree.Build( cliff, resolution ), View( new Vector3( -100000, 12800, 30000 ) ) );
		bool cliffAtFullDetail = false;
		foreach ( var node in selection.Nodes )
		{
			var m = node.Meshlet;
			if ( m.Level == 0 && m.BlockOffset.x <= resolution / 2 + 10 && m.BlockOffset.x + Cells >= resolution / 2 - 10 ) cliffAtFullDetail = true;
		}

		Assert.IsTrue( cliffAtFullDetail, "The cliff, 100000 units away, still has full-detail nodes" );
	}

	static int LevelAt( TerrainLodSelection selection, int x, int y )
	{
		foreach ( var node in selection.Nodes )
		{
			var corner = node.Meshlet.BlockOffset * (1 << node.Meshlet.Level);
			int size = Cells << node.Meshlet.Level;
			if ( x >= corner.x && y >= corner.y && x < corner.x + size && y < corner.y + size ) return node.Meshlet.Level;
		}

		Assert.Fail( $"Nothing drawn at {x},{y}" );
		return -1;
	}

	/// <summary>
	/// Holes are cut by the vertices, so flat ground is drawn finely around one: a coarse node's vertices all miss it, and it's
	/// drawn solid. A hole too far away to see, or ground that's all hole, needs none of that.
	/// </summary>
	[TestMethod]
	public void HolesInFlatGroundAreDrawnFinely()
	{
		const int resolution = 512;
		var bounds = TerrainHeightBounds.Build( new ushort[resolution * resolution], resolution );
		var tree = TerrainLodTree.Build( new ushort[resolution * resolution], resolution );
		var control = new uint[resolution * resolution];
		var hole = new CompactTerrainMaterial( 0 ) { IsHole = true }.Packed;
		var selection = new TerrainLodSelection();
		var above = View( new Vector3( 12800, 12800, 3000 ) );

		void Fill( RectInt region, uint value )
		{
			for ( int y = region.Top; y < region.Bottom; y++ )
				for ( int x = region.Left; x < region.Right; x++ )
					control[y * resolution + x] = value;
		}

		var region = new RectInt( 261, 263, 8, 8 );
		var none = TerrainHoles.Build( control, resolution, null, default );
		Assert.AreEqual( 0, none.Count );
		Fill( region, hole );
		var holes = TerrainHoles.Build( control, resolution, none, region );
		Assert.AreEqual( 64, holes.Count );
		Assert.AreEqual( 0, none.Count, "The one before, which a frame may be drawing with, is left alone" );

		selection.Select( bounds, tree, above, holes );
		Assert.AreEqual( 0, LevelAt( selection, 264, 266 ) );
		Assert.IsTrue( selection.Nodes.Any( n => n.Meshlet.Level > 1 ), "Ground away from it stays coarse" );

		selection.Select( bounds, tree, View( new Vector3( 12800, 12800, 1e8f ) ), holes );
		Assert.AreEqual( 1, selection.Nodes.Count, "Too far to see" );

		Fill( region, 0 );
		holes = TerrainHoles.Build( control, resolution, holes, region );
		selection.Select( bounds, tree, above, holes );
		Assert.AreEqual( 1, selection.Nodes.Count, "Filled in again" );

		var all = new RectInt( 0, 0, resolution, resolution );
		Fill( all, hole );
		selection.Select( bounds, tree, above, TerrainHoles.Build( control, resolution, holes, all ) );
		Assert.AreEqual( 1, selection.Nodes.Count, "Nothing but hole" );
	}

	/// <summary>
	/// Displacement counts where the shader applies it, a square around the camera however high the camera is; and an
	/// orthographic view's error grows with the terrain's scale.
	/// </summary>
	[TestMethod]
	public void DisplacementAndScaleCountAsTheyAreDrawn()
	{
		const int resolution = 512;
		var flat = new ushort[resolution * resolution];
		var bounds = TerrainHeightBounds.Build( flat, resolution );
		var tree = TerrainLodTree.Build( flat, resolution );
		var selection = new TerrainLodSelection();

		var map = View( new Vector3( 4000, 4000, 50000 ) ) with { HeightMargin = 40, DisplacementDistance = 3000, ProjectionScale = 0.1f, Orthographic = true };
		selection.Select( bounds, tree, map );
		Assert.AreEqual( 0, LevelAt( selection, 80, 80 ), "Under the camera" );
		Assert.AreEqual( 0, LevelAt( selection, 130, 130 ), "The corner of the square" );
		Assert.IsTrue( LevelAt( selection, 400, 400 ) > 1, "Past it" );

		var hills = Heights( resolution, cliff: false, ripples: 0 );
		int Count( float scale )
		{
			var view = View( new Vector3( 12800, 12800, 50000 ) ) with { Scale = new Vector3( scale ), ProjectionScale = 0.002f, Orthographic = true };
			selection.Select( TerrainHeightBounds.Build( hills, resolution ), TerrainLodTree.Build( hills, resolution ), view );
			return selection.Nodes.Count;
		}

		Assert.IsTrue( Count( 10 ) > Count( 1 ) );
	}

	/// <summary>
	/// Strong displacement asks for full detail around the camera, and half as much with each doubling of the distance: not full
	/// detail everywhere it's visible, which is tens of millions of vertices once subdivided.
	/// </summary>
	[TestMethod]
	public void DisplacementDetailFallsOffWithDistance()
	{
		const int resolution = 2048;
		var flat = new ushort[resolution * resolution];
		var selection = new TerrainLodSelection();
		var camera = new Vector3( 51200, 51200, 100 );
		selection.Select( TerrainHeightBounds.Build( flat, resolution ), TerrainLodTree.Build( flat, resolution ),
			View( camera ) with { HeightMargin = 1000, DisplacementDistance = 1024 * 50 } );

		foreach ( var x in new[] { 1024, 1100 } )
			Assert.AreEqual( 0, LevelAt( selection, x, 1024 ) );
		Assert.AreEqual( 3, LevelAt( selection, 1024 + 900, 1024 ), "Displaced out to the fade" );

		foreach ( var node in selection.Nodes )
		{
			float dx = MathF.Max( MathF.Max( node.Mins.x - camera.x, camera.x - node.Maxs.x ), 0 );
			float dy = MathF.Max( MathF.Max( node.Mins.y - camera.y, camera.y - node.Maxs.y ), 0 );
			int texels = TerrainLodSelection.DisplacementTexels + Cells;
			Assert.IsTrue( MathF.Max( dx, dy ) / 50 <= texels << node.Meshlet.Level, $"Level {node.Meshlet.Level} at {dx / 50},{dy / 50} texels" );
		}
	}

	/// <summary>
	/// While errors aren't known, a node goes by its height range: never coarser than its error would make it, and still coarse
	/// where the ground is flat. A shader that may move vertices anywhere isn't culled by the ground's own heights.
	/// </summary>
	[TestMethod]
	public void UnknownErrorsAndShadersAreConservative()
	{
		const int resolution = 512;
		var heights = Heights( resolution, ripples: 0 );
		for ( int y = 0; y < resolution; y++ ) Array.Fill( heights, (ushort)9000, y * resolution, 128 );
		var bounds = TerrainHeightBounds.Build( heights, resolution );
		var tree = TerrainLodTree.Build( heights, resolution );
		var view = View( new Vector3( 12800, 12800, 40000 ) );
		TerrainLodSelection known = new(), stale = new();

		known.Select( bounds, tree, view );
		stale.Select( bounds, tree, view with { Stale = new RectInt( 0, 0, resolution, resolution ) } );
		for ( int y = 0; y < resolution; y += Cells )
			for ( int x = 0; x < resolution; x += Cells )
				Assert.IsTrue( LevelAt( stale, x, y ) <= LevelAt( known, x, y ), $"{x},{y}" );
		Assert.IsTrue( LevelAt( stale, 0, 0 ) > 0, "Flat ground stays coarse" );

		stale.Select( bounds, tree, view with { LooseBounds = true } );
		foreach ( var node in stale.Nodes )
			Assert.IsTrue( node.Mins.z <= 0 && node.Maxs.z >= view.HeightScale );
	}

	/// <summary>
	/// A view's projection comes from its own frustum: a narrow (zoomed) one gets proportionally more pixels per unit, and an
	/// orthographic one its pixels per unit of height. Picking with another camera's projection under-details a scope or a map view.
	/// </summary>
	[TestMethod]
	public void ProjectionComesFromTheViewsFrustum()
	{
		var position = new Vector3( 100, 200, 300 );
		var rotation = Rotation.From( 30, 70, 0 );
		const float height = 900;

		foreach ( var fov in new[] { 11f, 60f, 100f } )
		{
			float tanHalf = MathF.Tan( fov * MathF.PI / 360f );
			var f = Frustum.FromCorners(
				new Ray( position, (rotation.Forward + rotation.Left * tanHalf * 1.7f + rotation.Up * tanHalf).Normal ),
				new Ray( position, (rotation.Forward - rotation.Left * tanHalf * 1.7f + rotation.Up * tanHalf).Normal ),
				new Ray( position, (rotation.Forward - rotation.Left * tanHalf * 1.7f - rotation.Up * tanHalf).Normal ),
				new Ray( position, (rotation.Forward + rotation.Left * tanHalf * 1.7f - rotation.Up * tanHalf).Normal ),
				1, 100000 );

			var (scale, orthographic) = TerrainClipmapSceneObject.Projection( f, height );
			Assert.IsFalse( orthographic );
			Assert.AreEqual( height / (2 * tanHalf), scale, scale * 1e-3f, $"{fov} degrees" );
		}

		// As an orthographic camera's frustum: parallel planes, inward normals
		const float orthoHeight = 25000;
		var o = new Frustum(
			right: new Plane( position - rotation.Left * 20000, rotation.Left ),
			left: new Plane( position + rotation.Left * 20000, -rotation.Left ),
			top: new Plane( position + rotation.Up * orthoHeight / 2, -rotation.Up ),
			bottom: new Plane( position - rotation.Up * orthoHeight / 2, rotation.Up ),
			near: new Plane( position + rotation.Forward, rotation.Forward ),
			far: new Plane( position + rotation.Forward * 100000, -rotation.Forward ) );

		var (orthoScale, isOrtho) = TerrainClipmapSceneObject.Projection( o, height );
		Assert.IsTrue( isOrtho );
		Assert.AreEqual( height / orthoHeight, orthoScale, orthoScale * 1e-3f );
	}

	/// <summary>An orthographic view's detail doesn't depend on how far away its camera is.</summary>
	[TestMethod]
	public void OrthographicDetailIgnoresDistance()
	{
		const int resolution = 512;
		var heights = Heights( resolution );
		var bounds = TerrainHeightBounds.Build( heights, resolution );
		var tree = TerrainLodTree.Build( heights, resolution );
		var selection = new TerrainLodSelection();

		int Count( float z )
		{
			selection.Select( bounds, tree, View( new Vector3( 12800, 12800, z ) ) with { ProjectionScale = 0.05f, Orthographic = true } );
			return selection.Nodes.Count;
		}

		int near = Count( 30000 );
		Assert.IsTrue( near > 1, "The cliff splits" );
		Assert.AreEqual( near, Count( 300000 ) );
	}
}
