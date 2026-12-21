using Borealis;
using Borealis.Culling;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BorealisTests;

/// <summary>
/// The world's bounding volume tree: its invariants hold through any mix of adds, moves and removes, and
/// its queries find what a brute force scan finds - including when it drops small subtrees.
/// </summary>
[TestClass]
public class SpatialTreeTests
{
	static RenderView Camera()
	{
		var view = new RenderView
		{
			Position = new Vector3( -200, 0, 50 ),
			Rotation = Rotation.Identity,
			FieldOfView = 90,
			ZNear = 1,
			ZFar = 5000,
			Viewport = new Rect( 0, 0, 1000, 1000 ),
		};
		view.Update();
		return view;
	}

	static RenderWorld RandomWorld( Random random, int count )
	{
		var world = new RenderWorld();
		for ( int i = 0; i < count; i++ )
		{
			var size = 0.5f + random.NextSingle() * 20;
			var position = new Vector3( random.NextSingle() * 4000 - 2000, random.NextSingle() * 4000 - 2000, random.NextSingle() * 400 );
			world.Add( new MeshObject( null, new Transform( position ) ) { LocalBounds = new BBox( new Vector3( -size ), new Vector3( size ) ) } );
		}

		return world;
	}

	/// <summary>
	/// A query with node marks (<see cref="SpatialTree.Mark"/>) finds what the plain query finds less the items left out, and
	/// marks made again after a move find the same.
	/// </summary>
	[TestMethod]
	public void MarkedQueryLeavesOutWhatItsMarksLeaveOut()
	{
		var random = new Random( 7 );
		var tree = new SpatialTree();
		var leaves = new List<int>();
		for ( int i = 0; i < 500; i++ )
		{
			var center = new Vector3( random.NextSingle() * 2000 - 1000, random.NextSingle() * 2000 - 1000, 0 );
			leaves.Add( tree.Add( center - 5, center + 5, i ) );
		}

		var leftOut = new byte[500];
		for ( int i = 0; i < leftOut.Length; i++ ) leftOut[i] = (byte)(random.Next( 4 ) == 0 ? 0 : 1);

		for ( int round = 0; round < 2; round++ )
		{
			bool[] kept = [];
			tree.Mark( leftOut, ref kept );
			var query = new SpatialTree.SphereQuery { Center = Vector3.Zero, Radius = 600 };
			var all = new List<int>();
			var marked = new List<int>();
			tree.QueryClassified( ref query, all, out _ );
			tree.QueryClassified( ref query, marked, out _, kept );
			var expected = all.Where( e => leftOut[e >> 1] == 0 ).ToList();
			CollectionAssert.AreEquivalent( expected, marked, "the plain query's results less those left out" );
			Assert.IsTrue( expected.Count > 0 && expected.Count < all.Count );

			// Moves change the tree; marks are made again from it
			var version = tree.Version;
			for ( int i = 0; i < 100; i++ ) tree.Move( leaves[i], new Vector3( i * 3 + round * 500 ), new Vector3( i * 3 + round * 500 + 10 ) );
			Assert.AreNotEqual( version, tree.Version, "moving leaves moves the version" );
		}
	}

	[TestMethod]
	public void MoveRetainsPaddingButShrinksOversizedBounds()
	{
		var tree = new SpatialTree();
		var leaf = tree.Add( new Vector3( -1000 ), new Vector3( 1000 ), 42 );
		Assert.IsFalse( tree.Move( leaf, new Vector3( -999 ), new Vector3( 1001 ) ) );

		Assert.IsTrue( tree.Move( leaf, -Vector3.One, Vector3.One ), "shrinking must discard the old oversized bounds" );
		Assert.IsFalse( tree.Move( leaf, new Vector3( -0.5f ), new Vector3( 1.5f ) ), "small moves should retain padding" );
		tree.Validate();

		var results = new List<int>();
		var query = new SpatialTree.SphereQuery { Center = new Vector3( 500, 0, 0 ), Radius = 10 };
		tree.Query( ref query, results );
		Assert.AreEqual( 0, results.Count, "the old bounds must no longer produce candidates" );

		query.Center = Vector3.Zero;
		tree.QueryClassified( ref query, results, out var rejected );
		CollectionAssert.AreEqual( new[] { 42 << 1 | 1 }, results );
		Assert.AreEqual( 0, rejected );
	}

