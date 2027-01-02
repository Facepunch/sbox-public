using Borealis;
using Borealis.Features;
using BorealisTests.Headless;
using System.Collections.Generic;
using System.Linq;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// Skinning on the CPU: native's transform entry layout for a skinned mesh, bones concatenated with their inverse
/// bind poses, written once a frame for every view, and the bind pose when an object has no bones.
/// </summary>
// Frames go through Borealis's ShadowMapper, whose cache and frame counter are static: one test's frame
// can't run in the middle of another's
[TestClass]
[DoNotParallelize]
public class SkinningTests
{
	static void AreEqual( Vector4 expected, Vector4 actual, string message )
	{
		Assert.IsTrue( expected.Distance( actual ) < 1e-4f, $"{message}: expected {expected}, got {actual}" );
	}

	static void AreEqual( in Matrix3x4 expected, in Matrix3x4 actual, string message )
	{
		AreEqual( expected.Row0, actual.Row0, message );
		AreEqual( expected.Row1, actual.Row1, message );
		AreEqual( expected.Row2, actual.Row2, message );
	}

	[TestMethod]
	public void ConcatAppliesTheSecondFirst()
	{
		var a = new Transform( new Vector3( 1, 2, 3 ), Rotation.From( 10, 70, -20 ), 2 );
		var b = new Transform( new Vector3( -4, 5, 0.5f ), Rotation.From( -30, 15, 5 ), 0.5f );

		// Row-vector matrices: b then a is b * a
		static Matrix ToMatrix( Transform t ) => Matrix.CreateScale( t.Scale ) * Matrix.CreateRotation( t.Rotation ) * Matrix.CreateTranslation( t.Position );
		var expected = Matrix3x4.From( ToMatrix( b ) * ToMatrix( a ) );
		AreEqual( expected, Matrix3x4.Concat( Matrix3x4.From( a ), Matrix3x4.From( b ) ), "a after b" );
	}

	static (RenderSystem System, RenderWorld World, MeshObject Object) SkinnedScene( int blendWeights, bool posed )
	{
		var world = new RenderWorld();
		var obj = new MeshObject( TestSkinnedMesh( blendWeights ), new Transform( new Vector3( 20, 0, 0 ) ) ) { Tint = new Color( 0.5f, 1, 1 ) };
		if ( posed ) obj.SetBones( [new Transform( new Vector3( 20, 1, 0 ) ), new Transform( new Vector3( 20, 0, 3 ), Rotation.From( 0, 90, 0 ) )] );
		world.Add( obj );

		var system = new RenderSystem();
		return (system, world, obj);
	}

	[TestMethod]
	public void EntriesMatchNativeLayout()
	{
		var (system, world, obj) = SkinnedScene( 4, posed: true );
		using var _ = system;
		var feature = system.GetFeature<MeshRenderFeature>();

		CollectAndPrepare( system, world, LookingDownX() );

		// A skinned run of one, whose instance reads its base entry
		var run = feature.RunsFor( system.MainPass ).Opaque.Single();
		Assert.IsTrue( run.Skinned );
		Assert.AreEqual( 1, run.Count );

		var slot = SkinSlot( system, obj );
		var transforms = system.Transforms;

		// Base: tint, alpha, blend weights, its cache block (taken before its run names it), and the "animation scale" native writes
		var first = transforms[slot];
		Assert.AreEqual( 4u, first.BlendWeightCount );
		Assert.AreNotEqual( uint.MaxValue, first.VertexCacheOffset );
		Assert.AreEqual( 1.0f, first.Alpha );
		Assert.AreEqual( 0x80FFFFu, first.TintRgb888 );
		AreEqual( new Vector4( 0, 0, 1, 1 ), first.Row0, "base entry" );

		// Then the morph entry, then each render bone: the model bone it follows, after its inverse bind pose
		var skin = obj.Mesh.SkinFor( 0 );
		for ( int b = 0; b < 2; b++ )
		{
			var world0 = obj.BoneMatrices[skin.MasterBones[b]];
			var expected = Matrix3x4.Concat( world0, skin.InverseBindPoses[b] );
			var entry = transforms[slot + 2 + b];
			AreEqual( expected, new Matrix3x4 { Row0 = entry.Row0, Row1 = entry.Row1, Row2 = entry.Row2 }, $"bone {b}" );
		}

		Assert.AreEqual( slot, transforms.InstanceSlot( run.FirstInstance ), "the run's instance reads the base entry" );
	}

