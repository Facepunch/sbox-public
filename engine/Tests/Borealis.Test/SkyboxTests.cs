using Borealis;
using Borealis.Features;
using Borealis.Gpu;
using Skybox3D = Borealis.Skybox3D;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// The 3D skybox: its world seen through the main view moved into its space, as native's camera renderer and 3D skybox
/// renderer set it up.
/// </summary>
// Frames go through Borealis's ShadowMapper, whose cache and frame counter are static
[TestClass]
[DoNotParallelize]
public class SkyboxTests
{
	static readonly uint SkyboxTag = new StringToken( "skybox" ).Value;

	/// <summary>
	/// Native's <c>CCameraRenderer::CreateView</c>: the skybox's origin plus the camera's position over the scale, with the
	/// camera's own angles, field of view, planes and camera-local fog snapshot. The template view has no size culling.
	/// </summary>
	[TestMethod]
	public void ViewIsTheCameraInSkyboxSpace()
	{
		var main = new RenderView
		{
			Position = new Vector3( 1600, -320, 160 ),
			Rotation = Rotation.From( 10, 45, 0 ),
			FieldOfView = 70,
			ZNear = 5,
			ZFar = 30000,
			Viewport = new Rect( 0, 0, 1280, 720 ),
			SizeCullThreshold = 0.0025f,
			Fog = new FogSettings { Enabled = true, Weight = 0.5f, BaseHeight = 320, AttenuationDistance = 800 },
		};

		var view = new RenderView();
		RenderSystem.FillSkyboxView( view, main, new Skybox3D( new RenderWorld() ) { Origin = new Vector3( 100, 200, -50 ), Scale = 16 } );

		Assert.AreEqual( new Vector3( 200, 180, -40 ), view.Position );
		Assert.AreEqual( main.Rotation, view.Rotation );
		Assert.AreEqual( 70, view.FieldOfView );
		Assert.AreEqual( 5, view.ZNear, "the planes aren't scaled" );
		Assert.AreEqual( 30000, view.ZFar );
		Assert.AreEqual( main.Viewport, view.Viewport );
		Assert.AreEqual( 0, view.SizeCullThreshold );
		Assert.AreEqual( main.Fog, view.Fog, "Skybox views inherit the fog snapshot; coordinate conversion happens when binding attributes" );

		var sky = new Skybox3D( new RenderWorld() ) { Scale = 16, Fog = new FogSettings { Mode = Borealis.FogMode.Distance, StartDistance = -160, EndDistance = 1600 } };
		RenderSystem.FillSkyboxView( view, main, sky );
		Assert.AreEqual( sky.Fog, view.Fog, "Independent skybox fog replaces the inherited snapshot" );
		var cameraFog = new FogSettings { Mode = Borealis.FogMode.Distance, StartDistance = 90, EndDistance = 180 };
		main.SkyboxFog = cameraFog;
		main.CubemapFog = new CubemapFogSettings { Tint = Color.Red };
		RenderSystem.FillSkyboxView( view, main, sky );
		Assert.AreEqual( cameraFog, view.Fog, "The camera's skybox fog takes precedence over the shared skybox" );
		Assert.AreSame( main.CubemapFog, view.CubemapFog, "The skybox inherits the camera's cubemap fog" );
		main.SkyboxFog = null;
		main.CubemapFog = null;
		sky.Fog = null;
		RenderSystem.FillSkyboxView( view, main, sky );
		Assert.AreEqual( main.Fog, view.Fog, "Removing the override restores main-view fog" );
		Assert.IsNull( view.CubemapFog );

		main.Fog = null;
		RenderSystem.FillSkyboxView( view, main, new Skybox3D( new RenderWorld() ) { Scale = 16 } );
		Assert.IsNull( view.Fog, "Reused child views clear the previous camera's fog" );
	}

	/// <summary>
	/// A turned skybox (Hammer's sky_reference angles, <c>Compute3DSkyboxFrustum</c>): the skybox view is the main view
	/// turned by the skybox's inverse rotation about the main world's origin, then scaled and moved to its origin.
	/// </summary>
	[TestMethod]
	public void TurnedSkyboxTurnsTheView()
	{
		var main = new RenderView { Position = new Vector3( 1600, 0, 160 ), Rotation = Rotation.From( 0, 30, 0 ) };
		var view = new RenderView();
		RenderSystem.FillSkyboxView( view, main, new Skybox3D( new RenderWorld() ) { Origin = new Vector3( 100, 200, -50 ), Scale = 16, Rotation = Rotation.From( 0, 90, 0 ) } );

		Assert.IsTrue( view.Position.AlmostEqual( new Vector3( 100, 100, -40 ), 0.01f ), $"{view.Position}" );
		Assert.IsTrue( view.Rotation.Forward.AlmostEqual( Rotation.From( 0, -60, 0 ).Forward, 0.0001f ), $"{view.Rotation.Angles()}" );
	}