	[TestMethod]
	public void SortedInsertsMovesAndRemovalsPreserveAllLeaves()
	{
		var tree = new SpatialTree();
		var leaves = new int[512];
		var expected = new HashSet<int>();
		var results = new List<int>();
		var query = new SpatialTree.SphereQuery { Radius = 100000 };

		for ( int cycle = 0; cycle < 2; cycle++ )
		{
			for ( int i = 0; i < leaves.Length; i++ )
			{
				var center = new Vector3( i * 10, 0, 0 );
				leaves[i] = tree.Add( center - Vector3.One, center + Vector3.One, i );
				expected.Add( i );
				tree.Validate();
			}

			for ( int i = 0; i < leaves.Length; i++ )
			{
				var center = new Vector3( -i * 20, 100, 0 );
				tree.Move( leaves[i], center - Vector3.One, center + Vector3.One );
				tree.Validate();
			}

			for ( int i = 0; i < leaves.Length; i++ )
			{
				results.Clear();
				tree.Query( ref query, results );
				Assert.AreEqual( expected.Count, results.Count );
				Assert.IsTrue( expected.SetEquals( results ) );

				tree.Remove( leaves[i] );
				expected.Remove( i );
				tree.Validate();
			}

			results.Clear();
			tree.QueryClassified( ref query, results, out var rejected );
			Assert.AreEqual( 0, results.Count );
			Assert.AreEqual( 0, rejected );
			Assert.AreEqual( 0, tree.NodeCount );
		}
	}

	[TestMethod]
	public void StaysValidThroughChanges()
	{
		var random = new Random( 1 );
		var world = RandomWorld( random, 2000 );
		world.Tree.Validate();

		var objects = new List<RenderObject>();
		for ( int i = 0; i < world.Count; i++ ) objects.Add( GetObject( world, i ) );

		for ( int step = 0; step < 3000; step++ )
		{
			var obj = objects[random.Next( objects.Count )];
			switch ( random.Next( 3 ) )
			{
				case 0:
					// Nudge - usually stays inside its padding
					obj.Transform = obj.Transform.WithPosition( obj.Transform.Position + new Vector3( random.NextSingle() - 0.5f ) );
					break;
				case 1:
					// Jump - always reinserts
					obj.Transform = obj.Transform.WithPosition( new Vector3( random.NextSingle() * 4000 - 2000, random.NextSingle() * 4000 - 2000, 0 ) );
					break;
				case 2:
					world.Remove( obj );
					world.Add( obj );
					break;
			}
		}

		world.Tree.Validate();
		Assert.AreEqual( 2 * world.Count - 1, world.Tree.NodeCount, "a leaf per object and a branch per pair" );
		Assert.IsTrue( world.Tree.Height < 40, $"height {world.Tree.Height} for {world.Count} objects" );
	}

	[TestMethod]
	public void QueriesMatchBruteForce()
	{
		var random = new Random( 2 );
		var world = RandomWorld( random, 3000 );
		var view = Camera();
		var frustum = view.Frustum;
		var centers = world.BoundsCenter.ToArray();
		var extents = world.BoundsExtents.ToArray();

		// Frustum: the tree's candidates, exactly tested, are what testing everything finds
		var candidates = new List<int>();
		var frustumQuery = new SpatialTree.FrustumQuery { Frustum = frustum };
		world.Tree.QueryClassified( ref frustumQuery, candidates, out var rejected );
		Assert.AreEqual( 0, rejected, "no size cull asked for" );

		var fromTree = candidates.Where( e => (e & 1) != 0 || frustum.Intersects( centers[e >> 1], extents[e >> 1] ) ).Select( e => e >> 1 ).ToHashSet();
		var brute = Enumerable.Range( 0, world.Count ).Where( i => frustum.Intersects( centers[i], extents[i] ) ).ToHashSet();
		Assert.IsTrue( brute.SetEquals( fromTree ), $"tree found {fromTree.Count}, brute force {brute.Count}" );
		Assert.IsTrue( candidates.Any( e => (e & 1) != 0 ), "some subtrees are wholly inside" );

		// Sphere: every object touching it is among the candidates
		var center = new Vector3( 300, -200, 100 );
		const float radius = 600;
		candidates.Clear();
		var sphereQuery = new SpatialTree.SphereQuery { Center = center, Radius = radius };
		world.Tree.Query( ref sphereQuery, candidates );

		var found = candidates.ToHashSet();
		for ( int i = 0; i < world.Count; i++ )
		{
			var nearest = center.Clamp( centers[i] - extents[i], centers[i] + extents[i] );
			if ( nearest.Distance( center ) <= radius )
				Assert.IsTrue( found.Contains( i ), $"object {i} touches the sphere but wasn't found" );
		}
	}

