using Sandbox.Rendering;
using Sandbox.Volumes;
using System;
using System.Linq;

namespace SceneTests.Components;

[TestClass]
[DoNotParallelize]
public class BloomRenderingTests
{
	static Material MakeEmissive( Color tint, float brightness )
	{
		var mat = Material.Load( "materials/dev/primary_white_emissive.vmat" ).CreateCopy();
		mat.Set( "g_vColorTint", tint.ToLinear() );
		mat.Set( "g_vSelfIllumTint", tint.ToLinear() );
		mat.Set( "g_flSelfIllumBrightness", brightness );
		mat.Set( "g_flSelfIllumAlbedoFactor", 0f );
		return mat;
	}

	static Color[] RenderHdr( Scene scene, CameraComponent cam, int width, int height )
	{
		using var target = Texture.CreateRenderTarget()
			.WithSize( width, height )
			.WithFormat( ImageFormat.RGBA16161616F )
			.Create( "Bloom HDR test" );

		for ( int i = 0; i < 2; i++ )
		{
			scene.GameTick( 1.0 / 60.0 );
			scene.PreRender();
			Assert.IsTrue( cam.RenderToTexture( target, new ViewSetup
			{
				EnablePostprocessing = true,
				EnableUI = false,
				EnableDebugOverlays = false
			} ) );
			Graphics.FlushGPU();
			RenderTarget.EndOfFrame();
		}

		var raw = new Half[width * height * 4];
		target.GetPixels<Half>( (0, 0, width, height), 0, 0, raw.AsSpan(), ImageFormat.RGBA16161616F );

		var colors = new Color[width * height];
		for ( int i = 0; i < colors.Length; i++ )
		{
			colors[i] = new Color(
				(float)raw[i * 4 + 0],
				(float)raw[i * 4 + 1],
				(float)raw[i * 4 + 2],
				(float)raw[i * 4 + 3] );
		}

		return colors;
	}

	[TestMethod]
	public void DynamicMipCountAndScatterNormalizeAcrossResolutions()
	{
		Assert.AreEqual( 5, Bloom.CalculateMipCount( 640, 360 ) );
		Assert.AreEqual( 6, Bloom.CalculateMipCount( 1280, 720 ) );
		Assert.AreEqual( 7, Bloom.CalculateMipCount( 1920, 1080 ) );
		Assert.AreEqual( 7, Bloom.CalculateMipCount( 2560, 1440 ) );
		Assert.AreEqual( 8, Bloom.CalculateMipCount( 3840, 2160 ) );
		Assert.AreEqual( 3, Bloom.CalculateMipCount( 64, 64 ) );
		Assert.AreEqual( 1, Bloom.CalculateMipCount( 8, 8 ) );

		// Coarsest mip weight s_eff^(mipCount - 1) should stay invariant across resolutions
		const float scatter = 0.7f;
		float expectedCoarsest = MathF.Pow( scatter, 6.0f );
		foreach ( int mips in new[] { 3, 5, 6, 7, 8 } )
		{
			float eff = Bloom.CalculateEffectiveScatter( scatter, mips );
			Assert.AreEqual( expectedCoarsest, MathF.Pow( eff, mips - 1 ), 1e-4f, $"MipCount {mips}" );
		}
	}

	/// <summary>
	/// A partially weighted Bloom volume retains its authored threshold during rendering.
	/// </summary>
	[TestMethod]
	public void VolumeFadePreservesBloomThreshold()
	{
		TestGraphics.Require();

		var oldBloom = Bloom.UserEnabled;
		var oldPost = PostProcessSystem.EnablePostProcess;
		var scene = new Scene();
		using var scope = scene.Push();

		try
		{
			Bloom.UserEnabled = true;
			PostProcessSystem.EnablePostProcess = true;

			var camera = scene.CreateObject().AddComponent<CameraComponent>();
			var volume = scene.CreateObject().AddComponent<PostProcessVolume>();
			volume.SceneVolume = new SceneVolume { Type = SceneVolume.VolumeTypes.Infinite };
			var volBloom = volume.GameObject.AddComponent<Bloom>();
			volBloom.Strength = 1.0f;
			volBloom.Threshold = 1.5f;
			volume.BlendWeight = 0.2f;
			scene.GameTick();

			var partialLayer = camera.PostProcess.Layers[Stage.BeforePostProcess].FirstOrDefault( x => x.Name == "Bloom" );
			Assert.IsNotNull( partialLayer );
			float threshold = -1f;
			partialLayer.CommandList.AddAction( () => threshold = Graphics.Attributes.GetFloat( "Threshold", -1f ) );

			using var target = Texture.CreateRenderTarget().WithSize( 64, 64 ).Create( "Bloom threshold blend" );
			scene.PreRender();
			Assert.IsTrue( camera.RenderToTexture( target, new ViewSetup { EnablePostprocessing = true } ) );
			Graphics.FlushGPU();
			RenderTarget.EndOfFrame();

			Assert.AreEqual( 1.5f, threshold, 1e-3f, "Fading into a bloom volume must not lerp Threshold from 0." );
		}
		finally
		{
			scene.Destroy();
			Bloom.UserEnabled = oldBloom;
			PostProcessSystem.EnablePostProcess = oldPost;
		}
	}

