using System;
using Sandbox.Rendering;

namespace SceneTests.Core;

[TestClass, DoNotParallelize]
public class GizmoRenderingTests
{
	[TestInitialize]
	public void Initialize() => ThreadSafe.MarkMainThread();

	[TestMethod]
	public void PublicScopeSignaturesRemainCompatible()
	{
		Assert.AreEqual( typeof( IDisposable ), typeof( Gizmo ).GetMethod( "Scope", [typeof( string )] ).ReturnType );
		Assert.AreEqual( typeof( IDisposable ), typeof( Gizmo.Instance ).GetMethod( "Push" ).ReturnType );
		Assert.AreEqual( typeof( IDisposable ), typeof( Gizmo.GizmoHitbox ).GetMethod( "LineScope" ).ReturnType );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ObjectAndAutomaticScopePathsHaveSeparateCacheEntries( bool objectFirst )
	{
		using var instance = new Gizmo.Instance();
		for ( var i = 0; i < 2; ++i )
		{
			var isObject = i == 0 ? objectFirst : !objectFirst;
			instance.scope = default;
			instance.SetScopePath( null, 0, objectScope: isObject );
			var expected = isObject ? "object-0" : "/Scope0";
			Assert.AreEqual( expected, instance.scope.Path );
			Assert.AreEqual( Gizmo.HashString( expected ), instance.scope.PathHash );
		}
	}

	[TestMethod]
	public void IsChildSelectedIsTrueWhenAChildGameObjectIsSelected()
	{
		var oldLibrary = Game.TypeLibrary;
		Game.TypeLibrary = SharedTypeLibrary.EngineAndTests;
		var scene = new Scene( true, false );
		try
		{
			using var sceneScope = scene.PushScope();
			using var gizmo = new Gizmo.Instance();
			gizmo.Settings.GizmosEnabled = true;

			var parent = scene.CreateObject();
			var probe = parent.Components.Create<GizmoChildSelectionProbe>();
			var child = scene.CreateObject();
			child.SetParent( parent );

			gizmo.Selection.Add( child );
			using ( gizmo.PushScope() ) scene.DrawGizmos();
			Assert.AreEqual( true, probe.ChildSelected, "selecting a child should report IsChildSelected on the parent" );
			Assert.AreEqual( false, probe.Selected );

			gizmo.Selection.Clear();
			gizmo.Selection.Add( parent );
			using ( gizmo.PushScope() ) scene.DrawGizmos();
			Assert.AreEqual( false, probe.ChildSelected, "selecting the object itself is not a child selection" );
			Assert.AreEqual( true, probe.Selected );
		}
		finally
		{
			scene.Destroy();
			Game.TypeLibrary = oldLibrary;
		}
	}

	[TestMethod]
	public void BatchingPreservesAutomaticScopeNumbers()
	{
		using var instance = new Gizmo.Instance();
		using var frame = instance.Push();
		using ( Gizmo.Scope( "first" ) ) Gizmo.Draw.Sprite( 0, 1, Texture.White );
		using ( Gizmo.Scope( "second" ) )
		{
			Gizmo.Draw.Sprite( 0, 1, Texture.White );
			using var scope = Gizmo.Scope();
			Assert.AreEqual( "/second/Scope1", Gizmo.Path );
		}
	}

	[TestMethod]
	public void ModelsDoNotSplitSpritesFromTheirSeparateOverlayLayer()
	{
		using var instance = new Gizmo.Instance();
		using ( instance.Push() )
		{
			Gizmo.Draw.Sprite( 0, 1, Texture.White );
			Gizmo.Draw.Model( Model.Cube );
			Gizmo.Draw.Color = Color.Red;
			Gizmo.Draw.Sprite( Vector3.Up, 1, Texture.White );
		}
		Assert.AreEqual( 2, instance.World.SceneObjects.Count );
	}

	/// <summary>
	/// A skinned model drawn from DrawGizmos follows its object when it moves, without the caller updating its bones (issue 10174).
	/// </summary>
	[TestMethod]
	public void MovingSkinnedGizmoModelMovesItsBones()
	{
		var model = LoadSkinnedModel();
		var owner = new object();
		var start = new Transform( new Vector3( 16, 32, 64 ) );
		var translated = new Transform( new Vector3( 48, -40, 64 ) );
		var turned = new Transform( new Vector3( 80, 24, 96 ), Rotation.FromYaw( 90 ) );

		// Only DrawGizmos's call: nothing touches the bones between frames
		using var instance = new Gizmo.Instance();
		var first = DrawModel( instance, owner, start, model );
		var startBone = start.ToLocal( first.GetBoneWorldTransform( SkinnedBone ) );

		// The first move only translates, as dragging with the move tool does
		var atTranslated = DrawModel( instance, owner, translated, model );
		var translatedBone = translated.ToLocal( atTranslated.GetBoneWorldTransform( SkinnedBone ) );

		Assert.AreSame( first, atTranslated, "the gizmo model is reused across frames" );
		Assert.AreEqual( 0f, translatedBone.Position.Distance( startBone.Position ), 0.01f, "the bone keeps its place on the object after a translation" );
		Assert.AreEqual( 0f, translatedBone.Rotation.Distance( startBone.Rotation ), 0.1f, "the bone keeps its rotation on the object after a translation" );

		var atTurned = DrawModel( instance, owner, turned, model );
		var turnedBone = turned.ToLocal( atTurned.GetBoneWorldTransform( SkinnedBone ) );

		Assert.AreSame( first, atTurned, "the gizmo model is reused across frames" );
		Assert.AreEqual( 0f, turnedBone.Position.Distance( startBone.Position ), 0.01f, "the bone follows the object as it turns" );
		Assert.AreEqual( 0f, turnedBone.Rotation.Distance( startBone.Rotation ), 0.1f, "the bone turns with the object" );
	}

	/// <summary>
	/// A skinned gizmo model given a non-bind pose keeps that pose when its object moves: only the world-space bones follow.
	/// </summary>
	[TestMethod]
	public void MovingPosedSkinnedGizmoModelKeepsItsPose()
	{
		var model = LoadSkinnedModel();
		var owner = new object();
		var start = new Transform( new Vector3( 16, 32, 64 ) );
		var end = new Transform( new Vector3( 80, 24, 96 ), Rotation.FromYaw( 90 ) );

		using var instance = new Gizmo.Instance();
		var first = DrawModel( instance, owner, start, model );

		// The caller poses the model once, as DrawGizmos might after drawing it
		first.UpdateToBindPose();
		var bindBone = start.ToLocal( first.GetBoneWorldTransform( SkinnedBone ) );
		var bindPose = first.GetParentSpaceBone( SkinnedBone );
		var pose = new Transform( bindPose.Position + new Vector3( 0, 0, 24 ), bindPose.Rotation * Rotation.FromPitch( 45 ) );
		first.UpdateToBindPose( () => first.SetParentSpaceBone( SkinnedBone, pose ) );

		var posedBone = start.ToLocal( first.GetBoneWorldTransform( SkinnedBone ) );
		Assert.AreNotEqual( 0f, posedBone.Position.Distance( bindBone.Position ), 0.01f, "the pose moves the bone away from the bind pose" );

		var moved = DrawModel( instance, owner, end, model );
		var movedBone = end.ToLocal( moved.GetBoneWorldTransform( SkinnedBone ) );
		var keptPose = moved.GetParentSpaceBone( SkinnedBone );

		Assert.AreSame( first, moved, "the gizmo model is reused across frames" );
		Assert.AreEqual( 0f, movedBone.Position.Distance( posedBone.Position ), 0.01f, "the posed bone follows the object" );
		Assert.AreEqual( 0f, movedBone.Rotation.Distance( posedBone.Rotation ), 0.1f, "the posed bone turns with the object" );
		Assert.AreEqual( 0f, keptPose.Position.Distance( pose.Position ), 0.01f, "the pose position is kept" );
		Assert.AreEqual( 0f, keptPose.Rotation.Distance( pose.Rotation ), 0.1f, "the pose rotation is kept" );
	}

	const int SkinnedBone = 1;

	static Model LoadSkinnedModel()
	{
		var model = Model.Load( "models/citizen_human/human.vmdl" );
		if ( model is not { IsValid: true } || model.BoneCount <= SkinnedBone ) Missing.Content( "The compiled Citizen human model is required." );
		return model;
	}

	static SceneModel DrawModel( Gizmo.Instance instance, object owner, Transform transform, Model model )
	{
		using ( instance.Push() )
		using ( Gizmo.ObjectScope( owner, transform ) )
			return Gizmo.Draw.Model( model );
	}

	[TestMethod, TestCategory( Allocations.Category )]
	public void LargeSphereBuffersSettleWithoutAllocating()
	{
		using var instance = new Gizmo.Instance();
		Allocations.AssertSettles( "uncached sphere resolutions", () =>
		{
			using var frame = instance.Push();
			Gizmo.Draw.LineSphere( Vector3.Zero, 16, 129 );
			Gizmo.Draw.SolidSphere( Vector3.Zero, 16, 129, 129 );
		} );
	}

	[TestMethod, TestCategory( Allocations.Category )]
	public void StableScopePathsAndLineScopesDoNotAllocate()
	{
		using var instance = new Gizmo.Instance();
		var owner = new object();
		Allocations.AssertSettles( "named, automatic, object and line scopes", () =>
		{
			using var frame = instance.Push();
			for ( var i = 0; i < 100; ++i )
			{
				using var obj = Gizmo.ObjectScope( owner, Transform.Zero );
				using var named = Gizmo.Scope( "bounds" );
				using var automatic = Gizmo.Scope();
				using var lines = Gizmo.Hitbox.LineScope();
			}
		} );
	}

	[TestMethod, TestCategory( Allocations.Category )]
	public void DeepPublicScopesDoNotAllocateAfterWarmup()
	{
		using var instance = new Gizmo.Instance();
		var scopes = new IDisposable[512];
		Allocations.AssertSettles( "512 nested public scopes", () =>
		{
			using var frame = instance.Push();
			for ( var i = 0; i < scopes.Length; ++i ) scopes[i] = Gizmo.Scope( "nested" );
			for ( var i = scopes.Length - 1; i >= 0; --i ) { scopes[i].Dispose(); scopes[i] = null; }
		} );
	}

	[TestMethod, TestCategory( Allocations.Category )]
	public void DrawingStableObjectsDoesNotAllocate()
	{
		using var instance = new Gizmo.Instance();
		var objects = Enumerable.Range( 0, 100 ).Select( _ => new object() ).ToArray();
		Allocations.AssertSettles( "100 object bounding boxes", () =>
		{
			using var frame = instance.Push();
			for ( var i = 0; i < objects.Length; ++i )
			{
				using var scope = Gizmo.ObjectScope( objects[i], new Transform( Vector3.Left * i ) );
				Gizmo.Draw.LineBBox( BBox.FromPositionAndSize( 0, 16 ) );
			}
		} );
		Assert.AreEqual( 1, instance.World.SceneObjects.Count );
	}

	[TestMethod]
	public void CompatibleGeometryBatchesAcrossObjectScopes()
	{
		using var instance = new Gizmo.Instance();
		using ( instance.Push() )
		{
			for ( var i = 0; i < 20; ++i )
			{
				using var scope = Gizmo.ObjectScope( new object(), new Transform( Vector3.Left * i ) );
				Gizmo.Draw.LineBBox( BBox.FromPositionAndSize( 0, 16 ) );
			}
		}
		Assert.AreEqual( 1, instance.World.SceneObjects.Count );
		using ( instance.Push() ) { }
		Assert.AreEqual( 0, instance.World.SceneObjects.Count( x => x.RenderingEnabled ) );
		for ( var i = 0; i < 65; ++i ) { using var frame = instance.Push(); }
		Assert.AreEqual( 0, instance.World.SceneObjects.Count );
	}

	[TestMethod]
	public void RenderStateChangesSplitBatches()
	{
		using var instance = new Gizmo.Instance();
		using ( instance.Push() )
		{
			Gizmo.Draw.SolidBox( BBox.FromPositionAndSize( 0, 16 ) );
			Gizmo.Draw.CullBackfaces = true;
			Gizmo.Draw.SolidBox( BBox.FromPositionAndSize( 0, 16 ) );
			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.SolidBox( BBox.FromPositionAndSize( 0, 16 ) );
		}
		Assert.AreEqual( 3, instance.World.SceneObjects.Count );
	}

	[TestMethod]
	public void NestedInstancesKeepTheirOwnGeometry()
	{
		using var outer = new Gizmo.Instance();
		using var inner = new Gizmo.Instance();
		using ( outer.Push() )
		{
			using var scope = Gizmo.Scope( "outer", Vector3.Left );
			Gizmo.Draw.Line( 0, Vector3.Up );
			using ( inner.Push() ) Gizmo.Draw.Line( 0, Vector3.Forward );
			Assert.AreEqual( "/outer", Gizmo.Path );
			Assert.AreEqual( Vector3.Left, Gizmo.Transform.Position );
			Gizmo.Draw.Line( 0, Vector3.Down );
		}
		Assert.AreEqual( 2, outer.World.SceneObjects.Count );
		Assert.AreEqual( 1, inner.World.SceneObjects.Count );
	}

	[TestMethod]
	public void AutomaticScopeNamesAndStateAreRestored()
	{
		using var instance = new Gizmo.Instance();
		using var frame = instance.Push();
		using ( Gizmo.Scope() ) Assert.AreEqual( "/Scope0", Gizmo.Path );
		using ( Gizmo.Scope() ) Assert.AreEqual( "/Scope1", Gizmo.Path );
		using ( Gizmo.Scope( null, Transform.Zero ) ) Assert.AreEqual( "/", Gizmo.Path );
		Assert.AreEqual( "", Gizmo.Path );
		Assert.AreEqual( Transform.Zero, Gizmo.Transform );
	}

	[TestMethod]
	public void TextSeparatesGeometrySubmissions()
	{
		using var instance = new Gizmo.Instance();
		var draw = Gizmo.Draw;
		using ( instance.Push() )
		{
			draw.Line( 0, Vector3.Up );
			draw.ScreenText( "between lines", 0 );
			draw.Line( 0, Vector3.Down );
		}
		Assert.AreEqual( 3, instance.World.SceneObjects.Count );
	}

	[TestMethod]
	public void FlushHidesUnusedGeometryBeforeCameraSubmission()
	{
		using var instance = new Gizmo.Instance();
		using ( instance.Push() )
		{
			Gizmo.Draw.Line( 0, Vector3.Up );
			Gizmo.Draw.SolidBox( BBox.FromPositionAndSize( 0, 16 ) );
		}
		using ( instance.Push() )
		{
			Gizmo.Draw.Line( 0, Vector3.Up );
			Gizmo.Draw.End();
			Assert.AreEqual( 1, instance.World.SceneObjects.Count( x => x.RenderingEnabled ) );
		}
	}

	[TestMethod]
	public void RetainedBuffersOnlyUploadChangedVertices()
	{
		if ( !Graphics.IsAvailable ) Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );
		var world = new SceneWorld();
		var batch = new VertexSceneObject( world )
		{
			State = new( Graphics.PrimitiveType.Lines, Material.Load( "materials/gizmo/line.vmat" ), null, false, false, 1, Color.White ),
			Transform = Transform.Zero
		};
		try
		{
			Submit( Vector3.Up );
			Assert.AreEqual( 1, batch.UploadCount );
			Submit( Vector3.Up );
			Assert.AreEqual( 1, batch.UploadCount );
			batch.Transform = new Transform( Vector3.Left );
			Submit( Vector3.Up );
			Assert.AreEqual( 1, batch.UploadCount );
			Submit( Vector3.Down );
			Assert.AreEqual( 2, batch.UploadCount );
			batch.Write();
			Assert.IsFalse( batch.RenderingEnabled );
			Submit( Vector3.Down );
			Assert.IsTrue( batch.RenderingEnabled );
			Assert.AreEqual( 1, world.SceneObjects.Count );
		}
		finally
		{
			batch.Delete();
			world.Delete();
		}

		void Submit( Vector3 end )
		{
			batch.Vertices.Add( new Vertex( Vector3.Zero, Color.White ) );
			batch.Vertices.Add( new Vertex( end, Color.White ) );
			batch.Write();
		}
	}