	/// <summary>
	/// Dropping a subtree as too small never drops an object the exact per-object test would keep, and it
	/// does drop most of what that test drops.
	/// </summary>
	[TestMethod]
	public void SubtreeSizeCullIsConservative()
	{
		var random = new Random( 3 );
		var world = RandomWorld( random, 5000 );
		var view = Camera();
		view.SizeCullThreshold = 0.02f;
		var frustum = view.Frustum;
		var size = new SizeCull( view );
		var centers = world.BoundsCenter;
		var extents = world.BoundsExtents;

		var candidates = new List<int>();
		var query = new SpatialTree.FrustumQuery { Frustum = frustum, Size = size };
		world.Tree.QueryClassified( ref query, candidates, out var rejected );

		var returned = candidates.Select( e => e >> 1 ).ToHashSet();
		var kept = 0;
		var culled = 0;
		for ( int i = 0; i < world.Count; i++ )
		{
			if ( !frustum.Intersects( centers[i], extents[i] ) ) continue;
			if ( size.Culls( centers[i], extents[i] ) )
			{
				culled++;
				continue;
			}

			kept++;
			Assert.IsTrue( returned.Contains( i ), $"object {i} is big enough to draw, but its subtree was dropped" );
		}

		Assert.IsTrue( culled > 0 && rejected > culled / 2, $"dropped {rejected} a subtree at a time of {culled} too small ({kept} kept)" );
	}

	static RenderObject GetObject( RenderWorld world, int index )
	{
		// Objects aren't exposed publicly by index
		return world.Objects[index];
	}
	/// <summary>
	/// Moves held for a batch (<see cref="SpatialTree.MoveLater"/>) leave a tree whose queries find what moving each leaf at
	/// once finds: through batches re-inserted one by one, refitted in place and built again, with leaves moved twice
	/// between reads and leaves removed while a move of theirs was held.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void BatchedMovesFindWhatImmediateMovesFind()
	{
		var (minBatch, factor) = (SpatialTree.MinBatch, SpatialTree.RebuildFactor);
		try
		{
			SpatialTree.MinBatch = 64;
			var random = new Random( 11 );
			var now = new SpatialTree();
			var later = new SpatialTree();
			var count = 2000;
			var nowLeaves = new int[count];
			var laterLeaves = new int[count];
			var centers = new Vector3[count];
			var alive = new bool[count];
			for ( int i = 0; i < count; i++ )
			{
				centers[i] = new Vector3( random.NextSingle() * 4000 - 2000, random.NextSingle() * 4000 - 2000, random.NextSingle() * 200 );
				nowLeaves[i] = now.Add( centers[i] - 5, centers[i] + 5, i );
				laterLeaves[i] = later.Add( centers[i] - 5, centers[i] + 5, i );
				alive[i] = true;
			}

			for ( int round = 0; round < 12; round++ )
			{
				// Few moves (one by one), most of them (refit), and every third round a rebuild forced
				SpatialTree.RebuildFactor = round % 3 == 2 ? 0.01f : 1000;
				var moving = round % 4 == 0 ? 20 : count;
				for ( int m = 0; m < moving; m++ )
				{
					var i = round % 4 == 0 ? random.Next( count ) : m;
					if ( !alive[i] ) continue;
					for ( int twice = 0; twice < (i % 5 == 0 ? 2 : 1); twice++ )
					{
						centers[i] += new Vector3( random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f ) * 120;
						now.Move( nowLeaves[i], centers[i] - 5, centers[i] + 5 );
						later.MoveLater( laterLeaves[i], centers[i] - 5, centers[i] + 5 );
					}
				}

				// Removed while held, and the handle maybe taken again by a new leaf the stale move mustn't touch
				var removed = random.Next( count );
				if ( alive[removed] )
				{
					now.Remove( nowLeaves[removed] );
					later.Remove( laterLeaves[removed] );
					alive[removed] = false;
				}

				later.Validate();
				now.Validate();

				for ( int q = 0; q < 8; q++ )
				{
					var query = new SpatialTree.SphereQuery { Center = new Vector3( random.NextSingle() * 4000 - 2000, random.NextSingle() * 4000 - 2000, 100 ), Radius = 50 + random.NextSingle() * 800 };
					var expected = new List<int>();
					var found = new List<int>();
					now.Query( ref query, expected );
					later.Query( ref query, found );
					CollectionAssert.AreEquivalent( expected, found, $"round {round}, query {q}" );
				}
			}

			Assert.IsTrue( later.Refits > 0, "most moving at once refits" );
			Assert.IsTrue( later.Rebuilds > 1, "a refit far worse than the build builds again" );
		}
		finally
		{
			(SpatialTree.MinBatch, SpatialTree.RebuildFactor) = (minBatch, factor);
		}
	}