	[TestMethod]
	public void BloomFixesHoldInRenderedOutput()
	{
		TestGraphics.Require();

		var oldBloom = Bloom.UserEnabled;
		var oldPost = PostProcessSystem.EnablePostProcess;
		var scene = new Scene();
		using var scope = scene.Push();

		try
		{
			Bloom.UserEnabled = true;
			PostProcessSystem.EnablePostProcess = true;

			const int w = 256, h = 144;
			var cam = scene.CreateObject().AddComponent<CameraComponent>();
			cam.WorldPosition = new Vector3( -220, 0, 0 );
			cam.WorldRotation = Rotation.LookAt( Vector3.Zero - cam.WorldPosition );
			cam.FieldOfView = 50;
			cam.ClearFlags = ClearFlags.All;
			cam.BackgroundColor = Color.Transparent;
			cam.EnablePostProcessing = true;

			var bloom = cam.GameObject.AddComponent<Bloom>();
			bloom.Mode = SceneCamera.BloomAccessor.BloomMode.Additive;
			bloom.Strength = 1.0f;
			bloom.Threshold = 1.0f;
			bloom.Tint = Color.White;

			// A frame below the soft knee contains no highlights to scatter.
			cam.BackgroundColor = new Color( 0.25f, 0.25f, 0.25f );
			bloom.Enabled = false;
			var dimBase = RenderHdr( scene, cam, w, h )[(h / 2) * w + w / 2];
			Assert.IsTrue( dimBase.r > 0.01f && dimBase.r < 0.5f );
			bloom.Enabled = true;
			bloom.Mode = SceneCamera.BloomAccessor.BloomMode.Blur;
			bloom.Strength = 2.0f;
			var dimBlur = RenderHdr( scene, cam, w, h )[(h / 2) * w + w / 2];
			Assert.AreEqual( dimBase.r, dimBlur.r, 0.002f, "Blur must preserve subthreshold scene color." );

			cam.BackgroundColor = Color.Transparent;
			bloom.Mode = SceneCamera.BloomAccessor.BloomMode.Additive;
			bloom.Strength = 1.0f;

			// Pure saturated blue emissive sphere at ~4x linear (Rec.709 luma ~0.29 < 1.0, max channel ~4.0 > 1.0)
			var orb = scene.CreateObject();
			orb.WorldPosition = Vector3.Zero;
			orb.WorldScale = new Vector3( 0.55f );
			var orbMr = orb.AddComponent<ModelRenderer>();
			orbMr.Model = Model.Load( "models/dev/sphere.vmdl" );
			var orbMat = MakeEmissive( new Color( 0.0f, 0.0f, 1.0f ), 2.0f );
			orbMr.MaterialOverride = orbMat;

			// 1. Saturated blue must bloom (max-channel threshold) and alpha must stay in [0, 1]
			bloom.Enabled = false;
			var unbloomed = RenderHdr( scene, cam, w, h );
			bloom.Enabled = true;
			var blueBloomed = RenderHdr( scene, cam, w, h );

			var haloPixels = Enumerable.Range( 0, w * h ).Where( i => unbloomed[i].b < 0.01f && blueBloomed[i].b > 0.02f ).Count();
			Assert.IsTrue( haloPixels > 200, $"Pure saturated blue should produce a bloom halo (got {haloPixels} pixels)." );
			Assert.IsTrue( blueBloomed.All( p => float.IsFinite( p.r ) && float.IsFinite( p.g ) && float.IsFinite( p.b ) && p.a >= 0f && p.a <= 1.001f ),
				"HDR bloom output must be finite and keep alpha clamped to [0, 1]." );

			// 2. Linear Tint: deep orange (1.0, 0.3, 0.04) on a white sphere should stay strongly red-dominant in linear HDR
			orbMat.Set( "g_vColorTint", Color.White );
			orbMat.Set( "g_vSelfIllumTint", Color.White );
			orbMat.Set( "g_flSelfIllumBrightness", 2.5f );
			bloom.Tint = new Color( 1.0f, 0.3f, 0.04f );
			var tinted = RenderHdr( scene, cam, w, h );
			var tintedHalo = Enumerable.Range( 0, w * h )
				.Where( i => unbloomed[i].b < 0.01f && tinted[i].r > 0.02f )
				.ToArray();
			var c = tinted[(h / 2) * w + (w / 2)];
			Assert.IsTrue( tintedHalo.Length > 50, $"Expected tinted halo pixels (got {tintedHalo.Length}, center={c})." );
			float avgR = tintedHalo.Average( i => tinted[i].r );
			float avgG = tintedHalo.Average( i => tinted[i].g );
			Assert.IsTrue( avgR / MathF.Max( avgG, 1e-4f ) > 8.0f,
				$"Linear tint should give R/G > 8 (got {avgR / MathF.Max( avgG, 1e-4f ):F2}); sRGB tint would be ~3.3." );

			bloom.Saturation = 0.0f;
			var grayscale = RenderHdr( scene, cam, w, h );
			float grayR = tintedHalo.Average( i => grayscale[i].r );
			Assert.IsTrue( grayR > 0.001f );
			Assert.AreEqual( grayR, tintedHalo.Average( i => grayscale[i].g ), 0.001f );
			Assert.AreEqual( grayR, tintedHalo.Average( i => grayscale[i].b ), 0.001f );

			bloom.Saturation = 5.0f;
			var atSliderMax = RenderHdr( scene, cam, w, h );
			bloom.Saturation = 6.0f;
			var aboveSliderMax = RenderHdr( scene, cam, w, h );
			Assert.IsTrue( tintedHalo.Average( i => aboveSliderMax[i].r ) > tintedHalo.Average( i => atSliderMax[i].r ) * 1.1f,
				"Saturation above the slider range should further increase the red halo." );
			bloom.Saturation = 1.0f;

			// 3. Screen mode over a bright HDR wall (base > 1.0) must still add visible bloom
			bloom.Tint = Color.White;

			var wall = scene.CreateObject();
			wall.WorldPosition = new Vector3( 80, 0, 0 );
			wall.WorldScale = new Vector3( 0.2f, 10f, 10f );
			var wallMr = wall.AddComponent<ModelRenderer>();
			wallMr.Model = Model.Load( "models/dev/box.vmdl" );
			wallMr.MaterialOverride = MakeEmissive( Color.White, 0.6f ); // > 1.0 linear HDR

			bloom.Mode = SceneCamera.BloomAccessor.BloomMode.Screen;
			bloom.Strength = 1.5f;
			bloom.Threshold = 1.0f;
			bloom.Enabled = false;
			var wallUnbloomed = RenderHdr( scene, cam, w, h );
			bloom.Enabled = true;
			var wallScreen = RenderHdr( scene, cam, w, h );

			int brightWallGainCount = 0;
			for ( int i = 0; i < w * h; i++ )
			{
				if ( wallUnbloomed[i].r > 1.1f && wallUnbloomed[i].r < 2.5f && wallScreen[i].r > wallUnbloomed[i].r + 0.05f )
					brightWallGainCount++;
			}
			Assert.IsTrue( brightWallGainCount > 100, $"Screen mode should add bloom over base > 1.0 surfaces (got {brightWallGainCount} pixels)." );

			// 3. Blur mode must conserve energy on bright white core instead of darkening it to grey
			bloom.Mode = SceneCamera.BloomAccessor.BloomMode.Blur;
			bloom.Strength = 0.6f;
			bloom.Threshold = 0.0f;
			var blurOut = RenderHdr( scene, cam, w, h );
			var center = blurOut[(h / 2) * w + (w / 2)];
			Assert.IsTrue( center.r > 2.0f, $"Blur mode should preserve HDR brightness at center of bright orb (got {center.r:F2})." );
		}
		finally
		{
			scene.Destroy();
			Bloom.UserEnabled = oldBloom;
			PostProcessSystem.EnablePostProcess = oldPost;
		}
	}
}
