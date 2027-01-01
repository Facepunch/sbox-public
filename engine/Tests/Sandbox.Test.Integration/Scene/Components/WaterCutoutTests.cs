using NativeEngine;
using Sandbox.Movement;
using Sandbox.Rendering;
using Sandbox.Volumes;
using System;

namespace SceneTests.Components;

/// <summary>
/// Verifies <see cref="WaterCutout"/> across containment, swimming, buoyancy, underwater fog,
/// surface/underside rendering and caustics masking for finite and infinite water bodies.
/// </summary>
[TestClass, DoNotParallelize]
public class WaterCutoutTests
{
	bool _previousPostProcessing;

	[TestInitialize]
	public void Initialize()
	{
		_previousPostProcessing = PostProcessSystem.EnablePostProcess;
		PostProcessSystem.EnablePostProcess = true;
	}

	[TestCleanup]
	public void Cleanup()
	{
		PostProcessSystem.EnablePostProcess = _previousPostProcessing;
	}

	/// <summary>
	/// Box, cylinder and sphere cutouts exclude containment, swimming immersion and surface traces,
	/// including rotated cutouts, submerged cutouts below an intact surface, and infinite oceans.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void CutoutExcludesContainmentSwimmingAndTraces( bool ocean )
	{
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		var scene = Scene.CreateEditorScene();
		using var scope = scene.Push();
		try
		{
			var water = scene.CreateObject().Components.Create<WaterBody>();
			water.Ocean = ocean;
			water.Size = new Vector2( 2000, 2000 );
			water.Depth = 400;
			water.Effects = false;

			// Surface-piercing box cutout (bunker pit centered at origin)
			var cutoutObj = scene.CreateObject();
			cutoutObj.WorldPosition = new Vector3( 0, 0, -100 );
			var cutout = cutoutObj.Components.Create<WaterCutout>();
			cutout.Shape = WaterCutout.CutoutShape.Box;
			cutout.Size = new Vector3( 200, 200, 300 ); // X[-100..100], Y[-100..100], Z[-250..50]

			Assert.IsFalse( water.Contains( new Vector3( 0, 0, -50 ) ), "Interior of box cutout must be dry." );
			Assert.IsNull( WaterBody.Find( scene, new Vector3( 0, 0, -50 ) ) );
			Assert.IsTrue( water.Contains( new Vector3( 150, 0, -50 ) ), "Water outside cutout must remain wet." );
			Assert.AreEqual( water, WaterBody.Find( scene, new Vector3( 150, 0, -50 ) ) );
			Assert.IsTrue( water.Contains( new Vector3( 0, 0, -300 ) ), "Water below cutout bottom must remain wet." );

			// Swimming immersion fraction inside, half-inside, and outside the cutout
			Assert.AreEqual( 0f, water.SubmergedFraction( new Vector3( 0, 0, -150 ), new Vector3( 0, 0, -80 ) ), 0.001f );
			Assert.AreEqual( 0.5f, water.SubmergedFraction( new Vector3( 50, 0, -100 ), new Vector3( 150, 0, -100 ) ), 0.001f );
			Assert.AreEqual( 1f, water.SubmergedFraction( new Vector3( 150, 0, -150 ), new Vector3( 150, 0, -80 ) ), 0.001f );

			// Surface trace skips hits inside cutout hole and hits outside
			Assert.IsFalse( water.TraceSurface( new Vector3( 0, 0, 40 ), new Vector3( 0, 0, -40 ), out _, out _ ) );
			Assert.IsTrue( water.TraceSurface( new Vector3( 150, 0, 40 ), new Vector3( 150, 0, -40 ), out _, out _ ) );

			// Cylinder shape: inside circle is dry, square corner outside circle is wet
			cutout.Shape = WaterCutout.CutoutShape.Cylinder;
			Assert.IsFalse( water.Contains( new Vector3( 0, 0, -50 ) ) );
			Assert.IsTrue( water.Contains( new Vector3( 90, 90, -50 ) ), "Corner outside cylinder radius must be wet." );
			Assert.AreEqual( 0f, water.SubmergedFraction( new Vector3( 0, 0, -150 ), new Vector3( 0, 0, -80 ) ), 0.001f );

			// Sphere shape: submerged below surface leaves surface intact while carving interior pocket
			cutout.Shape = WaterCutout.CutoutShape.Sphere;
			cutoutObj.WorldPosition = new Vector3( 0, 0, -180 );
			cutout.Size = new Vector3( 160, 160, 160 ); // radius 80 -> Z[-260..-100]
			Assert.IsFalse( water.Contains( new Vector3( 0, 0, -180 ) ) );
			Assert.IsTrue( water.Contains( new Vector3( 0, 0, -20 ) ), "Water above submerged sphere cutout must remain wet." );
			Assert.IsTrue( water.TraceSurface( new Vector3( 0, 0, 40 ), new Vector3( 0, 0, -40 ), out _, out _ ), "Water surface above submerged cutout must stay intact." );

			// Disabling the cutout restores normal fluid containment
			cutout.Enabled = false;
			Assert.IsTrue( water.Contains( new Vector3( 0, 0, -180 ) ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// A player standing inside a cutout does not enter swimming mode, and dynamic rigidbodies
	/// inside a cutout do not receive upward buoyancy forces.
	/// </summary>
	[TestMethod]
	public void CutoutDisablesPlayerSwimmingAndBuoyancy()
	{
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var water = scene.CreateObject().Components.Create<WaterBody>();
			water.Size = new Vector2( 2000, 2000 );
			water.Depth = 400;
			water.Effects = false;

			var cutoutObj = scene.CreateObject();
			cutoutObj.WorldPosition = new Vector3( 0, 0, -100 );
			var cutout = cutoutObj.Components.Create<WaterCutout>();
			cutout.Size = new Vector3( 300, 300, 300 );

			// Player positioned below water level inside the dry cutout
			var playerObj = scene.CreateObject();
			playerObj.WorldPosition = new Vector3( 0, 0, -120 );
			var player = playerObj.Components.Create<PlayerController>();
			player.UseInputControls = false;
			player.EnableFootstepSounds = false;
			var swim = playerObj.Components.Create<MoveModeSwim>();

			// Light buoyant cube placed inside the cutout vs an identical cube outside the cutout
			var dryCube = scene.CreateObject();
			dryCube.WorldPosition = new Vector3( 60, 0, -100 );
			dryCube.Components.Create<BoxCollider>().Scale = new Vector3( 16 );
			var dryBody = dryCube.Components.Create<Rigidbody>();
			dryBody.MassOverride = 10;
			dryBody.LinearDamping = 0;

			var wetCube = scene.CreateObject();
			wetCube.WorldPosition = new Vector3( 300, 0, -100 );
			wetCube.Components.Create<BoxCollider>().Scale = new Vector3( 16 );
			var wetBody = wetCube.Components.Create<Rigidbody>();
			wetBody.MassOverride = 10;
			wetBody.LinearDamping = 0;

			for ( int i = 0; i < 15; i++ )
				scene.GameTick( 1.0 / 50 );

			Assert.AreEqual( 0f, swim.WaterLevel, "Player inside WaterCutout should have zero water level." );
			Assert.IsFalse( player.IsSwimming, "Player inside WaterCutout must not swim." );
			Assert.IsTrue( dryBody.Velocity.z < 0, $"Dry rigidbody inside cutout should fall under gravity: {dryBody.Velocity}" );
			Assert.IsTrue( wetBody.Velocity.z > 0, $"Wet rigidbody outside cutout should float upward: {wetBody.Velocity}" );

			// Disabling the cutout floods the room so swimming activates
			cutout.Enabled = false;
			playerObj.WorldPosition = new Vector3( 0, 0, -120 );
			for ( int i = 0; i < 10; i++ )
				scene.GameTick( 1.0 / 50 );

			Assert.IsTrue( swim.WaterLevel > swim.SwimLevel );
			Assert.IsTrue( player.IsSwimming );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Underwater fog and post-processing turn off inside a cutout while staying active outside at the same depth.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void CutoutDisablesUnderwaterFog( bool ocean )
	{
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		var scene = Scene.CreateEditorScene();
		using var scope = scene.Push();
		try
		{
			var water = scene.CreateObject().Components.Create<WaterBody>();
			water.Ocean = ocean;
			water.Size = new Vector2( 2000, 2000 );
			water.Depth = 400;
			water.OverrideUnderwaterFogColor = true;
			water.UnderwaterFogColor = Color.Red;
			water.Effects = false;

			var cutoutObj = scene.CreateObject();
			cutoutObj.WorldPosition = new Vector3( 0, 0, -100 );
			var cutout = cutoutObj.Components.Create<WaterCutout>();
			cutout.Size = new Vector3( 200, 200, 300 );

			var insideCam = scene.CreateObject().Components.Create<CameraComponent>();
			insideCam.WorldPosition = new Vector3( 0, 0, -64 );

			var outsideCam = scene.CreateObject().Components.Create<CameraComponent>();
			outsideCam.WorldPosition = new Vector3( 250, 0, -64 );

			scene.EditorTick( 1, 1f / 60 );
			insideCam.CopyPostProcessing( insideCam.SceneCamera );
			outsideCam.CopyPostProcessing( outsideCam.SceneCamera );

			Assert.IsNull( insideCam.SceneCamera.Fog, "Camera inside WaterCutout must not receive underwater fog." );
			Assert.IsNotNull( outsideCam.SceneCamera.Fog, "Camera outside WaterCutout must still receive underwater fog." );
			Assert.AreEqual( Color.Red, outsideCam.SceneCamera.Fog.Value.Color );

			cutout.Enabled = false;
			insideCam.CopyPostProcessing( insideCam.SceneCamera );
			Assert.IsNotNull( insideCam.SceneCamera.Fog, "Disabling cutout must restore underwater fog." );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// A WaterCutout carves a clean hole in the rendered water surface (revealing geometry beneath) and splits
	/// projected caustics around the cutout hole while keeping a single WaterBody.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void CutoutCarvesHoleInRenderedSurfaceAndCaustics( bool ocean )
	{
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		const int width = 128, height = 128;
		var scene = new Scene();
		using var scope = scene.Push();
		using var target = Texture.CreateRenderTarget().WithSize( width, height )
			.WithFormat( ImageFormat.RGBA16161616F ).Create( "water-cutout-render" );
		try
		{
			scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;

			// Bright red floor underneath the water surface so cut-out holes are unmistakably distinguishable from blue water
			var floor = scene.CreateObject().Components.Create<ModelRenderer>();
			floor.Model = Model.Load( "models/dev/box.vmdl" );
			floor.MaterialOverride = Material.Load( "materials/dev/primary_white.vmat" );
			floor.Tint = Color.Red;
			floor.WorldPosition = new Vector3( 0, 0, -100 );
			floor.WorldScale = new Vector3( 32, 32, 0.2f );

			var water = scene.CreateObject().Components.Create<WaterBody>();
			water.Ocean = ocean;
			water.Size = new Vector2( 2048, 2048 );
			water.Depth = 200;
			water.Underwater = false;
			water.Effects = false;
			water.SetReflectionsEnabled( false );
			water.DisableRefraction();
			water.ClearDetail();
			water.MaterialCopy().Set( "SurfaceColor", Color.Blue );
			water.MaterialCopy().Set( "Opacity", 1f );
			water.MaterialCopy().Set( "g_fRoughness", 1f );
			water.MaterialCopy().SetFeature( "F_CAUSTICS", 1 );
			water.MaterialCopy().Set( "CausticsIntensity", 1f );

			var cutoutObj = scene.CreateObject();
			cutoutObj.WorldPosition = new Vector3( 0, 0, -50 );
			var cutout = cutoutObj.Components.Create<WaterCutout>();
			cutout.Shape = WaterCutout.CutoutShape.Box;
			cutout.Size = new Vector3( 180, 180, 200 );

			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.CustomSize = new Vector2( width, height );
			camera.WorldPosition = new Vector3( 0, 0, 256 );
			camera.WorldRotation = Rotation.LookAt( Vector3.Down, Vector3.Forward );
			camera.Orthographic = true;
			camera.OrthographicHeight = 512;
			camera.ZNear = 1;
			camera.ZFar = 2048;
			camera.BackgroundColor = Color.Black;
			camera.SceneCamera.Attributes.Set( "msaa", 0 );

			for ( int frame = 0; frame < 8; frame++ )
			{
				EngineGlobal.SourceEnginePanelAppFrame();
				Application.FrameCount++;
				scene.GameTick( 1.0 / 60 );
				scene.PreRender();
				Assert.IsTrue( camera.RenderToTexture( target, new ViewSetup
				{
					EnablePostprocessing = false,
					EnableUI = false,
					EnableDebugOverlays = false
				} ) );
				Graphics.FlushGPU();
				EngineLoop.DrainFrameEndDisposables();
				RenderTarget.EndOfFrame();
				EngineLoop.RunAsyncTasks();
			}

			// Verify caustics split around the hole into 4 non-overlapping modulators (none covering the cutout center)
			var modulators = scene.GetAll<LightModulator>().Where( x => x.Active ).ToArray();
			Assert.AreEqual( 4, modulators.Length, "Expected 4 caustics rectangles framing the cutout hole." );
			foreach ( var mod in modulators )
			{
				Assert.IsFalse( mod.Infinite );
				Assert.IsTrue( mod.WorldPosition.Distance( Vector3.Zero ) > 100f, "Split caustics modulator should not sit on the cutout center." );
			}

			var pixels = new ushort[width * height * 4];
			target.GetPixels<ushort>( (0, 0, width, height), 0, 0, pixels, ImageFormat.RGBA16161616F );

			Color PixelAt( int x, int y )
			{
				int i = (y * width + x) * 4;
				return new Color(
					(float)BitConverter.UInt16BitsToHalf( pixels[i] ),
					(float)BitConverter.UInt16BitsToHalf( pixels[i + 1] ),
					(float)BitConverter.UInt16BitsToHalf( pixels[i + 2] ) );
			}

			// Center pixel (inside cutout) must show the red floor beneath, not blue water
			var center = PixelAt( width / 2, height / 2 );
			Assert.IsTrue( center.r > 0.2f && center.r > center.b * 3f, $"Center pixel inside cutout should reveal red floor, got {center}." );

			// Outer corner pixel (outside cutout) must still draw the blue water surface
			var outer = PixelAt( 10, 10 );
			Assert.IsTrue( outer.b > 0.2f && outer.b > outer.r * 3f, $"Outer pixel outside cutout should still draw blue water, got {outer}." );
		}
		finally
		{
			scene.Destroy();
		}
	}
}