	/// <summary>
	/// A batch written for the next frame while the render thread draws the last (the editor's gizmo frame runs ahead of the
	/// render thread's join): the frame drawing draws the buffer, count, material and primitive type it was handed over with.
	/// Read live, a batch slot reused for another draw drew its lines as the next frame's triangles (issue 12531).
	/// </summary>
	[TestMethod]
	public void ABatchRewrittenSinceAHandOverDrawsAsHandedOver()
	{
		if ( !Graphics.IsAvailable ) Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );
		var overlapping = RenderSync.Overlapping;
		var world = new SceneWorld();
		var line = Material.Load( "materials/gizmo/line.vmat" );
		var solid = Material.Load( "materials/gizmo/solid.vmat" );
		var batch = new VertexSceneObject( world ) { Transform = Transform.Zero };
		try
		{
			RenderSync.Overlapping = true;
			batch.State = new( Graphics.PrimitiveType.Lines, line, null, false, false, 1, Color.White );
			Submit( 2 );
			var handedOver = DrawOf( batch, onRenderThread: false ).Value.Buffer;

			// The next frame reuses the slot for more triangles than the buffer holds, so it makes another
			RenderSync.HandOver();
			batch.State = new( Graphics.PrimitiveType.Triangles, solid, null, false, false, 1, Color.White );
			Submit( 6 );

			Assert.AreEqual( (line, handedOver, 2, Graphics.PrimitiveType.Lines), DrawOf( batch, onRenderThread: true ), "the frame handed over draws what it was handed over with" );

			var next = DrawOf( batch, onRenderThread: false ).Value;
			Assert.AreEqual( (solid, 6, Graphics.PrimitiveType.Triangles), (next.Material, next.Count, next.Type), "the main thread draws the next" );
			Assert.AreNotSame( handedOver, next.Buffer );
			Assert.IsFalse( handedOver.IsValid, "the old buffer is disposed for the main thread" );

			// Emptied for the frame after: the frame handed over still draws its triangles
			RenderSync.HandOver();
			batch.Write();
			Assert.AreEqual( (solid, next.Buffer, 6, Graphics.PrimitiveType.Triangles), DrawOf( batch, onRenderThread: true ) );
			Assert.IsNull( DrawOf( batch, onRenderThread: false ), "the next frame draws nothing" );
		}
		finally
		{
			RenderSync.Overlapping = overlapping;
			batch.Delete();
			world.Delete();
		}