	sealed class MorphHandle( int handle ) : IMorphSource
	{
		public int Queue( GpuMesh mesh, int modelMesh ) => handle;
	}

	/// <summary>
	/// A morphing mesh the atlas found no room for is skinned unmorphed, rigid or skinned, while one placed beside it in the
	/// same frame is skinned with its morphs and takes its rectangle: its morph entry isn't written with an empty rectangle
	/// another mesh's texels would be read through.
	/// </summary>
	[TestMethod]
	public void MorphsTheAtlasHadNoRoomForDrawUnmorphed()
	{
		var draw = new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, null );
		var rigid = new RenderMesh( new HeadlessMesh( "rigid" ), UnitBox, [[draw]] );
		rigid.SetSkinning( [new RenderMesh.MeshSkin { BlendWeightCount = 1, VertexCount = 24, InverseBindPoses = [], MasterBones = [], Morphs = true }], [] );
		var bones = TestSkinnedMesh( 1 );
		var skin = bones.SkinFor( 0 );
		skin.Morphs = true;
		var skinned = new RenderMesh( new HeadlessMesh( "skinned" ), UnitBox, [[draw]] );
		skinned.SetSkinning( [skin], bones.BindPose );

		// Handles 0 and 2 placed, 1 and 3 not
		var world = new RenderWorld();
		var objects = new MeshObject[4];
		for ( int i = 0; i < 4; i++ ) world.Add( objects[i] = new MeshObject( i < 2 ? rigid : skinned, new Transform( new Vector3( 20, i * 3 - 4, 0 ) ) ) { MorphSource = new MorphHandle( i ) } );
		static Vector4 Placed( int handle ) => new( 1 + handle * 10, 8, 1, 4 );
		var device = HeadlessRenderHost.Headless;
		device.MorphSubrects = handle => handle % 2 == 0 ? Placed( handle ) : default;

