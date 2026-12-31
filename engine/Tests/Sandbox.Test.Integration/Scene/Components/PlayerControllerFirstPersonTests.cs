using System.Collections.Generic;

namespace SceneTests.Components;

public partial class PlayerControllerTest
{
	[TestMethod]
	public void ThirdPersonBodyVisibilityFollowsFinalCameraView()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var (pc, body) = CreateFirstPersonPlayer( scene );
		pc.ThirdPerson = true;
		var modifier = (ICameraModifier)pc;

		// A final camera close to the eyes hides the body, regardless of the boom distance.
		modifier.PostCameraSetup( scene.Camera, new CameraView { Position = pc.EyeTransform.Position } );
		pc.OnPreRenderInternal();
		Assert.IsTrue( body.SceneObject.Tags.Has( "viewer" ) );

		// A seated orbit camera moves it away again after the controller's camera pass.
		modifier.PostCameraSetup( scene.Camera, new CameraView { Position = pc.EyeTransform.Position + Vector3.Backward * 200 } );
		pc.OnPreRenderInternal();
		Assert.IsFalse( body.SceneObject.Tags.Has( "viewer" ) );
		Assert.AreEqual( 0, ShadowCopiesOf( scene, body ).Count );

		// Composing another camera must not change the local viewer's visibility.
		var otherCamera = scene.CreateObject().Components.Create<CameraComponent>();
		modifier.PostCameraSetup( otherCamera, new CameraView { Position = pc.EyeTransform.Position } );
		pc.OnPreRenderInternal();
		Assert.IsFalse( body.SceneObject.Tags.Has( "viewer" ) );
	}

	/// <summary>
	/// A first person player with a plain body model, a main camera and one pre-render applied.
	/// </summary>
	static (PlayerController Controller, ModelRenderer Body) CreateFirstPersonPlayer( Scene scene )
	{
		scene.CreateObject().Components.Create<CameraComponent>();
		scene.UpdateMainCamera();

		var pc = CreatePlayer( scene, Vector3.Zero );
		pc.ThirdPerson = false;

		var bodyGo = scene.CreateObject();
		bodyGo.Name = "Body Model";
		bodyGo.Parent = pc.GameObject;
		var body = bodyGo.Components.Create<ModelRenderer>();
		body.Model = Model.Load( "models/dev/box.vmdl" );

		pc.OnPreRenderInternal();
		return (pc, body);
	}

	/// <summary>
	/// The local shadow-only copies cast for a renderer's scene object.
	/// </summary>
	static List<SceneObject> ShadowCopiesOf( Scene scene, ModelRenderer renderer )
	{
		var copies = new List<SceneObject>();
		foreach ( var so in scene.SceneWorld.SceneObjects )
		{
			if ( so.Component == renderer && so != renderer.SceneObject && so.Flags.ExcludeGameLayer && so.Flags.CastShadows )
				copies.Add( so );
		}
		return copies;
	}

	/// <summary>
	/// In first person the body root carries the viewer tag, so the body and every effect, light and non-model renderer
	/// under it is excluded from the viewer's camera only - other cameras still see it untouched. The shadow the tag
	/// takes away from the viewer comes back from a local shadow-only copy. RenderType is never rewritten.
	/// </summary>
	[TestMethod]
	public void FirstPersonHidesBodyOnlyFromViewerAndKeepsShadows()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var (pc, body) = CreateFirstPersonPlayer( scene );
		var so = body.SceneObject;

		var effectGo = scene.CreateObject();
		effectGo.Parent = body.GameObject;
		effectGo.Components.Create<LineRenderer>();
		pc.OnPreRenderInternal();

		Assert.IsTrue( pc.GameObject.Tags.Has( "viewer", false ), "The body root is tagged for the viewer's camera" );
		Assert.IsTrue( effectGo.Tags.Has( "viewer" ), "Non-model renderers under the body inherit the tag" );
		Assert.IsTrue( so.Tags.Has( "viewer" ), "The model is hidden by the tag" );
		Assert.IsFalse( so.Flags.ExcludeGameLayer, "The original stays in the game layer for other cameras" );
		Assert.IsTrue( so.Flags.CastShadows );
		Assert.AreEqual( ModelRenderer.ShadowRenderType.On, body.RenderType, "RenderType must not be rewritten" );

		var shadows = ShadowCopiesOf( scene, body );
		Assert.AreEqual( 1, shadows.Count, "One shadow-only copy for the model" );
		Assert.IsFalse( shadows[0].Tags.Has( "viewer" ), "The shadow copy isn't excluded by the viewer's camera" );

		pc.ThirdPerson = true;
		pc.OnPreRenderInternal();

		Assert.IsFalse( pc.GameObject.Tags.Has( "viewer" ), "Leaving first person clears the tag" );
		Assert.IsFalse( effectGo.Tags.Has( "viewer" ) );
		Assert.IsFalse( so.Tags.Has( "viewer" ) );
		Assert.AreEqual( 0, ShadowCopiesOf( scene, body ).Count, "Leaving first person removes the shadow copy" );
	}

	/// <summary>
	/// The controller only removes a viewer tag it added. A game driving its own camera can tag the body itself.
	/// </summary>
	[TestMethod]
	public void GameViewerTagIsLeftAlone()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var (pc, _) = CreateFirstPersonPlayer( scene );
		pc.ThirdPerson = true;
		pc.OnPreRenderInternal();
		Assert.IsFalse( pc.GameObject.Tags.Has( "viewer" ) );

		// Own camera: tagged by the game, never touched.
		pc.UseCameraControls = false;
		pc.GameObject.Tags.Add( "viewer" );
		pc.OnPreRenderInternal();
		Assert.IsTrue( pc.GameObject.Tags.Has( "viewer" ) );

		// Already tagged when entering first person: still tagged after leaving it.
		pc.UseCameraControls = true;
		pc.ThirdPerson = false;
		pc.OnPreRenderInternal();
		pc.ThirdPerson = true;
		pc.OnPreRenderInternal();
		Assert.IsTrue( pc.GameObject.Tags.Has( "viewer" ) );
	}

	[TestMethod]
	public void RemotePlayerDropsViewerTagsFromNetworkRefresh()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		using var peers = new ClientAndHost( Game.TypeLibrary );
		peers.BecomeClient();

		var pc = CreatePlayer( scene, Vector3.Zero );
		var body = new GameObject( pc.GameObject, true, "Body" ).Components.Create<SkinnedModelRenderer>();
		body.Model = Model.Load( FirstPersonHumanModel );
		body.CreateBoneObjects = true;
		body.CreateAttachments = true;
		pc.Renderer = body;

		pc.GameObject.NetworkSpawn( peers.Host );
		Assert.IsTrue( pc.IsProxy );

		var bone = body.GetBoneObject( "hand_R" );
		var attachment = body.GetAttachmentObject( body.Model.Attachments.All[0] );
		GameObject[] owned = [bone, attachment];

		foreach ( var go in owned ) go.Tags.Add( "viewer" );
		var refresh = pc.GameObject.Serialize( new GameObject.SerializeOptions { SingleNetworkObject = true } );
		pc.OnPreRenderInternal();
		foreach ( var go in owned ) Assert.IsFalse( go.Tags.Has( "viewer" ), go.Name );

		pc.GameObject.NetworkRefresh( refresh, true );
		foreach ( var go in owned ) Assert.IsTrue( go.Tags.Has( "viewer", false ), go.Name );
		pc.OnPreRenderInternal();
		foreach ( var go in owned ) Assert.IsFalse( go.Tags.Has( "viewer" ), go.Name );

		body.CreateBoneObjects = false;
		bone.Tags.Add( "viewer" );
		pc.OnPreRenderInternal();
		body.CreateBoneObjects = true;
		Assert.AreSame( bone, body.GetBoneObject( "hand_R" ) );
		pc.OnPreRenderInternal();
		Assert.IsFalse( bone.Tags.Has( "viewer" ), "A bone object picked up after the tag was added" );
	}

	/// <summary>
	/// Game code changing RenderType while the player is in first person is respected: an Off renderer loses its shadow
	/// copy, a ShadowsOnly one keeps it, and the renderer's own flags are never touched.
	/// </summary>
	[TestMethod]
	public void FirstPersonRespectsRenderTypeChanges()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var (pc, body) = CreateFirstPersonPlayer( scene );
		var so = body.SceneObject;

		body.RenderType = ModelRenderer.ShadowRenderType.Off;
		pc.OnPreRenderInternal();

		Assert.AreEqual( ModelRenderer.ShadowRenderType.Off, body.RenderType, "The game's RenderType is kept" );
		Assert.IsFalse( so.Flags.CastShadows );
		Assert.AreEqual( 0, ShadowCopiesOf( scene, body ).Count, "An Off renderer doesn't gain a shadow in first person" );

		body.RenderType = ModelRenderer.ShadowRenderType.ShadowsOnly;
		pc.OnPreRenderInternal();

		Assert.IsTrue( so.Flags.ExcludeGameLayer, "ShadowsOnly is the renderer's own setting" );
		Assert.AreEqual( 1, ShadowCopiesOf( scene, body ).Count, "A ShadowsOnly renderer still casts for the viewer" );

		pc.ThirdPerson = true;
		pc.OnPreRenderInternal();

		Assert.AreEqual( ModelRenderer.ShadowRenderType.ShadowsOnly, body.RenderType );
		Assert.IsTrue( so.Flags.CastShadows );
		Assert.IsTrue( so.Flags.ExcludeGameLayer );
	}

	/// <summary>
	/// Without first person shadows the inherited viewer tag alone hides the body, so it's only hidden from cameras
	/// that exclude "viewer" - other cameras (mirrors, render targets) still see it, and its flags are untouched.
	/// </summary>
	[TestMethod]
	public void FirstPersonWithoutShadowsOnlyHidesFromViewerCamera()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var (pc, body) = CreateFirstPersonPlayer( scene );
		pc.CastShadowsInFirstPerson = false;
		pc.OnPreRenderInternal();

		var so = body.SceneObject;
		Assert.IsTrue( so.Tags.Has( "viewer" ), "Hidden by the viewer tag" );
		Assert.IsFalse( so.Flags.ExcludeGameLayer, "Not hidden from other cameras" );
		Assert.IsTrue( so.Flags.CastShadows, "Flags stay as the renderer set them" );
		Assert.AreEqual( ModelRenderer.ShadowRenderType.On, body.RenderType );
		Assert.AreEqual( 0, ShadowCopiesOf( scene, body ).Count, "No shadow copies without first person shadows" );
	}

	public sealed class GameCameraOffsetMoveMode : Sandbox.Movement.MoveMode
	{
		public int Calls;

		public override int Score( PlayerController controller ) => 1000;

		public override void ModifyCamera( ref CameraView view )
		{
			Calls++;
			view.Position += Vector3.Up * 10;
		}
	}

	/// <summary>
	/// Issue #10273: with the built-in camera feature off, the active move mode still reshapes the game's own
	/// main camera through the real camera pipeline, without the controller writing the base view or the
	/// camera component, and secondary cameras are left untouched.
	/// </summary>
	[TestMethod]
	public void MoveModeModifiesGameCameraWithoutBuiltInCameraControls()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var cameraGo = scene.CreateObject();
		cameraGo.WorldPosition = new Vector3( 1, 2, 3 );
		var camera = cameraGo.Components.Create<CameraComponent>();
		camera.FieldOfView = 70;

		var other = scene.CreateObject().Components.Create<CameraComponent>();
		other.IsMainCamera = false;
		other.FieldOfView = 70;
		scene.UpdateMainCamera();
		Assert.AreSame( camera, scene.Camera );
		Assert.AreNotSame( other, scene.Camera );

		var pc = CreatePlayer( scene, Vector3.Up * 100 );
		pc.UseCameraControls = false;
		var mode = pc.GameObject.Components.Create<GameCameraOffsetMoveMode>();
		mode.Controller = pc; // codegen-free test type: wire the [RequireComponent] by hand
		using ( Time.Scope( 0, 0.02f ) )
			SimulateControllerPhysics( scene, pc, 0.02f );
		Assert.AreSame( mode, pc.Mode );

		mode.Calls = 0;
		scene.GameTick();

		Assert.AreSame( mode, pc.Mode );
		Assert.AreEqual( 1, mode.Calls, "The mode reshapes the main camera once per tick without the camera feature" );
		Assert.AreEqual( new Vector3( 1, 2, 13 ), camera.View.Position );
		Assert.AreEqual( 70f, camera.View.FieldOfView, 0.001f, "The game's own view is otherwise untouched" );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), camera.WorldPosition, "The controller doesn't write the camera component" );
		Assert.AreEqual( 70f, camera.FieldOfView, 0.001f );

		Assert.AreEqual( Vector3.Zero, other.View.Position, "Secondary cameras aren't reshaped" );
		Assert.AreEqual( 70f, other.View.FieldOfView, 0.001f );
	}
}