	/// <summary>A rebuilt tree keeps its leaves' handles and moves its version, so marks made of its old shape are made again.</summary>
	[TestMethod]
	[DoNotParallelize]
	public void RebuildKeepsHandlesAndMovesTheVersion()
	{
		var (minBatch, factor) = (SpatialTree.MinBatch, SpatialTree.RebuildFactor);
		try
		{
			SpatialTree.MinBatch = 1;
			SpatialTree.RebuildFactor = 1000;
			var tree = new SpatialTree();
			var leaves = Enumerable.Range( 0, 300 ).Select( i => tree.Add( new Vector3( i * 10 ), new Vector3( i * 10 + 2 ), i ) ).ToArray();
			var version = tree.Version;

			// The first batch builds the tree it refits against
			for ( int i = 0; i < leaves.Length; i++ ) tree.MoveLater( leaves[i], new Vector3( -i * 10 ), new Vector3( -i * 10 + 2 ) );
			tree.Settle();
			Assert.AreEqual( 1, tree.Rebuilds );
			Assert.AreNotEqual( version, tree.Version );
			tree.Validate();

			// The handles still move their leaves
			tree.Move( leaves[7], new Vector3( 5000 ), new Vector3( 5002 ) );
			var results = new List<int>();
			var query = new SpatialTree.SphereQuery { Center = new Vector3( 5001 ), Radius = 5 };
			tree.Query( ref query, results );
			CollectionAssert.AreEqual( new[] { 7 }, results );
		}
		finally
		{
			(SpatialTree.MinBatch, SpatialTree.RebuildFactor) = (minBatch, factor);
		}
	}

	/// <summary>
	/// Players walking and props bouncing among many still props, fewer each frame than a sixteenth of the tree (once re-inserted
	/// one by one): each batch refits only their paths up, which leaves every branch as a whole refit would, keeps the tree's
	/// cost as a running sum that matches it, and finds what a look at every leaf finds.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void PartialRefitsLeaveWhatAWholeOneDoes()
	{
		var (minBatch, factor) = (SpatialTree.MinBatch, SpatialTree.RebuildFactor);
		try
		{
			(SpatialTree.MinBatch, SpatialTree.RebuildFactor) = (256, 1.5f);
			var random = new Random( 5 );
			var tree = new SpatialTree();
			var boxes = new List<(Vector3 Min, Vector3 Max)>();
			var leaves = new List<int>();
			var heading = new List<Vector3>();
			for ( int i = 0; i < 12000; i++ )
			{
				var at = new Vector3( random.NextSingle() * 4000, random.NextSingle() * 4000, 0 );
				boxes.Add( (at, at + new Vector3( 2 )) );
				leaves.Add( tree.Add( at, at + new Vector3( 2 ), i ) );
				var angle = random.NextSingle() * MathF.Tau;
				heading.Add( new Vector3( MathF.Cos( angle ), MathF.Sin( angle ), 0 ) * 6 );
			}

			tree.Settle();
			var refits = tree.Refits;
			for ( int frame = 0; frame < 150; frame++ )
			{
				// 100 players crossing the square and 400 props bouncing
				for ( int i = 0; i < 500; i++ )
				{
					var (min, _) = boxes[i];
					var at = i < 100 ? min + heading[i] : new Vector3( min.x, min.y, MathF.Abs( MathF.Sin( frame * 0.3f + i ) ) * 60 );
					if ( at.x < 0 || at.x > 4000 || at.y < 0 || at.y > 4000 ) heading[i] = -heading[i];
					boxes[i] = (at, at + new Vector3( 2 ));
					tree.MoveLater( leaves[i], at, at + new Vector3( 2 ) );
				}

				tree.Settle();
				if ( frame % 10 != 9 ) continue;

				// Validate checks every branch holds exactly its children's bounds
				tree.Validate();
				Assert.AreEqual( tree.Cost(), tree.RunningCost, tree.Cost() * 1e-4f, $"the running cost matches the tree's (frame {frame})" );
			}

			Assert.IsTrue( tree.Refits - refits >= 100, $"the moves were refitted in batches ({tree.Refits - refits})" );
			for ( int q = 0; q < 50; q++ )
			{
				var center = new Vector3( random.NextSingle() * 4000, random.NextSingle() * 4000, random.NextSingle() * 60 );
				var query = new SpatialTree.SphereQuery { Center = center, Radius = 150 };
				var results = new List<int>();
				tree.Query( ref query, results );
				var expected = Enumerable.Range( 0, boxes.Count ).Where( i => SphereTouches( center, 150, boxes[i].Min, boxes[i].Max ) ).ToHashSet();
				Assert.IsTrue( expected.IsSubsetOf( results ), $"query {q} found every leaf it touches" );
			}
		}
		finally
		{
			(SpatialTree.MinBatch, SpatialTree.RebuildFactor) = (minBatch, factor);
		}
	}

