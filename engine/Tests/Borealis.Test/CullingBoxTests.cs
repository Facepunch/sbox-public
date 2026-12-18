using System;
using Borealis;
using Borealis.Culling;
using Borealis.Gpu;
using Borealis.Features;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// A world's culling boxes (<see cref="RenderWorld.CullingBoxes"/>): one that culls inside hides what's fully inside it, and
/// with any that cull outside, what touches none of those is hidden. Lights aren't culled by them.
/// </summary>
[TestClass]
public class CullingBoxTests
{
	[TestMethod]
	public void ABoxHidesWhatIsFullyInsideIt()
	{
		var box = new CullingBox( new Transform( new Vector3( 20, 0, 0 ) ), new Vector3( 4 ), cullsInside: true );
		ReadOnlySpan<CullingBox> boxes = [box];

		Assert.IsTrue( CullingBox.Culls( boxes, new Vector3( 20, 0, 0 ), new Vector3( 1 ) ), "inside" );
		Assert.IsTrue( CullingBox.Culls( boxes, new Vector3( 21, 0, 0 ), new Vector3( 1 ) ), "inside, touching a face" );
		Assert.IsFalse( CullingBox.Culls( boxes, new Vector3( 21.5f, 0, 0 ), new Vector3( 1 ) ), "partly outside" );
		Assert.IsFalse( CullingBox.Culls( boxes, new Vector3( 40, 0, 0 ), new Vector3( 1 ) ), "outside" );
	}

	[TestMethod]
	public void OutsideBoxesHideWhatTouchesNoneOfThem()
	{
		ReadOnlySpan<CullingBox> boxes =
		[
			new CullingBox( new Transform( new Vector3( 20, 0, 0 ) ), new Vector3( 4 ), cullsInside: false ),
			new CullingBox( new Transform( new Vector3( -20, 0, 0 ) ), new Vector3( 4 ), cullsInside: false ),
		];

		Assert.IsFalse( CullingBox.Culls( boxes, new Vector3( 20, 0, 0 ), new Vector3( 1 ) ), "inside the first" );
		Assert.IsFalse( CullingBox.Culls( boxes, new Vector3( -22.5f, 0, 0 ), new Vector3( 1 ) ), "overlapping the second" );
		Assert.IsTrue( CullingBox.Culls( boxes, new Vector3( 0, 0, 0 ), new Vector3( 1 ) ), "between them" );
		Assert.IsFalse( CullingBox.Culls( [], new Vector3( 0, 0, 0 ), new Vector3( 1 ) ), "no boxes" );
	}

	[TestMethod]
	public void BoxesTurnAndScaleWithTheirTransform()
	{
		// 4 x 40 x 4 turned a quarter about z: 40 long along x. Scale 2 makes it 8 x 80 x 8
		var turned = new CullingBox( new Transform( Vector3.Zero, Rotation.FromYaw( 90 ) ), new Vector3( 4, 40, 4 ), cullsInside: true );
		Assert.IsTrue( turned.Contains( new Vector3( 15, 0, 0 ), new Vector3( 1 ) ) );
		Assert.IsFalse( turned.Contains( new Vector3( 0, 15, 0 ), new Vector3( 1 ) ) );

		var scaled = new CullingBox( new Transform( Vector3.Zero, Rotation.Identity, 2 ), new Vector3( 4 ), cullsInside: true );
		Assert.IsTrue( scaled.Contains( new Vector3( 2.5f, 0, 0 ), new Vector3( 1 ) ) );
		Assert.IsFalse( scaled.Contains( new Vector3( 3.5f, 0, 0 ), new Vector3( 1 ) ) );
	}