	/// <summary>
	/// The skybox world is culled through the skybox view - what's in front of the skybox camera, not the main one - and
	/// isn't size culled: a far, small object the main view would drop still draws.
	/// </summary>
	[TestMethod]
	public void WorldIsCollectedThroughTheSkyboxView()
	{
		var mesh = TestMesh( false );
		var sky = new RenderWorld();
		sky.Add( new MeshObject( mesh, new Transform( new Vector3( 5010, 0, 0 ) ) ) );
		sky.Add( new MeshObject( mesh, new Transform( new Vector3( 4990, 0, 0 ) ) ) );
		sky.Add( new MeshObject( mesh, new Transform( new Vector3( 5900, 0, 0 ) ) ) );

		var world = new RenderWorld { Skybox3D = new Skybox3D( sky ) { Origin = new Vector3( 5000, 0, 0 ), Scale = 16 } };
		var view = LookingDownX();

		using var system = new RenderSystem();
		CollectAndPrepare( system, world, view );

		Assert.IsNotNull( system.SkyboxStats );
		var skybox = system.SkyboxSystem;
		var visible = skybox.MainPass.Visible( skybox.GetFeature<MeshRenderFeature>() );
		CollectionAssert.AreEquivalent( new[] { 0, 2 }, visible.ToArray(), "in front of the skybox camera, the far one included; not the one behind it" );

		// The same far box in the main world is size culled
		var near = new RenderWorld();
		near.Add( new MeshObject( mesh, new Transform( new Vector3( 900, 0, 0 ) ) ) );
		using var main = new RenderSystem();
		CollectAndPrepare( main, near, view );
		Assert.AreEqual( 0, main.MainPass.Visible( main.GetFeature<MeshRenderFeature>() ).Count, "the main view size culls it" );
	}

	/// <summary>
	/// A view clipped at a plane (a planar refraction's oblique projection, <see cref="RenderView.ClipPlane"/>) clips its skybox
	/// at the same plane taken into skybox space: what's on the near side isn't drawn, as the world's isn't. Without the plane,
	/// the skybox keeps native's template frustum and draws both.
	/// </summary>
	[TestMethod]
	public void ClippedViewClipsItsSkybox()
	{
		var mesh = TestMesh( false );
		var sky = new RenderWorld();
		sky.Add( new MeshObject( mesh, new Transform( new Vector3( 5100, 0, -20 ) ) ) );
		sky.Add( new MeshObject( mesh, new Transform( new Vector3( 5100, 0, 20 ) ) ) );
		var world = new RenderWorld { Skybox3D = new Skybox3D( sky ) { Origin = new Vector3( 5000, 0, 0 ), Scale = 16 } };

		using var system = new RenderSystem();
		CollectAndPrepare( system, world, ClippedBelow( -10, clipPlane: false ) );
		var skybox = system.SkyboxSystem;
		CollectionAssert.AreEquivalent( new[] { 0, 1 }, skybox.MainPass.Visible( skybox.GetFeature<MeshRenderFeature>() ).ToArray(), "unclipped skybox" );

		CollectAndPrepare( system, world, ClippedBelow( -10, clipPlane: true ) );
		Assert.IsNotNull( system.SkyboxStats );
		CollectionAssert.AreEquivalent( new[] { 0 }, skybox.MainPass.Visible( skybox.GetFeature<MeshRenderFeature>() ).ToArray(), "only what's below the plane" );
	}

	/// <summary>
	/// <see cref="LookingDownX"/> with <c>CommandList.DrawRefraction</c>'s oblique projection, keeping what's below
	/// <paramref name="height"/>, and the plane itself when <paramref name="clipPlane"/>.
	/// </summary>
	static RenderView ClippedBelow( float height, bool clipPlane )
	{
		var view = LookingDownX();
		var plane = new Plane( new Vector3( 0, 0, height ), Vector3.Down );
		var projection = Matrix.CreateProjection( view.ZNear, view.ZFar, view.FieldOfView, 1 );
		view.Projection = Matrix.CreateObliqueProjection( new Transform( view.Position, view.Rotation ), plane, projection );
		view.ClipPlane = clipPlane ? plane : null;
		view.Update();
		return view;
	}