	/// <summary>
	/// The frame's settle with everything moving (<see cref="SpatialTree.SettleSideBySide"/>): the moves checked and the branches
	/// refitted on the job threads leave a tree like one settled on one thread, whether most leaves leave their padding (a
	/// whole refit), few do among many moves (re-inserted after the check padded them), or the moves are too few to split.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void SideBySideSettlesLeaveWhatOneThreadDoes()
	{
		var (minBatch, factor) = (SpatialTree.MinBatch, SpatialTree.RebuildFactor);
		try
		{
			(SpatialTree.MinBatch, SpatialTree.RebuildFactor) = (256, 1.5f);
			var random = new Random( 9 );
			var (one, sideBySide) = (new SpatialTree(), new SpatialTree());
			var boxes = new List<(Vector3 Min, Vector3 Max)>();
			var leaves = new List<(int One, int SideBySide)>();
			const int Count = 20000;
			for ( int i = 0; i < Count; i++ )
			{
				var at = new Vector3( random.NextSingle() * 4000, random.NextSingle() * 4000, random.NextSingle() * 100 );
				boxes.Add( (at, at + new Vector3( 3 )) );
				leaves.Add( (one.Add( at, at + new Vector3( 3 ), i ), sideBySide.Add( at, at + new Vector3( 3 ), i )) );
			}

			one.Settle();
			sideBySide.Settle();
			void Move( int i, Vector3 at )
			{
				boxes[i] = (at, at + new Vector3( 3 ));
				one.MoveLater( leaves[i].One, at, at + new Vector3( 3 ) );
				sideBySide.MoveLater( leaves[i].SideBySide, at, at + new Vector3( 3 ) );
			}

			for ( int frame = 0; frame < 30; frame++ )
			{
				switch ( frame % 3 )
				{
					// Everything moves well out of its padding
					case 0:
						for ( int i = 0; i < Count; i++ ) Move( i, boxes[i].Min + new Vector3( random.NextSingle() * 80 - 40, random.NextSingle() * 80 - 40, 0 ) );
						break;

					// Everything moves a hair, and a hundred jump: they're re-inserted after the side by side check
					case 1:
						for ( int i = 0; i < Count; i++ ) Move( i, boxes[i].Min + (i < 100 ? new Vector3( 900, 0, 0 ) : new Vector3( 0.01f, 0, 0 )) );
						break;

					// Too few to split
					default:
						for ( int i = 0; i < 500; i++ ) Move( i, boxes[i].Min + new Vector3( 0, 50, 0 ) );
						break;
				}

				one.Settle();
				sideBySide.SettleSideBySide();
				sideBySide.Validate();

				// The running cost after a batch's refit (re-inserts leave it to the next whole refit, on either tree)
				if ( frame % 3 != 1 ) Assert.AreEqual( sideBySide.Cost(), sideBySide.RunningCost, sideBySide.Cost() * 1e-4f, $"the running cost matches the tree's (frame {frame})" );
				Assert.AreEqual( one.Cost(), sideBySide.Cost(), one.Cost() * 1e-4f, $"the same cost as one thread's (frame {frame})" );
			}

			for ( int q = 0; q < 50; q++ )
			{
				var center = new Vector3( random.NextSingle() * 4000, random.NextSingle() * 4000, random.NextSingle() * 100 );
				var query = new SpatialTree.SphereQuery { Center = center, Radius = 150 };
				var (byOne, bySideBySide) = (new List<int>(), new List<int>());
				one.Query( ref query, byOne );
				sideBySide.Query( ref query, bySideBySide );
				CollectionAssert.AreEquivalent( byOne, bySideBySide, $"query {q} finds what one thread's tree finds" );
				var expected = Enumerable.Range( 0, boxes.Count ).Where( i => SphereTouches( center, 150, boxes[i].Min, boxes[i].Max ) ).ToHashSet();
				Assert.IsTrue( expected.IsSubsetOf( bySideBySide ), $"query {q} found every leaf it touches" );
			}
		}
		finally
		{
			(SpatialTree.MinBatch, SpatialTree.RebuildFactor) = (minBatch, factor);
		}
	}

	static bool SphereTouches( Vector3 center, float radius, Vector3 min, Vector3 max )
	{
		var closest = Vector3.Min( Vector3.Max( center, min ), max );
		return (closest - center).LengthSquared <= radius * radius;
	}
}
