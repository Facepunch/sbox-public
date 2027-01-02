using NativeEngine;
using Sandbox.Rendering;
using System;
using System.IO;

namespace SceneTests.Components;

/// <summary>
/// Exercises the real water vertex/pixel programs and HDR readback rather than checking bound attributes.
/// </summary>
[TestClass]
public class WaterRenderingTests
{
	/// <summary>
	/// Waves visibly change the rendered surface from either side, remain finite in HDR,
	/// and stop moving when their speed is zero and normal-texture animation is absent.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void FrozenWavesRenderFromBothSides( bool below )
	{
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		const int width = 128, height = 96;
		var scene = new Scene();
		using var scope = scene.Push();
		using var target = Texture.CreateRenderTarget().WithSize( width, height )
			.WithFormat( ImageFormat.RGBA16161616F ).Create( "water-wave-regression" );
		try
		{
			var water = scene.CreateObject().Components.Create<WaterBody>();
			water.Size = new Vector2( 768, 768 );
			water.Underwater = false;
			water.SetCaustics( false );
			water.Effects = false;
			water.SetReflectionsEnabled( false );
			water.DisableRefraction();
			water.ClearDetail();
			water.MaterialCopy().Set( "SurfaceColor", new Color( 0.03f, 0.25f, 0.5f ) );
			water.MaterialCopy().Set( "Opacity", (float)(1) );
			water.MaterialCopy().Set( "g_fRoughness", 0.1f );
			water.Waves = true;
			water.WaveHeight = 48;
			water.WaveLength = 256;
			water.WaveWidth = 192;
			water.WaveSteepness = 0.7f;
			water.WaveSpeed = 0;
			water.Waves = false;
			var material = Material.FromShader( "shaders/water.shader" );
			// water has no .shader (its module is the whole shader): the material keeps the shader's name
			StringAssert.StartsWith( material.ShaderName.Replace( '\\', '/' ), "shaders/water.shader", "Water shader was replaced by a fallback." );

			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.CustomSize = new Vector2( width, height );
			camera.WorldPosition = new Vector3( 0, 0, below ? -256 : 256 );
			camera.WorldRotation = Rotation.LookAt( below ? Vector3.Up : Vector3.Down, Vector3.Forward );
			camera.Orthographic = true;
			camera.OrthographicHeight = 384;
			camera.ZNear = 1;
			camera.ZFar = 2048;
			camera.BackgroundColor = Color.Black;
			camera.SceneCamera.Attributes.Set( "msaa", 0 );
			scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White * 0.25f;
			foreach ( float z in new[] { -280f, 280f } )
			{
				var light = scene.CreateObject().Components.Create<PointLight>();
				light.WorldPosition = new Vector3( -150, 80, z );
				light.Radius = 1000;
				light.LightColor = Color.White * 3;
				light.Shadows = false;
			}

			RenderFrames( 20 );
			var flat = ReadPixels();
			AssertVisibleFinite( flat );
			water.Waves = true;
			RenderFrames( 8 );
			var waves = ReadPixels();
			AssertVisibleFinite( waves );
			Assert.IsTrue( Difference( flat, waves ) > 0.0005f, "Enabling waves did not visibly change the rendered water." );
			RenderFrames( 4 );
			var stopped = ReadPixels();
			AssertVisibleFinite( stopped );
			Assert.IsTrue( Difference( waves, stopped ) < 0.002f, "Zero-speed waves continued to animate." );

			void RenderFrames( int count )
			{
				for ( int frame = 0; frame < count; frame++ )
				{
					EngineGlobal.SourceEnginePanelAppFrame();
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
			}

			float[] ReadPixels()
			{
				var data = new ushort[width * height * 4];
				target.GetPixels<ushort>( (0, 0, width, height), 0, 0, data, ImageFormat.RGBA16161616F );
				var result = new float[data.Length];
				for ( int i = 0; i < result.Length; i++ )
					result[i] = (float)BitConverter.UInt16BitsToHalf( data[i] );
				return result;
			}
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Looking across steep waves, the clipmap's levels meet without cracks: every pixel of water between
	/// the camera and the far distance is drawn, for an ocean and inside a large pool's walls.
	/// The camera sits off every level's snapping grid so the levels' centres differ.
	/// </summary>
	[TestMethod, DoNotParallelize]
	[DataRow( true )]
	[DataRow( false )]
	public void ClipmapLevelsMeetWithoutCracks( bool ocean )
	{
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		const int width = 512, height = 256;
		int previous = WaterBody.Detail;
		var scene = new Scene();
		using var scope = scene.Push();
		using var target = Texture.CreateRenderTarget().WithSize( width, height )
			.WithFormat( ImageFormat.RGBA16161616F ).Create( "water-clipmap-cracks" );
		try
		{
			WaterBody.Detail = 2;
			var water = scene.CreateObject().Components.Create<WaterBody>();
			water.Ocean = ocean;
			water.Size = new Vector2( 4096 );
			water.SetCaustics( false );
			water.Underwater = false;
			water.Effects = false;
			water.SetReflectionsEnabled( false );
			water.DisableRefraction();
			water.ClearDetail();
			water.MaterialCopy().Set( "SurfaceColor", Color.White );
			water.MaterialCopy().Set( "UndersideColor", Color.White );
			water.MaterialCopy().Set( "Opacity", (float)(1) );
			water.MaterialCopy().Set( "g_fRoughness", 1 );
			water.Waves = true;
			water.WaveHeight = 40;
			water.WaveLength = 384;
			water.WaveWidth = 256;
			water.WaveSteepness = 0.8f;
			water.WaveSpeed = 0;

			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.CustomSize = new Vector2( width, height );
			camera.WorldPosition = new Vector3( 37.3f, -91.7f, 72 );
			camera.WorldRotation = Rotation.LookAt( new Vector3( 1, 0.2f, -0.36f ) );
			camera.FieldOfView = 90;
			camera.ZNear = 1;
			camera.ZFar = 20000;
			camera.BackgroundColor = Color.Black;
			camera.SceneCamera.Attributes.Set( "msaa", 0 );
			scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;

			RenderFrames( 20 );
			var surface = water.GetComponentsInChildren<ModelRenderer>().Single();
			Assert.IsTrue( surface.Attributes.GetInt( "ClipmapLevels" ) >= 4, "The view must span several clipmap levels." );

			// Check below the furthest water: the ocean's far distance, or a point well inside the pool's far wall.
			var flat = new Vector3( 1, 0.2f, 0 ).Normal;
			var far = camera.WorldPosition.WithZ( 0 ) + flat * (ocean ? 18000 : 1500);
			int top = (int)MathF.Ceiling( camera.PointToScreenNormal( far ).y * height ) + 4;
			Assert.IsTrue( top > 0 && top < height - 32, $"The fixture must see water across most of the view, from row {top}." );

			var data = new ushort[width * height * 4];
			target.GetPixels<ushort>( (0, 0, width, height), 0, 0, data, ImageFormat.RGBA16161616F );
			int holes = 0;
			for ( int y = top; y < height; y++ )
			{
				for ( int x = 0; x < width; x++ )
				{
					int i = (y * width + x) * 4;
					float brightest = MathF.Max( (float)BitConverter.UInt16BitsToHalf( data[i] ),
						MathF.Max( (float)BitConverter.UInt16BitsToHalf( data[i + 1] ), (float)BitConverter.UInt16BitsToHalf( data[i + 2] ) ) );
					if ( !(brightest > 0.0001f) )
						holes++;
				}
			}
			Assert.AreEqual( 0, holes, $"Background showed through {holes} water pixels below row {top}." );

			void RenderFrames( int count )
			{
				for ( int frame = 0; frame < count; frame++ )
				{
					EngineGlobal.SourceEnginePanelAppFrame();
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
			}
		}
		finally
		{
			WaterBody.Detail = previous;
			scene.Destroy();
		}
	}

	/// <summary>
	/// A surface whose mesh has room for more levels than the camera needs (it was nearer before) draws as one made for the
	/// levels it needs: the shader collapses the spare levels.
	/// </summary>
	[TestMethod, DoNotParallelize]
	[DataRow( true )]
	[DataRow( false )]
	public void SpareClipmapLevelsDrawNothing( bool ocean )
	{
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		const int width = 256, height = 128;
		int previous = WaterBody.Detail;
		var scene = new Scene();
		using var scope = scene.Push();
		using var target = Texture.CreateRenderTarget().WithSize( width, height )
			.WithFormat( ImageFormat.RGBA16161616F ).Create( "water-spare-levels" );
		try
		{
			WaterBody.Detail = 2;
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.CustomSize = new Vector2( width, height );
			camera.WorldRotation = Rotation.LookAt( new Vector3( 1, 0.2f, -0.6f ) );
			camera.FieldOfView = 90;
			camera.ZNear = 1;
			camera.ZFar = 20000;
			camera.BackgroundColor = Color.Black;
			camera.SceneCamera.Attributes.Set( "msaa", 0 );
			scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;
			var near = new Vector3( 37.3f, -91.7f, 50 );
			var far = new Vector3( 37.3f, -91.7f, 1500 );

			WaterBody Make()
			{
				var water = scene.CreateObject().Components.Create<WaterBody>();
				water.Ocean = ocean;
				water.Size = new Vector2( 4096 );
				water.SetCaustics( false );
				water.Underwater = false;
				water.Effects = false;
				water.SetReflectionsEnabled( false );
				water.DisableRefraction();
				water.ClearDetail();
				water.MaterialCopy().Set( "SurfaceColor", Color.White );
				water.MaterialCopy().Set( "Opacity", (float)(1) );
				water.MaterialCopy().Set( "g_fRoughness", 1 );
				water.Waves = true;
				water.WaveHeight = 40;
				water.WaveLength = 384;
				water.WaveWidth = 256;
				water.WaveSteepness = 0.8f;
				water.WaveSpeed = 0;
				return water;
			}

			int Levels( WaterBody water ) => water.GetComponentsInChildren<ModelRenderer>().Single().Attributes.GetInt( "ClipmapLevels" );

			// Made for the far camera
			camera.WorldPosition = far;
			var fresh = Make();
			RenderFrames( 4 );
			var expected = ReadPixels();
			int farLevels = Levels( fresh );
			fresh.GameObject.Destroy();

			// Made for the near camera, then seen from far
			camera.WorldPosition = near;
			var grown = Make();
			RenderFrames( 4 );
			Assert.IsTrue( Levels( grown ) > farLevels, "The near camera must need more levels than the far one." );
			camera.WorldPosition = far;
			RenderFrames( 4 );
			Assert.AreEqual( farLevels, Levels( grown ) );
			var drawn = ReadPixels();
			AssertVisible( expected );
			float difference = Difference( expected, drawn );
			Assert.IsTrue( difference < 0.0005f, $"The spare levels changed the picture by {difference}." );

			void RenderFrames( int count )
			{
				for ( int frame = 0; frame < count; frame++ )
				{
					EngineGlobal.SourceEnginePanelAppFrame();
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
			}

			float[] ReadPixels()
			{
				var data = new ushort[width * height * 4];
				target.GetPixels<ushort>( (0, 0, width, height), 0, 0, data, ImageFormat.RGBA16161616F );
				var result = new float[data.Length];
				for ( int i = 0; i < result.Length; i++ )
					result[i] = (float)BitConverter.UInt16BitsToHalf( data[i] );
				return result;
			}

			static void AssertVisible( float[] pixels )
			{
				int lit = 0;
				for ( int i = 0; i < pixels.Length; i += 4 )
				{
					if ( MathF.Max( pixels[i], MathF.Max( pixels[i + 1], pixels[i + 2] ) ) > 0.0001f )
						lit++;
				}
				Assert.IsTrue( lit > pixels.Length / 4 / 4, $"Water must cover a good part of the view: {lit} pixels." );
			}
		}
		finally
		{
			WaterBody.Detail = previous;
			scene.Destroy();
		}
	}

	/// <summary>
	/// Two adjacent water bodies with identical wave settings meet along their shared edge without a gap or height step,
	/// rendering indistinguishably from a single continuous water body covering the same footprint.
	/// </summary>
	[TestMethod, DoNotParallelize]
	public void AdjacentWaterBodiesMeetSeamlessly()
	{
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		const int width = 256, height = 128;
		int previous = WaterBody.Detail;
		var scene = new Scene();
		using var scope = scene.Push();
		using var target = Texture.CreateRenderTarget().WithSize( width, height )
			.WithFormat( ImageFormat.RGBA16161616F ).Create( "water-adjacent-seam" );
		try
		{
			WaterBody.Detail = 2;
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.CustomSize = new Vector2( width, height );
			camera.WorldPosition = new Vector3( 3100, 310, 320 );
			camera.WorldRotation = Rotation.From( 22, 74, 0 );
			camera.FieldOfView = 75;
			camera.ZNear = 1;
			camera.ZFar = 8000;
			camera.BackgroundColor = Color.Black;
			camera.SceneCamera.Attributes.Set( "msaa", 0 );
			scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White * 0.35f;
			var sun = scene.CreateObject().Components.Create<DirectionalLight>();
			sun.WorldRotation = Rotation.From( 45, 30, 0 );
			sun.LightColor = Color.White * 1.5f;

			WaterBody Make( Vector3 pos, Vector2 size )
			{
				var water = scene.CreateObject().Components.Create<WaterBody>();
				water.WorldPosition = pos;
				water.Size = size;
				water.Depth = 230;
				water.SetCaustics( false );
				water.Underwater = false;
				water.Effects = false;
				water.SetReflectionsEnabled( false );
				water.DisableRefraction();
				water.MaterialCopy().Set( "SurfaceColor", new Color( 0.03f, 0.25f, 0.5f ) );
				water.MaterialCopy().Set( "Opacity", 1f );
				water.MaterialCopy().Set( "g_fRoughness", 0.15f );
				water.MaterialCopy().Set( "DetailSpeed", 0f );
				water.Waves = true;
				water.WaveHeight = 20;
				water.WaveLength = 300;
				water.WaveWidth = 300;
				water.WaveSteepness = 0.7f;
				water.WaveSpeed = 0;
				water.WaveDirection = 35;
				return water;
			}

			// Single continuous reference water covering X[2800..4000], Y[200..1000]
			var single = Make( new Vector3( 3400, 600, 240 ), new Vector2( 1200, 800 ) );
			RenderFrames( 8 );
			var expected = ReadPixels();
			SaveCapture( "seam_reference.png", expected );
			single.GameObject.Destroy();

			// Two touching water bodies meeting along X=3200 with the exact same total footprint and wave settings
			var east = Make( new Vector3( 3000, 600, 240 ), new Vector2( 400, 800 ) );
			var north = Make( new Vector3( 3600, 600, 240 ), new Vector2( 800, 800 ) );
			RenderFrames( 8 );
			var tiled = ReadPixels();
			SaveCapture( "seam_tiled.png", tiled );

			// Every water pixel below the far pool silhouette (lowest trough at Y=1000) in the single-body reference
			// must also be covered by the tiled pair (no seam gap along X=3200).
			var far = new Vector3( 3200, 960, 220 );
			int top = (int)MathF.Ceiling( camera.PointToScreenNormal( far ).y * height ) + 4;
			Assert.IsTrue( top > 0 && top < height - 32, $"Fixture must see water below row {top}." );

			int gaps = 0;
			int waterPixels = 0;
			for ( int y = top; y < height; y++ )
			{
				for ( int x = 0; x < width; x++ )
				{
					int i = (y * width + x) * 4;
					float expLuma = MathF.Max( expected[i], MathF.Max( expected[i + 1], expected[i + 2] ) );
					if ( expLuma > 0.01f )
					{
						waterPixels++;
						float gotLuma = MathF.Max( tiled[i], MathF.Max( tiled[i + 1], tiled[i + 2] ) );
						if ( !(gotLuma > 0.005f) )
							gaps++;
					}
				}
			}
			Assert.IsTrue( waterPixels > width * (height - top) / 2, $"Fixture did not show enough water pixels: {waterPixels}" );
			Assert.AreEqual( 0, gaps, $"Found {gaps} gap pixels along the seam between adjacent WaterBody volumes." );

			float diff = Difference( expected, tiled );
			Assert.IsTrue( diff < 0.01f, $"Tiled adjacent water differed visibly from a continuous water body: avg channel diff {diff:F4}." );

			east.GameObject.Destroy();
			north.GameObject.Destroy();

			void RenderFrames( int count )
			{
				for ( int frame = 0; frame < count; frame++ )
				{
					EngineGlobal.SourceEnginePanelAppFrame();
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
			}

			float[] ReadPixels()
			{
				var data = new ushort[width * height * 4];
				target.GetPixels<ushort>( (0, 0, width, height), 0, 0, data, ImageFormat.RGBA16161616F );
				var result = new float[data.Length];
				for ( int i = 0; i < result.Length; i++ )
					result[i] = (float)BitConverter.UInt16BitsToHalf( data[i] );
				return result;
			}

			void SaveCapture( string fileName, float[] pixels )
			{
				if ( Environment.GetEnvironmentVariable( "SBOX_WATER_CAPTURE" ) is not { Length: > 0 } directory )
					return;
				Directory.CreateDirectory( directory );
				var colors = new Color[width * height];
				for ( int i = 0; i < colors.Length; i++ )
					colors[i] = new Color( pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], 1f );
				using var bitmap = new Bitmap( width, height );
				bitmap.SetPixels( colors );
				File.WriteAllBytes( Path.Combine( directory, fileName ), bitmap.ToPng() );
			}
		}
		finally
		{
			WaterBody.Detail = previous;
			scene.Destroy();
		}
	}

	static void AssertVisibleFinite( float[] pixels )
	{
		int visible = 0;
		for ( int i = 0; i < pixels.Length; i += 4 )
		{
			Assert.IsTrue( float.IsFinite( pixels[i] ) && float.IsFinite( pixels[i + 1] )
				&& float.IsFinite( pixels[i + 2] ) && float.IsFinite( pixels[i + 3] ), "Water produced a non-finite HDR pixel." );
			if ( pixels[i + 1] > 0.01f && pixels[i + 2] > 0.01f
				&& pixels[i + 1] > pixels[i] * 1.5f && pixels[i + 2] > pixels[i] * 1.5f )
				visible++;
		}
		Assert.IsTrue( visible > 1000, "Expected visible blue water; empty or fallback draws do not exercise the shader." );
	}

	static float Difference( float[] a, float[] b )
	{
		float difference = 0;
		for ( int i = 0; i < a.Length; i += 4 )
			difference += MathF.Abs( a[i] - b[i] ) + MathF.Abs( a[i + 1] - b[i + 1] ) + MathF.Abs( a[i + 2] - b[i + 2] );
		return difference / (a.Length / 4 * 3);
	}
}