		void Submit( int count )
		{
			for ( var i = 0; i < count; i++ ) batch.Vertices.Add( new Vertex( new Vector3( i, 0, 0 ), Color.White ) );
			batch.Write();
		}
	}

	// The batch's draw as a frame records it, on the render thread or the main thread, or null if it draws nothing
	static (Material Material, GpuBuffer Buffer, int Count, Graphics.PrimitiveType Type)? DrawOf( VertexSceneObject batch, bool onRenderThread )
	{
		var into = new DrawRecording();
		var backend = new RecordingRenderBackend();
		using var view = new RecordingFrameView { Into = into, Facts = new GameDrawExtract.ViewFacts { CubeFace = -1 } };
		backend.Begin( into, new NativeEngine.RenderViewport( new Rect( 0, 0, 64, 64 ), 0, 1 ) );
		RenderSync.MarkRenderThread( onRenderThread );
		try
		{
			using var scope = Graphics.RecordingScope.Create( backend, view, into, SceneLayerType.Translucent, ImageFormat.RGBA16161616F, MultisampleAmount.MultisampleNone );
			batch.RenderSceneObject();
		}
		finally
		{
			RenderSync.MarkRenderThread( false );
			backend.End();
		}

		Material material = null;
		foreach ( var entry in into.Entries )
		{
			if ( entry.Op == DrawRecording.Op.SetRenderState ) material = (Material)entry.A;
			else if ( entry.Op == DrawRecording.Op.Draw ) return (material, (GpuBuffer)entry.A, entry.I1, (Graphics.PrimitiveType)entry.U0);
		}

		return null;
	}
}

public sealed class GizmoChildSelectionProbe : Component
{
	public bool? Selected;
	public bool? ChildSelected;

	protected override void DrawGizmos()
	{
		Selected = Gizmo.IsSelected;
		ChildSelected = Gizmo.IsChildSelected;
	}
}