		try
		{
			using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
			using var system = new RenderSystem();
			Borealis.Shadows.ShadowMapper.ResetCache();
			using var frame = device.Capture();
			RenderHost.Current.NextFrame();
			system.Render( world, LookingDownX(), target );

			// Each object's dispatch, by its base slot
			var morphed = new Dictionary<int, bool>();
			foreach ( var command in frame.Submissions.SelectMany( x => x.Commands ).Where( x => x.Op == GpuOp.DispatchSkinning ) )
			{
				foreach ( var slot in command.Slots ) morphed[slot] = command.Morph;
			}

			for ( int i = 0; i < 4; i++ )
			{
				var kind = i < 2 ? "rigid" : "skinned";
				var slot = SkinSlot( system, objects[i] );
				Assert.IsTrue( morphed.TryGetValue( slot, out var withMorphs ), $"{kind} mesh {i}: skinned" );
				Assert.AreEqual( i % 2 == 0, withMorphs, $"{kind} mesh {i}: {(i % 2 == 0 ? "with its morphs" : "unmorphed, its morphs unplaced")}" );
				var morph = system.Transforms[slot + 1];
				var subrect = new Vector4( morph.Row0.z, morph.Row0.w, morph.Row1.w, morph.Row2.w );
				Assert.AreEqual( i % 2 == 0 ? Placed( i ) : default, subrect, $"{kind} mesh {i}: its morph entry" );
			}
		}
		finally
		{
			device.MorphSubrects = null;
		}
	}

	/// <summary>
	/// Objects the vertex cache has no room for in a frame are left out of every view's draws, rather than drawn from a block
	/// skinned for another object: each instance any view draws reads its own object's block. The next frame draws them all.
	/// </summary>
	[TestMethod]
	public void ObjectsTheVertexCacheHasNoRoomForAreNotDrawn()
	{
		var mesh = TestSkinnedMesh( 4 );
		Assert.IsTrue( mesh.SkinFor( 0 ).UsesVertexCache );
		var world = new RenderWorld();
		var objects = new MeshObject[3];
		for ( int i = 0; i < objects.Length; i++ )
		{
			world.Add( objects[i] = new MeshObject( mesh, new Transform( new Vector3( 20, i * 4 - 4, 0 ) ) ) );
			objects[i].SetBones( [new Transform( new Vector3( 20, i * 4 - 4, i ) ), new Transform( new Vector3( 20, i * 4 - 4, 3 ), Rotation.From( 0, 30 * i, 0 ) )] );
		}

		var device = HeadlessRenderHost.Headless;
		try
		{
			using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
			using var system = new RenderSystem();
			var feature = system.GetFeature<MeshRenderFeature>();
			Borealis.Shadows.ShadowMapper.ResetCache();

			// Room for two of the three
			device.VertexCacheRoom = 2;
			RenderHost.Current.NextFrame();
			system.Render( world, LookingDownX(), target );

			var drawn = DrawnSlots( system, feature );
			Assert.IsTrue( drawn.Main.Count > 0 && drawn.Shadow.Count > 0, "the main view and a cascade drew skinned objects" );
			var drawnSlots = drawn.Main.Concat( drawn.Shadow ).Distinct().ToArray();
			var blocks = drawnSlots.Select( x => system.Transforms[x].VertexCacheOffset ).ToArray();
			Assert.IsFalse( blocks.Contains( uint.MaxValue ), "every drawn instance reads a block" );
			Assert.AreEqual( drawnSlots.Length, blocks.Distinct().Count(), $"of its own object's, none skinned for another (blocks {string.Join( ", ", blocks )})" );

			var slots = objects.Select( x => SkinSlot( system, x ) ).ToArray();
			Assert.AreEqual( 1, slots.Count( x => x < 0 ), "one object found no room" );
			CollectionAssert.AreEquivalent( slots.Where( x => x >= 0 ).ToArray(), drawnSlots, "the other two are drawn" );

			// The next frame has room for all
			device.VertexCacheRoom = -1;
			RenderHost.Current.NextFrame();
			system.Render( world, LookingDownX(), target );
			drawn = DrawnSlots( system, feature );
			slots = objects.Select( x => SkinSlot( system, x ) ).ToArray();
			Assert.IsTrue( slots.All( x => x >= 0 ) );
			CollectionAssert.AreEquivalent( slots, drawn.Main.Distinct().ToArray() );
		}
		finally
		{
			device.VertexCacheRoom = -1;
		}
	}

	/// <summary>The base slots the skinned runs' instances read, in the main view and the shadow views.</summary>
	static (List<int> Main, List<int> Shadow) DrawnSlots( RenderSystem system, MeshRenderFeature feature )
	{
		List<int> Slots( IEnumerable<MeshRenderFeature.Run> runs ) => runs.Where( r => r.Skinned )
			.SelectMany( r => Enumerable.Range( r.FirstInstance, r.Count ) ).Select( system.Transforms.InstanceSlot ).ToList();
		return (Slots( feature.RunsFor( system.MainPass ).Opaque ), Slots( system.ShadowMaps.Passes.ToArray().SelectMany( p => feature.RunsFor( p ).Opaque ) ));
	}

	[TestMethod]
	public void BonesAreWrittenOnceAFrame()
	{
		var (system, world, obj) = SkinnedScene( 4, posed: true );
		using var _ = system;
		var feature = system.GetFeature<MeshRenderFeature>();
		Borealis.Shadows.ShadowMapper.ResetCache();

		// The sun's cascades see it too
		CollectAndPrepare( system, world, LookingDownX() );

		var slot = SkinSlot( system, obj );
		var shadowRuns = system.ShadowMaps.Passes.ToArray().SelectMany( p => feature.RunsFor( p ).Opaque ).Where( r => r.Skinned ).ToArray();
		Assert.IsTrue( shadowRuns.Length > 0, "a cascade drew it" );
		Assert.AreEqual( slot + 4, system.Transforms.Count, "every view shares the one base entry and set of bones" );
		foreach ( var run in shadowRuns )
			Assert.AreEqual( slot, system.Transforms.InstanceSlot( run.FirstInstance ) );

		// Next frame they're written again
		CollectAndPrepare( system, world, LookingDownX() );
		Assert.AreEqual( 4, system.Transforms.Count );
	}

	/// <summary>
	/// An object nothing poses, morphs or deforms is drawn rigid at its transform, its vertices as they're stored, as a model
	/// placed as it is always was (native's <c>BaseSceneObjectDesc</c>): one transform entry naming no weights, no bones.
	/// </summary>
	[TestMethod]
	public void UnposedObjectsDrawRigid()
	{
		var (system, world, obj) = SkinnedScene( 4, posed: false );
		using var _ = system;

		CollectAndPrepare( system, world, LookingDownX() );

		Assert.IsFalse( obj.IsSkinned );
		var run = system.GetFeature<MeshRenderFeature>().RunsFor( system.MainPass ).Opaque.Single();
		Assert.IsFalse( run.Skinned );
		var entry = system.Transforms[system.Transforms.InstanceSlot( run.FirstInstance )];
		Assert.AreEqual( 0u, entry.BlendWeightCount );
		AreEqual( Matrix3x4.From( obj.Transform ), new Matrix3x4 { Row0 = entry.Row0, Row1 = entry.Row1, Row2 = entry.Row2 }, "its transform" );
		Assert.AreEqual( 1, system.Transforms.Count, "and nothing else" );
	}

	/// <summary>
	/// An object is skinned from the frame something poses it, and rigid again once its pose is taken away.
	/// </summary>
	[TestMethod]
	public void PosingAnObjectSkinsIt()
	{
		var (system, world, obj) = SkinnedScene( 4, posed: false );
		using var _ = system;
		var feature = system.GetFeature<MeshRenderFeature>();

		CollectAndPrepare( system, world, LookingDownX() );
		Assert.IsFalse( feature.RunsFor( system.MainPass ).Opaque.Single().Skinned, "unposed: rigid" );

		obj.SetBones( [new Transform( new Vector3( 20, 1, 0 ) ), new Transform( new Vector3( 20, 0, 3 ), Rotation.From( 0, 90, 0 ) )] );
		CollectAndPrepare( system, world, LookingDownX() );
		Assert.IsTrue( feature.RunsFor( system.MainPass ).Opaque.Single().Skinned, "posed: skinned" );
		Assert.AreEqual( 4u, system.Transforms[SkinSlot( system, obj )].BlendWeightCount );

		obj.SetBones( [] );
		CollectAndPrepare( system, world, LookingDownX() );
		Assert.IsFalse( feature.RunsFor( system.MainPass ).Opaque.Single().Skinned, "its pose taken away: rigid again" );
	}

	/// <summary>
	/// Skinned objects of the same mesh instance together whatever skins them: each instance reads its own base entry,
	/// so its own bones and vertex cache block.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 4 )]
	public void SkinnedObjectsInstanceTogether( int blendWeights )
	{
		var mesh = TestSkinnedMesh( blendWeights );
		var world = new RenderWorld();
		var a = new MeshObject( mesh, new Transform( new Vector3( 20, 0, 0 ) ) );
		var b = new MeshObject( mesh, new Transform( new Vector3( 20, 5, 0 ) ) );
		a.SetBones( [new Transform( new Vector3( 20, 1, 0 ) ), new Transform( new Vector3( 20, 0, 3 ) )] );
		b.SetBones( [new Transform( new Vector3( 20, 6, 0 ) ), new Transform( new Vector3( 20, 5, 3 ) )] );
		world.Add( a );
		world.Add( b );

		using var system = new RenderSystem();
		CollectAndPrepare( system, world, LookingDownX() );

		var run = system.GetFeature<MeshRenderFeature>().RunsFor( system.MainPass ).Opaque.Single();
		Assert.IsTrue( run.Skinned );
		Assert.AreEqual( 2, run.Count );
		int[] read = [system.Transforms.InstanceSlot( run.FirstInstance ), system.Transforms.InstanceSlot( run.FirstInstance + 1 )];
		CollectionAssert.AreEquivalent( new[] { SkinSlot( system, a ), SkinSlot( system, b ) }, read, "each instance reads its own base entry" );
	}

	static int SkinSlot( RenderSystem system, MeshObject obj ) => system.Transforms.SkinSlotsOf( obj )[0];
}