	/// <summary>
	/// The skybox's frame records with the main one: its layers are planned in the 3D skybox layer's place, after the main
	/// frame's opaque layer and before its translucency, and the skybox layer records nothing itself.
	/// </summary>
	[TestMethod]
	public void SkyboxLayersRecordInItsLayersPlace()
	{
		var sky = new RenderWorld();
		sky.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 10, 0, 0 ) ) ) );
		var world = new RenderWorld { Skybox3D = new Skybox3D( sky ) };
		world.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 20, 0, 0 ) ) ) );

		using var system = new RenderSystem();
		CollectAndPrepare( system, world, LookingDownX() );
		var main = system.Frame;
		var skybox = main.Skybox;
		Assert.AreSame( system.SkyboxSystem.Frame, skybox );

		using var recorder = new FrameRecorder();
		recorder.Plan( main, parallel: false );
		var planned = recorder.Planned;
		int IndexOf( RenderFrame frame, System.Type type ) => System.Array.FindIndex( planned, p => p.Frame == frame && p.Layer.GetType() == type );

		var mainOpaque = IndexOf( main, typeof( OpaqueLayer ) );
		var skyOpaque = IndexOf( skybox, typeof( OpaqueLayer ) );
		var skyTranslucent = IndexOf( skybox, typeof( TranslucentLayer ) );
		var mainTranslucent = IndexOf( main, typeof( TranslucentLayer ) );
		Assert.IsTrue( mainOpaque >= 0 && skyOpaque > mainOpaque, "the skybox after the main frame's opaque" );
		Assert.IsTrue( skyTranslucent > skyOpaque && mainTranslucent > skyTranslucent, "and before its translucency" );
		Assert.IsFalse( planned.Any( p => p.Layer is Skybox3DLayer ), "the skybox layer only puts the skybox's in its place" );
	}

	sealed class CallbackLayer( System.Action record ) : RenderLayer( "Test callback" )
	{
		public override void Record( RenderFrame frame, GpuContext context, ref RenderStats stats ) => record();
	}

	/// <summary>
	/// The skybox's world counts as rendering from the frame's collect until its recording is done, as the frame's own world
	/// does, so a host waits to change its objects meanwhile (a draw's callback removing one): while the frame records, while
	/// it waits to be finished, and not after, nor after a frame that failed.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void SkyboxWorldIsRenderingUntilItsFrameIsRecorded( bool deferred )
	{
		var sky = new RenderWorld();
		sky.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 10, 0, 0 ) ) ) );
		var world = new RenderWorld { Skybox3D = new Skybox3D( sky ) };
		world.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 20, 0, 0 ) ) ) );

		using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
		using var system = new RenderSystem { Shadows = false, FinishesWhenAsked = deferred };
		bool? seen = null;
		system.Layers = [new CallbackLayer( () => seen = sky.InRender )];

		RenderHost.Current.NextFrame();
		system.Render( world, LookingDownX(), target );
		if ( deferred )
		{
			Assert.IsTrue( system.IsUnfinished );
			Assert.IsTrue( sky.InRender, "while its frame waits to be finished" );
			system.FinishLeft();
		}

		Assert.AreEqual( true, seen, "a draw's callback sees the skybox's world rendering" );
		Assert.IsFalse( sky.InRender, "released once the frame is recorded" );
		Assert.AreEqual( 0, sky.Rendering );

		system.Layers = [new CallbackLayer( () => throw new System.InvalidOperationException( "test" ) )];
		system.FinishesWhenAsked = false;
		RenderHost.Current.NextFrame();
		Assert.ThrowsException<System.InvalidOperationException>( () => system.Render( world, LookingDownX(), target ) );
		Assert.AreEqual( 0, sky.Rendering, "released by a frame that failed" );
		Assert.AreEqual( 0, world.Rendering );
	}

	/// <summary>
	/// Native's gate on the <c>skybox</c> tag: a view with render tags needs it, and one that excludes it draws no
	/// skybox. Nor does one with the skybox off, or a scale of zero.
	/// </summary>
	[TestMethod]
	public void SkyboxFollowsTheViewsTags()
	{
		var sky = new RenderWorld();
		sky.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 10, 0, 0 ) ) ) );
		var world = new RenderWorld { Skybox3D = new Skybox3D( sky ) };
		var view = LookingDownX();
		using var system = new RenderSystem();

		bool Draws()
		{
			CollectAndPrepare( system, world, view );
			return system.SkyboxStats is not null;
		}

		Assert.IsTrue( Draws(), "no tags" );

		view.RenderTags = [new StringToken( "prop" ).Value];
		Assert.IsFalse( Draws(), "render tags without skybox" );

		view.RenderTags = [SkyboxTag];
		Assert.IsTrue( Draws(), "render tags with skybox" );

		view.RenderTags = [];
		view.ExcludeTags = [SkyboxTag];
		Assert.IsFalse( Draws(), "skybox excluded" );

		view.ExcludeTags = [];
		system.Draw3DSkybox = false;
		Assert.IsFalse( Draws(), "switched off" );

		system.Draw3DSkybox = true;
		world.Skybox3D.Scale = 0;
		Assert.IsFalse( Draws(), "no scale" );
	}

	/// <summary>
	/// The main world's gradient fog in the skybox's space (<c>Add3DSkyboxLayers</c>): distances and heights over the
	/// scale, then heights moved up by the skybox's origin.
	/// </summary>
	[TestMethod]
	public void GradientFogIsInSkyboxSpace()
	{
		var vr = new ViewEnvironment.ViewConstantsVRData();
		ViewEnvironment.SetupGradientFog( ref vr, new GradientFogSettings
		{
			Enabled = true,
			StartDistance = 160,
			EndDistance = 1760,
			StartHeight = 0,
			EndHeight = 320,
			MaximumOpacity = 1,
			Color = Color.White,
		}, scale: 16, offsetZ: 100 );

		// Start 10, end 110, heights 100 to 120
		Assert.AreEqual( new Vector4( -0.1f, 6, 0.01f, -0.05f ), vr.GradientFogBiasAndScale );
		Assert.AreEqual( new Vector4( 100, 120, 0, 0 ), vr.GradientFogCullingParams );
	}
}