	[TestMethod]
	public void TheCullLeavesOutWhatBoxesHide()
	{
		var world = new RenderWorld();
		var mesh = TestMesh( false );
		var hidden = new MeshObject( mesh, new Transform( new Vector3( 20, 0, 0 ) ) );
		var kept = new MeshObject( mesh, new Transform( new Vector3( 20, 10, 0 ) ) );
		var light = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 20, 0, 0 ) ) ) { Radius = 1, CastShadows = false };
		world.Add( hidden );
		world.Add( kept );
		world.Add( light );

		using var system = new RenderSystem();
		var meshes = system.GetFeature<MeshRenderFeature>();

		var stats = Collect( system, world );
		CollectionAssert.AreEquivalent( new[] { hidden.Index, kept.Index }, system.MainPass.Visible( meshes ).ToArray(), "no boxes" );

		world.CullingBoxes.Add( new CullingBox( new Transform( new Vector3( 20, 0, 0 ) ), new Vector3( 4 ), cullsInside: true ) );
		stats = Collect( system, world );
		CollectionAssert.AreEquivalent( new[] { kept.Index }, system.MainPass.Visible( meshes ).ToArray(), "inside the box" );
		Assert.AreEqual( 1, stats.ObjectsBoxCulled );
		Assert.AreEqual( 1, system.MainPass.Visible( system.GetFeature<LightBinnerFeature>() ).Count, "a light isn't culled by boxes" );

		// It's tested every frame: one moved out of the box draws again
		hidden.Transform = new Transform( new Vector3( 20, -10, 0 ) );
		Collect( system, world );
		CollectionAssert.AreEquivalent( new[] { hidden.Index, kept.Index }, system.MainPass.Visible( meshes ).ToArray(), "moved out" );

		world.CullingBoxes.Clear();
		world.CullingBoxes.Add( new CullingBox( new Transform( new Vector3( 20, 10, 0 ) ), new Vector3( 4 ), cullsInside: false ) );
		Collect( system, world );
		CollectionAssert.AreEquivalent( new[] { kept.Index }, system.MainPass.Visible( meshes ).ToArray(), "only what touches the outside box" );
	}

	// A view whose inside is the cube |x|, |y|, |z| <= 10 (a point is inside a plane when dot(n, p) + w >= 0)
	static GpuContext.GpuDrivenCull CubeView() => new()
	{
		Left = new Vector4( 1, 0, 0, 10 ),
		Right = new Vector4( -1, 0, 0, 10 ),
		Bottom = new Vector4( 0, 1, 0, 10 ),
		Top = new Vector4( 0, -1, 0, 10 ),
		Near = new Vector4( 0, 0, 1, 10 ),
		Far = new Vector4( 0, 0, -1, 10 ),
	};

	static int Candidates( in GpuContext.GpuDrivenCull view, Vector3[] centers, Vector3[] extents )
	{
		CullClusters cached = null;
		var clusters = CullClusters.GetOrCreate( ref cached, centers, extents );
		var planes = new CullClusters.Planes( in view );
		return clusters.Candidates( in planes );
	}

	static Vector3[] Fill( int count, Vector3 value )
	{
		var values = new Vector3[count];
		Array.Fill( values, value );
		return values;
	}

	[TestMethod]
	public void ClustersOutsideTheViewCountNoEntriesAndAPartialLastOneCountsItsRemainder()
	{
		var view = CubeView();
		var size = CullClusters.Size;

		// Inside, outside, then a partial last cluster of 5 inside
		var centers = Fill( size * 2 + 5, Vector3.Zero );
		for ( int i = size; i < size * 2; i++ ) centers[i] = new Vector3( 100, 0, 0 );
		var extents = Fill( centers.Length, new Vector3( 1 ) );
		Assert.AreEqual( size + 5, Candidates( view, centers, extents ) );

		// The partial last cluster outside: only the full inside one counts
		centers = Fill( size + 5, Vector3.Zero );
		for ( int i = size; i < centers.Length; i++ ) centers[i] = new Vector3( 100, 0, 0 );
		extents = Fill( centers.Length, new Vector3( 1 ) );
		Assert.AreEqual( size, Candidates( view, centers, extents ) );

		// One entry in the view keeps its whole cluster: the cluster's box is what's tested
		centers = Fill( size, new Vector3( 100, 0, 0 ) );
		centers[3] = Vector3.Zero;
		Assert.AreEqual( size, Candidates( view, centers, Fill( size, new Vector3( 1 ) ) ) );
		Assert.AreEqual( 0, Candidates( view, [], [] ), "no entries" );
	}

	[TestMethod]
	public void EachOfTheSixPlanesRejects()
	{
		var view = CubeView();
		foreach ( var direction in new[] { new Vector3( -1, 0, 0 ), new Vector3( 1, 0, 0 ), new Vector3( 0, -1, 0 ), new Vector3( 0, 1, 0 ), new Vector3( 0, 0, -1 ), new Vector3( 0, 0, 1 ) } )
		{
			Assert.AreEqual( 0, Candidates( view, [direction * 20], [new Vector3( 1 )] ), $"outside past {direction}" );
			Assert.AreEqual( 1, Candidates( view, [direction * 5], [new Vector3( 1 )] ), $"inside toward {direction}" );
		}
	}

	[TestMethod]
	public void AClusterTouchingAPlaneIsKeptAndOnePastItIsRejected()
	{
		var view = CubeView();
		Assert.AreEqual( 1, Candidates( view, [new Vector3( 11, 0, 0 )], [new Vector3( 1 )] ), "touching the right plane" );
		Assert.AreEqual( 1, Candidates( view, [new Vector3( 10.5f, 0, 0 )], [new Vector3( 1 )] ), "overlapping it" );
		Assert.AreEqual( 0, Candidates( view, [new Vector3( 12, 0, 0 )], [new Vector3( 1 )] ), "past it" );
	}

	[TestMethod]
	public void RoundingErrorFromCancellationNeverRejects()
	{
		// dot(n, c) + w cancels two terms of 1e7: 1 short is within the GPU's float error, so it stays; 1000 short can't be rounding
		var view = CubeView();
		view.Left = new Vector4( 1, 0, 0, -1e7f );
		view.Right = new Vector4( -1, 0, 0, 1e8f );

		Assert.AreEqual( 1, Candidates( view, [new Vector3( 1e7f, 0, 0 )], [Vector3.Zero] ), "exactly on it" );
		Assert.AreEqual( 1, Candidates( view, [new Vector3( 1e7f - 1, 0, 0 )], [Vector3.Zero] ), "1 short, inside the margin" );
		Assert.AreEqual( 0, Candidates( view, [new Vector3( 1e7f - 1000, 0, 0 )], [Vector3.Zero] ), "1000 short" );
	}

	[TestMethod]
	public void InvalidBoundsAndPlanesFailOpen()
	{
		var view = CubeView();
		var size = CullClusters.Size;
		var far = new Vector3( 100, 0, 0 );
		Vector3[] bad = [new Vector3( float.NaN, 0, 0 ), new Vector3( float.PositiveInfinity, 0, 0 ), new Vector3( 100, float.NegativeInfinity, 0 )];

		// A bad center in a cluster of otherwise far outside entries keeps that cluster, and only that one
		for ( int b = 0; b < bad.Length; b++ )
		{
			var centers = Fill( size * 2, far );
			centers[size + 7] = bad[b];
			Assert.AreEqual( size, Candidates( view, centers, Fill( size * 2, new Vector3( 1 ) ) ), $"bad center {b}" );
		}

		foreach ( var extent in new[] { new Vector3( -1, 1, 1 ), new Vector3( 1, float.NaN, 1 ), new Vector3( 1, 1, float.PositiveInfinity ) } )
		{
			var extents = Fill( size, new Vector3( 1 ) );
			extents[size - 1] = extent;
			Assert.AreEqual( size, Candidates( view, Fill( size, far ), extents ), $"bad extent {extent}" );
		}

		// NaN planes reject nothing
		view.Left = new Vector4( float.NaN, 0, 0, 10 );
		view.Right = new Vector4( 1, 0, 0, float.NaN );
		Assert.AreEqual( 1, Candidates( view, [far], [new Vector3( 1 )] ), "nonfinite planes" );
	}

	[TestMethod]
	public void ClustersAreMadeOnceAndNeedMatchingLengths()
	{
		CullClusters cached = null;
		var first = CullClusters.GetOrCreate( ref cached, [Vector3.Zero], [Vector3.One] );
		Assert.AreEqual( 1, first.Count );
		Assert.AreSame( first, CullClusters.GetOrCreate( ref cached, [Vector3.Zero, Vector3.Zero], [Vector3.One, Vector3.One] ), "kept once made" );

		CullClusters other = null;
		Assert.ThrowsException<ArgumentException>( () => CullClusters.GetOrCreate( ref other, new Vector3[2], new Vector3[1] ) );
	}

	static RenderStats Collect( RenderSystem system, RenderWorld world )
	{
		var stats = new RenderStats();
		system.Collect( world, LookingDownX(), ref stats );
		return stats;
	}
}
