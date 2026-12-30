using System;
using System.Collections.Generic;
using Sandbox.Rendering;
using Sandbox.UI;
using Sandbox.Volumes;

namespace SceneTests.Components;

[TestClass]
public class PostProcessingComponentTest
{
	/// <summary>
	/// Serializes a GameObject to json, destroys the original, then deserializes the json
	/// back into the scene and enables it - the standard save/load round trip idiom used
	/// by the integration tests.
	/// </summary>
	static GameObject SerializeRoundTrip( Scene scene, GameObject go )
	{
		var json = go.Serialize().ToJsonString();

		go.Destroy();
		scene.ProcessDeletes();

		var jsonObject = Json.ParseToJsonObject( json );
		SceneUtility.MakeIdGuidsUnique( jsonObject );

		var clone = new GameObject( false );
		clone.Deserialize( jsonObject );
		clone.Enabled = true;

		return clone;
	}

	/// <summary>
	/// Finds the post process layer the given camera holds for a stage by debug name,
	/// using the internal PostProcessLayers storage that BasePostProcess.InsertCommandList
	/// writes into. Returns null when no such layer exists.
	/// </summary>
	static PostProcessLayer FindLayer( CameraComponent cam, Stage stage, string name )
	{
		if ( !cam.PostProcess.Layers.TryGetValue( stage, out var list ) )
			return null;

		return list.FirstOrDefault( x => x.Name == name );
	}

	/// <summary>
	/// Counts every post process layer registered on the camera across all stages.
	/// Only BasePostProcess.InsertCommandList creates these layers, so the count is an
	/// exact measure of how many effects built themselves this tick.
	/// </summary>
	static int TotalLayerCount( CameraComponent cam )
	{
		return cam.PostProcess.Layers.Sum( x => x.Value.Count );
	}

	/// <summary>
	/// Creates the component on a fresh GameObject, cycles it disabled and enabled again,
	/// then destroys the GameObject - the construction / lifecycle smoke test applied to
	/// every post processing component.
	/// </summary>
	static void CreateAndCycle<T>( Scene scene ) where T : Component, new()
	{
		var go = scene.CreateObject();
		var effect = go.Components.Create<T>();

		Assert.IsTrue( effect.IsValid(), $"{typeof( T ).Name} should construct" );
		Assert.IsTrue( effect.Enabled, $"{typeof( T ).Name} should be enabled after create" );

		effect.Enabled = false;
		Assert.IsFalse( effect.Enabled, $"{typeof( T ).Name} should disable safely" );

		effect.Enabled = true;
		Assert.IsTrue( effect.Enabled, $"{typeof( T ).Name} should re-enable safely" );

		go.Destroy();
		scene.ProcessDeletes();

		Assert.IsFalse( effect.IsValid(), $"{typeof( T ).Name} should be destroyed with its GameObject" );
	}

	/// <summary>
	/// Every post processing component - the effects, the volume and the outline marker -
	/// can be constructed, disabled, re-enabled and destroyed in the integration host where
	/// the shader and texture loads in their initializers succeed. None of them create
	/// scene objects or tag the GameObject; their only render-facing state is the command
	/// lists they build later through the PostProcessSystem.
	/// </summary>
	[TestMethod]
	public void EveryEffectConstructsAndSurvivesEnableCycles()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var baseline = scene.SceneWorld.SceneObjects.Count();

		CreateAndCycle<AmbientOcclusion>( scene );
		CreateAndCycle<Bloom>( scene );
		CreateAndCycle<BlitOverlay>( scene );
		CreateAndCycle<Blur>( scene );
		CreateAndCycle<ChromaticAberration>( scene );
		CreateAndCycle<ColorAdjustments>( scene );
		CreateAndCycle<ColorGrading>( scene );
		CreateAndCycle<DepthOfField>( scene );
		CreateAndCycle<FilmGrain>( scene );
		CreateAndCycle<Highlight>( scene );
		CreateAndCycle<HighlightOutline>( scene );
		CreateAndCycle<MotionBlur>( scene );
		CreateAndCycle<Pixelate>( scene );
		CreateAndCycle<Sharpen>( scene );
		CreateAndCycle<Tonemapping>( scene );
		CreateAndCycle<Vignette>( scene );
		CreateAndCycle<PostProcessVolume>( scene );

		Assert.AreEqual( baseline, scene.SceneWorld.SceneObjects.Count(), "Post process components should not create scene objects" );
	}

	/// <summary>
	/// Pins the default property values of every post process effect exactly as the
	/// implementations declare them, so accidental default changes are caught.
	/// </summary>
	[TestMethod]
	public void EffectDefaultValuesArePinned()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();

		var ao = go.Components.Create<AmbientOcclusion>( false );
		Assert.AreEqual( 1.0f, ao.Intensity );
		Assert.AreEqual( 128, ao.Radius );
		Assert.AreEqual( 1.0f, ao.FalloffRange );
		Assert.AreEqual( 5.0f, ao.ThinCompensation );

		var bloom = go.Components.Create<Bloom>( false );
		Assert.AreEqual( SceneCamera.BloomAccessor.BloomMode.Additive, bloom.Mode );
		Assert.AreEqual( 1.0f, bloom.Strength );
		Assert.AreEqual( 1.0f, bloom.Threshold );
		Assert.AreEqual( 0.5f, bloom.SoftKnee );
		Assert.AreEqual( 0.7f, bloom.Scatter );
		Assert.AreEqual( Color.White, bloom.Tint );

		var overlay = go.Components.Create<BlitOverlay>( false );
		Assert.AreEqual( 0.1f, overlay.Blend );
		Assert.AreEqual( BlendMode.Normal, overlay.BlendMode );
		Assert.IsNull( overlay.Material );
		Assert.AreEqual( 0, overlay.Order );

		var blur = go.Components.Create<Blur>( false );
		Assert.AreEqual( 1.0f, blur.Size );

		var ca = go.Components.Create<ChromaticAberration>( false );
		Assert.AreEqual( 0.33f, ca.Scale );
		Assert.AreEqual( new Vector3( 6, 2, 4 ), ca.Offset );

		var adjust = go.Components.Create<ColorAdjustments>( false );
		Assert.AreEqual( 1.0f, adjust.Blend );
		Assert.AreEqual( 1.0f, adjust.Saturation );
		Assert.AreEqual( 0.0f, adjust.HueRotate );
		Assert.AreEqual( 1.0f, adjust.Brightness );
		Assert.AreEqual( 1.0f, adjust.Contrast );

		var grading = go.Components.Create<ColorGrading>( false );
		Assert.AreEqual( ColorGrading.GradingType.None, grading.GradingMethod );
		Assert.AreEqual( 6500.0f, grading.ColorTempK );
		Assert.AreEqual( 1.0f, grading.BlendFactor );
		Assert.AreEqual( Texture.White, grading.LookupTexture );
		Assert.AreEqual( ColorGrading.ColorSpaceEnum.None, grading.ColorSpace );
		Assert.AreEqual( 2, grading.RedCurve.Frames.Length, "Default per-channel curves have two frames" );
		Assert.AreEqual( 0.5f, grading.RedCurve.Frames[0].Value, 0.001f );
		Assert.AreEqual( 1.0f, grading.RedCurve.Frames[1].Value, 0.001f );

		var dof = go.Components.Create<DepthOfField>( false );
		Assert.AreEqual( 30.0f, dof.BlurSize );
		Assert.AreEqual( 200.0f, dof.FocalDistance );
		Assert.AreEqual( 15000.0f, dof.FocusRange );
		Assert.IsFalse( dof.FrontBlur );
		Assert.IsTrue( dof.BackBlur );

		var grain = go.Components.Create<FilmGrain>( false );
		Assert.AreEqual( 0.1f, grain.Intensity );
		Assert.AreEqual( 0.5f, grain.Response );

		var outline = go.Components.Create<HighlightOutline>( false );
		Assert.AreEqual( Color.White, outline.Color );
		Assert.AreEqual( Color.Black * 0.4f, outline.ObscuredColor );
		Assert.AreEqual( Color.Transparent, outline.InsideColor );
		Assert.AreEqual( Color.Transparent, outline.InsideObscuredColor );
		Assert.AreEqual( 0.25f, outline.Width );
		Assert.IsFalse( outline.OverrideTargets );
		Assert.IsNull( outline.Targets );
		Assert.IsNull( outline.Material );

		var motion = go.Components.Create<MotionBlur>( false );
		Assert.AreEqual( 0.05f, motion.Scale );

		var pixelate = go.Components.Create<Pixelate>( false );
		Assert.AreEqual( 0.25f, pixelate.Scale );

		var sharpen = go.Components.Create<Sharpen>( false );
		Assert.AreEqual( 2.0f, sharpen.Scale );
		Assert.AreEqual( 1.0f, sharpen.TexelSize );

		var tonemap = go.Components.Create<Tonemapping>( false );
		Assert.AreEqual( Tonemapping.TonemappingMode.HableFilmic, tonemap.Mode );
		Assert.AreEqual( Tonemapping.ExposureColorSpaceEnum.RGB, tonemap.ExposureMethod );
		Assert.IsTrue( tonemap.AutoExposureEnabled );
		Assert.AreEqual( 1.0f, tonemap.MinimumExposure );
		Assert.AreEqual( 3.0f, tonemap.MaximumExposure );
		Assert.AreEqual( 0.0f, tonemap.ExposureCompensation );
		Assert.AreEqual( 1.0f, tonemap.Rate );

		var vignette = go.Components.Create<Vignette>( false );
		Assert.AreEqual( Color.Black, vignette.Color );
		Assert.AreEqual( 1.0f, vignette.Intensity );
		Assert.AreEqual( 1.0f, vignette.Smoothness );
		Assert.AreEqual( 1.0f, vignette.Roundness );
		Assert.AreEqual( new Vector2( 0.5f, 0.5f ), vignette.Center );

		var volume = go.Components.Create<PostProcessVolume>( false );
		Assert.AreEqual( 0, volume.Priority );
		Assert.AreEqual( 1.0f, volume.BlendWeight );
		Assert.AreEqual( 50.0f, volume.BlendDistance );
		Assert.IsTrue( volume.EditorPreview );
		Assert.IsFalse( volume.IsInfinite, "Volumes default to a box volume" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// All the simple screen-blit effects round trip their [Property] state through json
	/// serialization on a single GameObject: blur, chromatic aberration, color adjustments,
	/// film grain, pixelate, sharpen, vignette, motion blur and blit overlay.
	/// </summary>
	[TestMethod]
	public void ScreenEffectSerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();

		var blur = go.Components.Create<Blur>();
		blur.Size = 0.5f;

		var ca = go.Components.Create<ChromaticAberration>();
		ca.Scale = 0.75f;
		ca.Offset = new Vector3( 1, 2, 3 );

		var adjust = go.Components.Create<ColorAdjustments>();
		adjust.Blend = 0.5f;
		adjust.Saturation = 1.5f;
		adjust.HueRotate = 90.0f;
		adjust.Brightness = 1.25f;
		adjust.Contrast = 0.75f;

		var grain = go.Components.Create<FilmGrain>();
		grain.Intensity = 0.4f;
		grain.Response = 0.8f;

		var pixelate = go.Components.Create<Pixelate>();
		pixelate.Scale = 0.6f;

		var sharpen = go.Components.Create<Sharpen>();
		sharpen.Scale = 3.5f;
		sharpen.TexelSize = 2.5f;

		var vignette = go.Components.Create<Vignette>();
		vignette.Color = new Color( 1.0f, 0.0f, 0.0f, 0.5f );
		vignette.Intensity = 0.7f;
		vignette.Smoothness = 0.3f;
		vignette.Roundness = 0.4f;
		vignette.Center = new Vector2( 0.25f, 0.75f );

		var motion = go.Components.Create<MotionBlur>();
		motion.Scale = 0.5f;

		var overlay = go.Components.Create<BlitOverlay>();
		overlay.Blend = 0.9f;
		overlay.BlendMode = BlendMode.Multiply;
		overlay.Order = 7;

		var clone = SerializeRoundTrip( scene, go );

		var loadedBlur = clone.Components.Get<Blur>();
		Assert.IsNotNull( loadedBlur );
		Assert.AreEqual( 0.5f, loadedBlur.Size );

		var loadedCa = clone.Components.Get<ChromaticAberration>();
		Assert.IsNotNull( loadedCa );
		Assert.AreEqual( 0.75f, loadedCa.Scale );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), loadedCa.Offset );

		var loadedAdjust = clone.Components.Get<ColorAdjustments>();
		Assert.IsNotNull( loadedAdjust );
		Assert.AreEqual( 0.5f, loadedAdjust.Blend );
		Assert.AreEqual( 1.5f, loadedAdjust.Saturation );
		Assert.AreEqual( 90.0f, loadedAdjust.HueRotate );
		Assert.AreEqual( 1.25f, loadedAdjust.Brightness );
		Assert.AreEqual( 0.75f, loadedAdjust.Contrast );

		var loadedGrain = clone.Components.Get<FilmGrain>();
		Assert.IsNotNull( loadedGrain );
		Assert.AreEqual( 0.4f, loadedGrain.Intensity );
		Assert.AreEqual( 0.8f, loadedGrain.Response );

		var loadedPixelate = clone.Components.Get<Pixelate>();
		Assert.IsNotNull( loadedPixelate );
		Assert.AreEqual( 0.6f, loadedPixelate.Scale );

		var loadedSharpen = clone.Components.Get<Sharpen>();
		Assert.IsNotNull( loadedSharpen );
		Assert.AreEqual( 3.5f, loadedSharpen.Scale );
		Assert.AreEqual( 2.5f, loadedSharpen.TexelSize );

		var loadedVignette = clone.Components.Get<Vignette>();
		Assert.IsNotNull( loadedVignette );
		Assert.AreEqual( new Color( 1.0f, 0.0f, 0.0f, 0.5f ), loadedVignette.Color );
		Assert.AreEqual( 0.7f, loadedVignette.Intensity );
		Assert.AreEqual( 0.3f, loadedVignette.Smoothness );
		Assert.AreEqual( 0.4f, loadedVignette.Roundness );
		Assert.AreEqual( new Vector2( 0.25f, 0.75f ), loadedVignette.Center );

		var loadedMotion = clone.Components.Get<MotionBlur>();
		Assert.IsNotNull( loadedMotion );
		Assert.AreEqual( 0.5f, loadedMotion.Scale );

		var loadedOverlay = clone.Components.Get<BlitOverlay>();
		Assert.IsNotNull( loadedOverlay );
		Assert.AreEqual( 0.9f, loadedOverlay.Blend );
		Assert.AreEqual( BlendMode.Multiply, loadedOverlay.BlendMode );
		Assert.AreEqual( 7, loadedOverlay.Order );
		Assert.IsNull( loadedOverlay.Material, "A null overlay material round trips as null" );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// The heavier rendering effects round trip their configuration: ambient occlusion,
	/// bloom, depth of field, color grading curves, tonemapping and highlight outline.
	/// ScreenSpaceReflections and Highlight have no serializable settings but survive as
	/// component presence.
	/// </summary>
	[TestMethod]
	public void RenderingEffectSerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();

		var ao = go.Components.Create<AmbientOcclusion>();
		ao.Intensity = 0.5f;
		ao.Radius = 256;
		ao.FalloffRange = 0.5f;
		ao.ThinCompensation = 2.0f;

		var bloom = go.Components.Create<Bloom>();
		bloom.Mode = SceneCamera.BloomAccessor.BloomMode.Screen;
		bloom.Strength = 5.0f;
		bloom.Threshold = 1.5f;
		bloom.Tint = new Color( 0.1f, 0.2f, 0.3f );

		var dof = go.Components.Create<DepthOfField>();
		dof.BlurSize = 50.0f;
		dof.FocalDistance = 300.0f;
		dof.FocusRange = 100.0f;
		dof.FrontBlur = true;
		dof.BackBlur = false;

		var grading = go.Components.Create<ColorGrading>();
		grading.GradingMethod = ColorGrading.GradingType.TemperatureControl;
		grading.ColorTempK = 9000.0f;
		grading.BlendFactor = 0.5f;
		grading.ColorSpace = ColorGrading.ColorSpaceEnum.RGB;
		grading.RedCurve = new Curve( new Curve.Frame( 0.0f, 0.25f ), new Curve.Frame( 1.0f, 0.75f ) );

		var tonemap = go.Components.Create<Tonemapping>();
		tonemap.Mode = Tonemapping.TonemappingMode.AgX;
		tonemap.ExposureMethod = Tonemapping.ExposureColorSpaceEnum.Luminance;
		tonemap.AutoExposureEnabled = false;
		tonemap.MinimumExposure = 0.5f;
		tonemap.MaximumExposure = 4.0f;
		tonemap.ExposureCompensation = 2.0f;
		tonemap.Rate = 3.0f;

		var outline = go.Components.Create<HighlightOutline>();
		outline.Color = Color.Red;
		outline.InsideColor = Color.Green;
		outline.Width = 2.0f;
		outline.OverrideTargets = true;

		go.Components.Create<Highlight>();

		var clone = SerializeRoundTrip( scene, go );

		var loadedAo = clone.Components.Get<AmbientOcclusion>();
		Assert.IsNotNull( loadedAo );
		Assert.AreEqual( 0.5f, loadedAo.Intensity );
		Assert.AreEqual( 256, loadedAo.Radius );
		Assert.AreEqual( 0.5f, loadedAo.FalloffRange );
		Assert.AreEqual( 2.0f, loadedAo.ThinCompensation );

		var loadedBloom = clone.Components.Get<Bloom>();
		Assert.IsNotNull( loadedBloom );
		Assert.AreEqual( SceneCamera.BloomAccessor.BloomMode.Screen, loadedBloom.Mode );
		Assert.AreEqual( 5.0f, loadedBloom.Strength );
		Assert.AreEqual( 1.5f, loadedBloom.Threshold, 0.001f, "Threshold round trips untouched because the serialized version is current" );
		Assert.AreEqual( new Color( 0.1f, 0.2f, 0.3f ), loadedBloom.Tint );

		var loadedDof = clone.Components.Get<DepthOfField>();
		Assert.IsNotNull( loadedDof );
		Assert.AreEqual( 50.0f, loadedDof.BlurSize );
		Assert.AreEqual( 300.0f, loadedDof.FocalDistance );
		Assert.AreEqual( 100.0f, loadedDof.FocusRange );
		Assert.IsTrue( loadedDof.FrontBlur );
		Assert.IsFalse( loadedDof.BackBlur );

		var loadedGrading = clone.Components.Get<ColorGrading>();
		Assert.IsNotNull( loadedGrading );
		Assert.AreEqual( ColorGrading.GradingType.TemperatureControl, loadedGrading.GradingMethod );
		Assert.AreEqual( 9000.0f, loadedGrading.ColorTempK );
		Assert.AreEqual( 0.5f, loadedGrading.BlendFactor );
		Assert.AreEqual( ColorGrading.ColorSpaceEnum.RGB, loadedGrading.ColorSpace );
		Assert.AreEqual( 2, loadedGrading.RedCurve.Frames.Length, "Curve key frames should round trip" );
		Assert.AreEqual( 0.25f, loadedGrading.RedCurve.Frames[0].Value, 0.001f );
		Assert.AreEqual( 0.75f, loadedGrading.RedCurve.Frames[1].Value, 0.001f );

		var loadedTonemap = clone.Components.Get<Tonemapping>();
		Assert.IsNotNull( loadedTonemap );
		Assert.AreEqual( Tonemapping.TonemappingMode.AgX, loadedTonemap.Mode );
		Assert.AreEqual( Tonemapping.ExposureColorSpaceEnum.Luminance, loadedTonemap.ExposureMethod );
		Assert.IsFalse( loadedTonemap.AutoExposureEnabled );
		Assert.AreEqual( 0.5f, loadedTonemap.MinimumExposure );
		Assert.AreEqual( 4.0f, loadedTonemap.MaximumExposure );
		Assert.AreEqual( 2.0f, loadedTonemap.ExposureCompensation );
		Assert.AreEqual( 3.0f, loadedTonemap.Rate );

		var loadedOutline = clone.Components.Get<HighlightOutline>();
		Assert.IsNotNull( loadedOutline );
		Assert.AreEqual( Color.Red, loadedOutline.Color );
		Assert.AreEqual( Color.Green, loadedOutline.InsideColor );
		Assert.AreEqual( 2.0f, loadedOutline.Width );
		Assert.IsTrue( loadedOutline.OverrideTargets );

		Assert.IsNotNull( clone.Components.Get<Highlight>(), "Highlight should survive the round trip" );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// A PostProcessVolume round trips its blend configuration and the SceneVolume shape
	/// it inherits from VolumeComponent - here a sphere volume with a custom radius.
	/// </summary>
	[TestMethod]
	public void PostProcessVolumeSerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var volume = go.Components.Create<PostProcessVolume>();
		volume.Priority = 3;
		volume.BlendWeight = 0.5f;
		volume.BlendDistance = 100.0f;
		volume.EditorPreview = false;

		var sv = volume.SceneVolume;
		sv.Type = SceneVolume.VolumeTypes.Sphere;
		sv.Sphere = new Sphere( 0, 64 );
		volume.SceneVolume = sv;

		var clone = SerializeRoundTrip( scene, go );
		var loaded = clone.Components.Get<PostProcessVolume>();

		Assert.IsNotNull( loaded, "Deserialized GameObject should have a PostProcessVolume" );
		Assert.AreEqual( 3, loaded.Priority );
		Assert.AreEqual( 0.5f, loaded.BlendWeight );
		Assert.AreEqual( 100.0f, loaded.BlendDistance );
		Assert.IsFalse( loaded.EditorPreview );
		Assert.AreEqual( SceneVolume.VolumeTypes.Sphere, loaded.SceneVolume.Type );
		Assert.AreEqual( 64.0f, loaded.SceneVolume.Sphere.Radius, 0.001f );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Every camera renders screen-space reflections as part of the renderer, with no effect to add, and reads the
	/// depth-normals G-buffer they trace from. The obsolete component adds nothing.
	/// </summary>
	[TestMethod]
	public void ScreenSpaceReflectionsArePartOfEveryCamera()
	{
		var oldRatio = ScreenSpaceReflectionsPass.DownsampleRatio;
		ScreenSpaceReflectionsPass.DownsampleRatio = 2;

		var scene = new Scene();
		try
		{
			using var sceneScope = scene.Push();

			var camGo = scene.CreateObject();
			var cam = camGo.Components.Create<CameraComponent>();

			Update();
			Assert.IsTrue( cam.SceneCamera.TracesScreenSpaceReflections, "A camera should render screen-space reflections by default" );
			Assert.AreEqual( 0, TotalLayerCount( cam ), "Screen-space reflections aren't a post process effect" );
			Assert.IsTrue( cam.SceneCamera.Attributes.GetBool( "NeedsDepthNormals" ), "The trace reads the depth-normals G-buffer" );

#pragma warning disable CS0618 // The obsolete component is what's being tested
			camGo.Components.Create<ScreenSpaceReflections>();
#pragma warning restore CS0618
			Update();
			Assert.AreEqual( 0, TotalLayerCount( cam ), "The obsolete component should add nothing" );

			void Update()
			{
				scene.GameTick();
				scene.PreCameraRender();
			}
		}
		finally
		{
			ScreenSpaceReflectionsPass.DownsampleRatio = oldRatio;
			scene.Destroy();
		}
	}

	/// <summary>
	/// A list that draws a renderer draws its scene object's own materials, depth tested, into the bound target: what it reads
	/// can't be told, so a multisampled frame binds its resolved depth for it (an occluded mesh stays hidden).
	/// </summary>
	[TestMethod]
	public void DrawingARendererReadsDepth()
	{
		var scene = new Scene();
		try
		{
			using var sceneScope = scene.Push();
			var renderer = scene.CreateObject().Components.Create<ModelRenderer>();
			renderer.Model = Model.Load( "models/dev/box.vmdl" );

			var list = new CommandList( "draw renderer" );
			list.DrawRenderer( renderer );
			Assert.AreEqual( StageInputs.Unknown, list.Inputs & StageInputs.Unknown );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Without screen-space reflections (which ask for it on every camera), the camera asks for the depth-normals G-buffer
	/// only for hooks that may read normals: a list whose blit nobody declared (every existing package's, kept conservative)
	/// does; a list that only grabs the frame's colour, or one the engine declares colour-only (its own tint), doesn't.
	/// </summary>
	[TestMethod]
	public void OnlyHooksThatMayReadNormalsKeepTheNormalsGBuffer()
	{
		var oldRatio = ScreenSpaceReflectionsPass.DownsampleRatio;
		ScreenSpaceReflectionsPass.DownsampleRatio = 0;

		var scene = new Scene();
		try
		{
			using var sceneScope = scene.Push();
			var cam = scene.CreateObject().Components.Create<CameraComponent>();

			Update();
			Assert.IsFalse( cam.SceneCamera.TracesScreenSpaceReflections );
			Assert.IsFalse( cam.SceneCamera.Attributes.GetBool( "NeedsDepthNormals" ), "nothing reads normals" );

			var grab = new CommandList( "grab only" );
			grab.Attributes.GrabFrameTexture( "ColorBuffer" );
			cam.AddCommandList( grab, Stage.BeforePostProcess );
			Update();
			Assert.IsFalse( cam.SceneCamera.Attributes.GetBool( "NeedsDepthNormals" ), "a colour grab reads no normals" );

			var tint = new CommandList( "declared tint" ) { DeclaredInputs = StageInputs.Color };
			tint.Attributes.GrabFrameTexture( "ColorBuffer" );
			tint.Blit( null );
			cam.AddCommandList( tint, Stage.BeforePostProcess );
			Update();
			Assert.IsFalse( cam.SceneCamera.Attributes.GetBool( "NeedsDepthNormals" ), "a tint declared colour-only reads no normals" );

			var legacy = new CommandList( "a package's opaque hook" );
			legacy.Attributes.GrabFrameTexture( "ColorBuffer" );
			legacy.Blit( null );
			cam.AddCommandList( legacy, Stage.BeforePostProcess );
			Update();
			Assert.IsTrue( cam.SceneCamera.Attributes.GetBool( "NeedsDepthNormals" ), "an undeclared blit's shader may sample normals" );

			void Update()
			{
				scene.GameTick();
				scene.PreCameraRender();
			}
		}
		finally
		{
			ScreenSpaceReflectionsPass.DownsampleRatio = oldRatio;
			scene.Destroy();
		}
	}

	/// <summary>
	/// The PostProcessSystem runs at scene-stage end of every game tick: it clears the
	/// camera's internal PostProcessLayers and rebuilds them from the enabled BasePostProcess
	/// components found on the camera and its descendants. Each effect blits into its pinned
	/// stage and order, disabled effects vanish on the next tick, effects on unrelated
	/// GameObjects never register, turning the camera's EnablePostProcessing off empties the
	/// layers, and turning the global r_postprocess convar off leaves the previous layers
	/// stale because the system early-outs before clearing.
	/// </summary>
	[TestMethod]
	public void EffectsRegisterCommandListLayersOnCameraTick()
	{
		var oldEnable = PostProcessSystem.EnablePostProcess;
		PostProcessSystem.EnablePostProcess = true;

		try
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var camGo = scene.CreateObject();
			var cam = camGo.Components.Create<CameraComponent>();

			camGo.Components.Create<Vignette>();
			camGo.Components.Create<Blur>();
			var sharpen = camGo.Components.Create<Sharpen>();
			camGo.Components.Create<ChromaticAberration>();
			camGo.Components.Create<Pixelate>();

			var childGo = scene.CreateObject();
			childGo.SetParent( camGo );
			childGo.Components.Create<FilmGrain>();

			var unrelatedGo = scene.CreateObject();
			unrelatedGo.Components.Create<ColorAdjustments>();

			scene.GameTick();

			Assert.AreEqual( 6, TotalLayerCount( cam ), "Five camera effects plus one child effect should have registered" );

			var vignetteLayer = FindLayer( cam, Stage.BeforePostProcess, "Vignette" );
			Assert.IsNotNull( vignetteLayer, "Vignette blits in BeforePostProcess" );
			Assert.AreEqual( 5000, vignetteLayer.Order );
			Assert.IsNotNull( vignetteLayer.CommandList );

			var blurLayer = FindLayer( cam, Stage.BeforePostProcess, "Blur" );
			Assert.IsNotNull( blurLayer );
			Assert.AreEqual( 4000, blurLayer.Order );

			var sharpenLayer = FindLayer( cam, Stage.AfterPostProcess, "Sharpen" );
			Assert.IsNotNull( sharpenLayer );
			Assert.AreEqual( 1, sharpenLayer.Order );

			var caLayer = FindLayer( cam, Stage.AfterPostProcess, "ChromaticAberration" );
			Assert.IsNotNull( caLayer );
			Assert.AreEqual( 1000, caLayer.Order );

			var pixelateLayer = FindLayer( cam, Stage.AfterPostProcess, "Pixelate" );
			Assert.IsNotNull( pixelateLayer );
			Assert.AreEqual( 10000, pixelateLayer.Order );

			var grainLayer = FindLayer( cam, Stage.AfterPostProcess, "FilmGrain" );
			Assert.IsNotNull( grainLayer, "Effects on descendant GameObjects register too" );
			Assert.AreEqual( 200, grainLayer.Order );

			Assert.IsNull( FindLayer( cam, Stage.AfterPostProcess, "ColorAdjustments" ), "Effects on unrelated GameObjects do not register" );

			sharpen.Enabled = false;
			scene.GameTick();

			Assert.AreEqual( 5, TotalLayerCount( cam ), "Disabled effects should drop out on the next tick" );
			Assert.IsNull( FindLayer( cam, Stage.AfterPostProcess, "Sharpen" ) );

			cam.EnablePostProcessing = false;
			scene.GameTick();

			Assert.AreEqual( 0, TotalLayerCount( cam ), "Disabling camera post processing should clear all layers" );

			cam.EnablePostProcessing = true;
			scene.GameTick();

			Assert.AreEqual( 5, TotalLayerCount( cam ), "Re-enabling should rebuild the layers" );

			PostProcessSystem.EnablePostProcess = false;
			scene.GameTick();

			Assert.AreEqual( 5, TotalLayerCount( cam ), "The global convar early-outs before the clear, so the previous layers persist untouched" );
			Assert.IsNotNull( FindLayer( cam, Stage.BeforePostProcess, "Vignette" ) );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
		}
	}

	/// <summary>
	/// Clicks the switches on a menu-style volume while the camera has its own depth of field.
	/// The camera rebuilds the blur and debug passes from the volume's settings.
	/// </summary>
	[TestMethod]
	public void VolumeSwitchesOverrideCameraDepthOfField()
	{
		var oldEnable = PostProcessSystem.EnablePostProcess;
		var oldQuality = DepthOfField.Quality;
		PostProcessSystem.EnablePostProcess = true;
		DepthOfField.Quality = 3;

		try
		{
			var scene = new Scene();
			using var scope = scene.Push();
			var camera = scene.CreateObject().AddComponent<CameraComponent>();
			var cameraEffect = camera.GameObject.AddComponent<DepthOfField>();
			cameraEffect.BackBlur = false;

			var volume = scene.CreateObject().AddComponent<PostProcessVolume>();
			volume.SceneVolume = new SceneVolume { Type = SceneVolume.VolumeTypes.Infinite };
			var effect = volume.GameObject.AddComponent<DepthOfField>();
			var properties = Game.TypeLibrary.GetSerializedObject( effect );

			void Click( string name )
			{
				var toggle = new SwitchControl { Property = properties.GetProperty( name ) };
				toggle.DispatchEventImmediate( new MousePanelEvent( "onmousedown", toggle, "mouseleft" ) );
				toggle.Delete( true );
			}

			int CommandCount()
			{
				scene.GameTick();
				return FindLayer( camera, Stage.AfterTransparent, "Dof" )?.CommandList.GetCheckpoint() ?? 0;
			}

			var backBlur = CommandCount();
			Assert.IsTrue( backBlur > 0 );

			Click( nameof( DepthOfField.BackBlur ) );
			Assert.AreEqual( 0, CommandCount() );

			Click( nameof( DepthOfField.FrontBlur ) );
			var frontBlur = CommandCount();
			Assert.IsTrue( frontBlur > 0 );

			Click( nameof( DepthOfField.DebugView ) );
			var frontDebug = CommandCount();
			Assert.IsTrue( frontDebug > 0 && frontDebug < frontBlur, "Debug View replaces the blur passes with a blit" );

			Click( nameof( DepthOfField.BackBlur ) );
			Assert.IsTrue( CommandCount() > frontDebug, "Both debug layers are drawn" );

			volume.BlendWeight = 0.49f;
			Assert.AreEqual( 0, CommandCount() );

			volume.BlendWeight = 0.5f;
			Assert.IsTrue( CommandCount() > frontDebug );

			if ( Graphics.IsAvailable )
			{
				camera.BackgroundColor = Color.Red;
				camera.ZFar = 32000;
				using var target = Texture.CreateRenderTarget().WithSize( 64, 64 ).Create( "Depth of field switches" );

				Color32 RenderCenter()
				{
					scene.GameTick();
					scene.PreRender();
					Assert.IsTrue( camera.RenderToTexture( target, new ViewSetup { EnablePostprocessing = true } ) );
					Graphics.FlushGPU();
					return target.GetPixels()[32 * 64 + 32];
				}

				var debug = RenderCenter();
				Assert.IsTrue( debug.r > 100 && Math.Abs( debug.r - debug.g ) < 5 && Math.Abs( debug.r - debug.b ) < 5,
					$"The far background should show the grayscale debug mask. Got {debug}." );

				Click( nameof( DepthOfField.DebugView ) );
				var blurred = RenderCenter();
				Assert.IsTrue( blurred.r > blurred.g + 50 && blurred.r > blurred.b + 50,
					$"Turning off Debug View should restore the red background. Got {blurred}." );
			}
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
			DepthOfField.Quality = oldQuality;
		}
	}

	/// <summary>
	/// Disabling DepthOfField disposes its tile buffers while the camera still holds this frame's layer (until its next
	/// build): the layer's command list is emptied with them, so the frame doesn't run it against disposed buffers.
	/// </summary>
	[TestMethod]
	public void DisabledDepthOfFieldLeavesNothingQueued()
	{
		var oldEnable = PostProcessSystem.EnablePostProcess;
		var oldDofQuality = DepthOfField.Quality;
		PostProcessSystem.EnablePostProcess = true;
		DepthOfField.Quality = 3;

		try
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var camGo = scene.CreateObject();
			var cam = camGo.Components.Create<CameraComponent>();
			var dof = camGo.Components.Create<DepthOfField>();
			scene.GameTick();

			var layer = FindLayer( cam, Stage.AfterTransparent, "Dof" );
			Assert.IsNotNull( layer );
			Assert.IsTrue( layer.CommandList.GetCheckpoint() > 0, "the layer's list holds this frame's commands" );

			dof.Enabled = false;
			Assert.AreSame( layer, FindLayer( cam, Stage.AfterTransparent, "Dof" ), "the camera keeps the layer until its next build" );
			Assert.AreEqual( 0, layer.CommandList.GetCheckpoint(), "nothing left to run against the disposed buffers" );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
			DepthOfField.Quality = oldDofQuality;
		}
	}

	/// <summary>
	/// The compute-based effects also register through the same pipeline at their pinned
	/// stages: AmbientOcclusion right after the depth prepass, DepthOfField after
	/// transparents, Bloom before post process and ColorGrading after. Tonemapping both
	/// blits in the dedicated Tonemapping stage and writes the camera's AutoExposure setup
	/// during the build, the only externally visible side effect of a post process build.
	/// Quality convars gate AO and DoF entirely.
	/// </summary>
	[TestMethod]
	public void ComputeEffectsRegisterLayersAndDriveAutoExposure()
	{
		var oldEnable = PostProcessSystem.EnablePostProcess;
		var oldAoQuality = AmbientOcclusion.UserQuality;
		var oldDofQuality = DepthOfField.Quality;
		var oldBloom = Bloom.UserEnabled;

		PostProcessSystem.EnablePostProcess = true;
		AmbientOcclusion.UserQuality = 3;
		DepthOfField.Quality = 3;
		Bloom.UserEnabled = true;

		try
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var camGo = scene.CreateObject();
			var cam = camGo.Components.Create<CameraComponent>();

			camGo.Components.Create<AmbientOcclusion>();
			camGo.Components.Create<DepthOfField>();
			camGo.Components.Create<Bloom>();
			camGo.Components.Create<ColorGrading>().GradingMethod = ColorGrading.GradingType.TemperatureControl;

			var tonemap = camGo.Components.Create<Tonemapping>();
			tonemap.AutoExposureEnabled = true;
			tonemap.ExposureCompensation = 1.5f;
			tonemap.MinimumExposure = 0.5f;
			tonemap.MaximumExposure = 2.5f;
			tonemap.Rate = 4.0f;

			scene.GameTick();

			var aoLayer = FindLayer( cam, Stage.AfterDepthPrepass, "Ambient Occlusion" );
			Assert.IsNotNull( aoLayer, "AO registers after the depth prepass" );
			Assert.AreEqual( 0, aoLayer.Order );

			var dofLayer = FindLayer( cam, Stage.AfterTransparent, "Dof" );
			Assert.IsNotNull( dofLayer, "DoF registers after transparents" );
			Assert.AreEqual( 100, dofLayer.Order );
			Assert.AreEqual( StageInputs.Color | StageInputs.Depth, dofLayer.CommandList.Inputs );

			var bloomLayer = FindLayer( cam, Stage.BeforePostProcess, "Bloom" );
			Assert.IsNotNull( bloomLayer );
			Assert.AreEqual( 100, bloomLayer.Order );

			var gradingLayer = FindLayer( cam, Stage.AfterPostProcess, "ColorGrading" );
			Assert.IsNotNull( gradingLayer );
			Assert.AreEqual( 4000, gradingLayer.Order );

			var tonemapLayer = FindLayer( cam, Stage.Tonemapping, "Tonemapping" );
			Assert.IsNotNull( tonemapLayer, "Tonemapping blits in its dedicated stage" );
			Assert.AreEqual( 0, tonemapLayer.Order );

			Assert.IsTrue( cam.AutoExposure.Enabled, "Tonemapping should enable the camera's auto exposure" );
			Assert.AreEqual( 1.5f, cam.AutoExposure.Compensation, 0.001f );
			Assert.AreEqual( 0.5f, cam.AutoExposure.MinimumExposure, 0.001f );
			Assert.AreEqual( 2.5f, cam.AutoExposure.MaximumExposure, 0.001f );
			Assert.AreEqual( 4.0f, cam.AutoExposure.Rate, 0.001f );

			tonemap.AutoExposureEnabled = false;
			scene.GameTick();

			Assert.IsFalse( cam.AutoExposure.Enabled, "Tonemapping should write the disabled flag through too" );

			AmbientOcclusion.UserQuality = 0;
			scene.GameTick();

			Assert.IsNull( FindLayer( cam, Stage.AfterDepthPrepass, "Ambient Occlusion" ), "AO quality 0 skips the effect entirely" );

			DepthOfField.Quality = 0;
			scene.GameTick();

			Assert.IsNull( FindLayer( cam, Stage.AfterTransparent, "Dof" ), "DoF quality 0 skips the effect entirely" );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
			AmbientOcclusion.UserQuality = oldAoQuality;
			DepthOfField.Quality = oldDofQuality;
			Bloom.UserEnabled = oldBloom;
		}
	}

	/// <summary>
	/// Every screen effect early-outs from Render when its strength is zero, leaving no
	/// layer at all on the camera. Bumping a single intensity registers exactly that one
	/// layer, and Vignette additionally gates on the blended color's alpha - a fully
	/// transparent vignette color skips the blit even with a non-zero intensity.
	/// </summary>
	[TestMethod]
	public void ZeroStrengthEffectsSkipLayerRegistration()
	{
		var oldEnable = PostProcessSystem.EnablePostProcess;
		var oldBloom = Bloom.UserEnabled;

		PostProcessSystem.EnablePostProcess = true;
		Bloom.UserEnabled = true;

		try
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var camGo = scene.CreateObject();
			var cam = camGo.Components.Create<CameraComponent>();

			var blur = camGo.Components.Create<Blur>();
			blur.Size = 0.0f;

			var vignette = camGo.Components.Create<Vignette>();
			vignette.Intensity = 0.0f;

			var sharpen = camGo.Components.Create<Sharpen>();
			sharpen.Scale = 0.0f;

			var pixelate = camGo.Components.Create<Pixelate>();
			pixelate.Scale = 0.0f;

			var grain = camGo.Components.Create<FilmGrain>();
			grain.Intensity = 0.0f;

			var ca = camGo.Components.Create<ChromaticAberration>();
			ca.Scale = 0.0f;

			var bloom = camGo.Components.Create<Bloom>();
			bloom.Strength = 0.0f;

			var grading = camGo.Components.Create<ColorGrading>();
			grading.BlendFactor = 0.0f;

			var motion = camGo.Components.Create<MotionBlur>();
			motion.Scale = 0.0f;

			scene.GameTick();

			Assert.AreEqual( 0, TotalLayerCount( cam ), "All zero-strength effects should early out without registering layers" );

			vignette.Intensity = 0.5f;
			scene.GameTick();

			Assert.AreEqual( 1, TotalLayerCount( cam ), "Only the vignette should have registered" );
			Assert.IsNotNull( FindLayer( cam, Stage.BeforePostProcess, "Vignette" ) );

			vignette.Color = Color.Transparent;
			scene.GameTick();

			Assert.AreEqual( 0, TotalLayerCount( cam ), "A fully transparent vignette color skips the blit despite the intensity" );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
			Bloom.UserEnabled = oldBloom;
		}
	}

	/// <summary>
	/// A full-weight volume can turn Bloom on or off even when the camera has its own Bloom.
	/// With graphics available, also verify the composite mode sent to the shader.
	/// </summary>
	[TestMethod]
	public void VolumeOverridesCameraBloom()
	{
		var oldEnable = PostProcessSystem.EnablePostProcess;
		var oldBloom = Bloom.UserEnabled;
		PostProcessSystem.EnablePostProcess = true;
		Bloom.UserEnabled = true;
		try
		{
			var scene = new Scene();
			using var scope = scene.Push();
			var camera = scene.CreateObject().AddComponent<CameraComponent>();
			var cameraBloom = camera.GameObject.AddComponent<Bloom>();
			cameraBloom.Strength = 0;

			var volume = scene.CreateObject().AddComponent<PostProcessVolume>();
			volume.SceneVolume = new SceneVolume { Type = SceneVolume.VolumeTypes.Infinite };
			var bloom = volume.GameObject.AddComponent<Bloom>();
			bloom.Mode = SceneCamera.BloomAccessor.BloomMode.Blur;

			scene.GameTick();
			var layer = FindLayer( camera, Stage.BeforePostProcess, "Bloom" );
			Assert.IsNotNull( layer );

			if ( Graphics.IsAvailable )
			{
				int mode = -1;
				layer.CommandList.AddAction( () => mode = Graphics.Attributes.GetInt( "CompositeMode" ) );
				using var target = Texture.CreateRenderTarget().WithSize( 128, 128 ).Create( "Bloom volume test" );
				scene.PreRender();
				Assert.IsTrue( camera.RenderToTexture( target, new ViewSetup { EnablePostprocessing = true } ) );
				Graphics.FlushGPU();
				Assert.AreEqual( (int)bloom.Mode, mode );
			}

			cameraBloom.Strength = 1;
			bloom.Strength = 0;
			scene.GameTick();
			Assert.IsNull( FindLayer( camera, Stage.BeforePostProcess, "Bloom" ) );

			volume.GameObject.Enabled = false;
			scene.GameTick();
			Assert.IsNotNull( FindLayer( camera, Stage.BeforePostProcess, "Bloom" ) );
		}
		finally
		{
			Bloom.UserEnabled = oldBloom;
			PostProcessSystem.EnablePostProcess = oldEnable;
		}
	}

	/// <summary>
	/// The Highlight camera effect only registers a command list while at least one
	/// HighlightOutline exists in the scene. HighlightOutline.GetOutlineTargets returns the
	/// enabled renderers on itself and its descendants by default; with OverrideTargets on
	/// it returns the manual Targets list, treating null as empty.
	/// </summary>
	[TestMethod]
	public void HighlightRegistersOnlyWithOutlines()
	{
		var oldEnable = PostProcessSystem.EnablePostProcess;
		PostProcessSystem.EnablePostProcess = true;

		try
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var camGo = scene.CreateObject();
			var cam = camGo.Components.Create<CameraComponent>();
			camGo.Components.Create<Highlight>();

			scene.GameTick();

			Assert.IsNull( FindLayer( cam, Stage.AfterTransparent, "Highlight" ), "No outlines in the scene means no highlight pass" );

			var outlineGo = scene.CreateObject();
			var mr = outlineGo.Components.Create<ModelRenderer>();
			var outline = outlineGo.Components.Create<HighlightOutline>();

			Assert.IsTrue( outline.GetOutlineTargets().Contains( mr ), "Default targets are the renderers on self and descendants" );

			scene.GameTick();

			var layer = FindLayer( cam, Stage.AfterTransparent, "Highlight" );
			Assert.IsNotNull( layer, "An outline in the scene should register the highlight pass" );
			Assert.AreEqual( 1000, layer.Order );

			outline.OverrideTargets = true;

			Assert.IsFalse( outline.GetOutlineTargets().Any(), "Manual targets with a null list resolve to empty" );

			outline.Targets = new List<Renderer> { mr };

			Assert.IsTrue( outline.GetOutlineTargets().SequenceEqual( new Renderer[] { mr } ), "Manual targets return exactly the list" );

			outline.Enabled = false;
			scene.GameTick();

			Assert.IsNull( FindLayer( cam, Stage.AfterTransparent, "Highlight" ), "Disabling the only outline removes the highlight pass" );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
		}
	}

	/// <summary>
	/// PostProcessVolume.GetWeight is pure math over the volume shape: the weight ramps
	/// from zero at the edge to BlendWeight once the point is BlendDistance inside, using
	/// the unsigned edge distance - so a point OUTSIDE the box at the same distance gets
	/// the same weight (only volume containment via the volume system keeps that from
	/// mattering in practice). A nonpositive BlendDistance uses the full BlendWeight for
	/// a hard edge, infinite volumes always return BlendWeight, and
	/// the volume transform offsets the test position. The VolumeSystem lookup only finds
	/// volumes that contain the queried position.
	/// </summary>
	[TestMethod]
	public void VolumeWeightMath()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var volume = go.Components.Create<PostProcessVolume>();

		// Default volume is a 100 unit box (+-50) with BlendDistance 50 and BlendWeight 1
		Assert.IsFalse( volume.IsInfinite );
		Assert.AreEqual( 1.0f, volume.GetWeight( Vector3.Zero ), 0.001f, "The box centre is 50 units from the edge, a full blend distance" );
		Assert.AreEqual( 0.2f, volume.GetWeight( new Vector3( 40, 0, 0 ) ), 0.001f, "10 units inside the edge is a fifth of the blend distance" );
		Assert.AreEqual( 0.2f, volume.GetWeight( new Vector3( 60, 0, 0 ) ), 0.001f, "The edge distance is unsigned - 10 units outside weighs the same as 10 units inside" );

		volume.BlendWeight = 0.5f;
		Assert.AreEqual( 0.5f, volume.GetWeight( Vector3.Zero ), 0.001f, "BlendWeight caps the fully blended weight" );

		volume.BlendDistance = 200.0f;
		Assert.AreEqual( 0.125f, volume.GetWeight( Vector3.Zero ), 0.001f, "A blend distance larger than the box means even the centre is partially blended" );

		volume.BlendDistance = 0.0f;
		Assert.AreEqual( 0.5f, volume.GetWeight( Vector3.Zero ), 0.001f, "Zero blend distance applies the full authored weight" );
		Assert.AreEqual( 0.5f, volume.GetWeight( new Vector3( 49.99f, 0, 0 ) ), 0.001f, "A hard edge does not fade just inside the boundary" );

		volume.BlendDistance = -10.0f;
		Assert.AreEqual( 0.5f, volume.GetWeight( Vector3.Zero ), 0.001f, "Negative blend distance also uses a hard edge" );

		volume.BlendDistance = 50.0f;
		volume.BlendWeight = 0.75f;

		var sv = volume.SceneVolume;
		sv.Type = SceneVolume.VolumeTypes.Infinite;
		volume.SceneVolume = sv;

		Assert.IsTrue( volume.IsInfinite );
		Assert.AreEqual( 0.75f, volume.GetWeight( new Vector3( 99999, 0, 0 ) ), 0.001f, "Infinite volumes return BlendWeight everywhere" );

		sv.Type = SceneVolume.VolumeTypes.Box;
		volume.SceneVolume = sv;
		go.WorldPosition = new Vector3( 1000, 0, 0 );

		var volumeSystem = scene.GetSystem<VolumeSystem>();
		Assert.IsNotNull( volumeSystem, "The volume system is a standard scene system" );
		Assert.IsFalse( volumeSystem.FindAll<PostProcessVolume>( Vector3.Zero ).Contains( volume ), "The moved volume no longer contains the origin" );
		Assert.IsTrue( volumeSystem.FindAll<PostProcessVolume>( new Vector3( 1000, 0, 0 ) ).Contains( volume ), "The volume contains its new centre" );
		Assert.AreEqual( 0.75f, volume.GetWeight( new Vector3( 1000, 0, 0 ) ), 0.001f, "GetWeight follows the volume's world transform" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// During the per-tick camera update, effects on the camera contribute with weight one
	/// and effects inside post process volumes contribute with the volume's positional
	/// weight, folded together by GetWeighted's sequential lerp. Pinned through Tonemapping's
	/// auto exposure write: an infinite volume with BlendWeight 0.25 pulls each exposure
	/// value a quarter of the way from the camera's value to the volume's value, while the
	/// non-lerped AutoExposureEnabled flag comes from the first (camera) effect only. A box
	/// volume that doesn't contain the camera contributes nothing until the camera's
	/// PostProcessAnchor is placed inside it.
	/// </summary>
	[TestMethod]
	public void VolumeEffectsBlendIntoCameraExposure()
	{
		var oldEnable = PostProcessSystem.EnablePostProcess;
		PostProcessSystem.EnablePostProcess = true;

		try
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var camGo = scene.CreateObject();
			var cam = camGo.Components.Create<CameraComponent>();

			var camTonemap = camGo.Components.Create<Tonemapping>();
			camTonemap.AutoExposureEnabled = true;
			camTonemap.ExposureCompensation = 1.0f;
			// MinimumExposure 1, MaximumExposure 3, Rate 1 stay at their defaults

			var volumeGo = scene.CreateObject();
			var volume = volumeGo.Components.Create<PostProcessVolume>();
			volume.BlendWeight = 0.25f;

			var sv = volume.SceneVolume;
			sv.Type = SceneVolume.VolumeTypes.Infinite;
			volume.SceneVolume = sv;

			var volTonemap = volumeGo.Components.Create<Tonemapping>();
			volTonemap.AutoExposureEnabled = false;
			volTonemap.ExposureCompensation = 5.0f;
			volTonemap.MinimumExposure = 3.0f;
			volTonemap.MaximumExposure = 7.0f;
			volTonemap.Rate = 5.0f;

			scene.GameTick();

			Assert.AreEqual( 2.0f, cam.AutoExposure.Compensation, 0.001f, "lerp( lerp( 0, 1, 1 ), 5, 0.25 ) = 2" );
			Assert.AreEqual( 1.5f, cam.AutoExposure.MinimumExposure, 0.001f, "lerp( 1, 3, 0.25 ) = 1.5" );
			Assert.AreEqual( 4.0f, cam.AutoExposure.MaximumExposure, 0.001f, "lerp( 3, 7, 0.25 ) = 4" );
			Assert.AreEqual( 2.0f, cam.AutoExposure.Rate, 0.001f, "lerp( 1, 5, 0.25 ) = 2" );
			Assert.IsTrue( cam.AutoExposure.Enabled, "The enable flag is taken from the first (camera) effect, not blended" );

			cam.EnablePostProcessVolumes = false;
			scene.GameTick();
			Assert.AreEqual( 1.0f, cam.AutoExposure.Compensation, 0.001f, "The camera keeps its own effects when it ignores volumes" );
			cam.EnablePostProcessVolumes = true;

			// Shrink the volume to the default box at the origin and move the camera away
			sv.Type = SceneVolume.VolumeTypes.Box;
			volume.SceneVolume = sv;
			camGo.WorldPosition = new Vector3( 5000, 0, 0 );

			scene.GameTick();

			Assert.AreEqual( 1.0f, cam.AutoExposure.Compensation, 0.001f, "A volume that doesn't contain the camera contributes nothing" );
			Assert.AreEqual( 1.0f, cam.AutoExposure.MinimumExposure, 0.001f );
			Assert.AreEqual( 3.0f, cam.AutoExposure.MaximumExposure, 0.001f );
			Assert.AreEqual( 1.0f, cam.AutoExposure.Rate, 0.001f );

			// Anchor the volume query at the origin while the camera stays away
			var anchorGo = scene.CreateObject();
			cam.PostProcessAnchor = anchorGo;

			scene.GameTick();

			Assert.AreEqual( 2.0f, cam.AutoExposure.Compensation, 0.001f, "The PostProcessAnchor position drives volume lookup instead of the camera position" );

			volume.BlendDistance = 0;
			anchorGo.WorldPosition = new Vector3( 49.99f, 0, 0 );
			scene.GameTick();

			Assert.AreEqual( 2.0f, cam.AutoExposure.Compensation, 0.001f, "Zero blend distance applies the full authored weight just inside the volume" );

			anchorGo.WorldPosition = new Vector3( 50.01f, 0, 0 );
			scene.GameTick();

			Assert.AreEqual( 1.0f, cam.AutoExposure.Compensation, 0.001f, "A hard-edged volume contributes nothing just outside" );

			anchorGo.WorldPosition = Vector3.Zero;
			volume.BlendWeight = 0;
			scene.GameTick();

			Assert.AreEqual( 1.0f, cam.AutoExposure.Compensation, 0.001f, "Zero blend weight still disables a hard-edged volume" );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
		}
	}

	/// <summary>
	/// Volumes are applied in ascending priority order and GetWeighted lerps sequentially,
	/// so with full blend weights the highest priority volume's value wins outright.
	/// Swapping the priorities flips the winner on the next tick.
	/// </summary>
	[TestMethod]
	public void VolumePriorityOrdersBlending()
	{
		var oldEnable = PostProcessSystem.EnablePostProcess;
		PostProcessSystem.EnablePostProcess = true;

		try
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var camGo = scene.CreateObject();
			var cam = camGo.Components.Create<CameraComponent>();

			var goA = scene.CreateObject();
			var volA = goA.Components.Create<PostProcessVolume>();
			volA.Priority = 0;
			var svA = volA.SceneVolume;
			svA.Type = SceneVolume.VolumeTypes.Infinite;
			volA.SceneVolume = svA;
			var tmA = goA.Components.Create<Tonemapping>();
			tmA.ExposureCompensation = 10.0f;

			var goB = scene.CreateObject();
			var volB = goB.Components.Create<PostProcessVolume>();
			volB.Priority = 5;
			var svB = volB.SceneVolume;
			svB.Type = SceneVolume.VolumeTypes.Infinite;
			volB.SceneVolume = svB;
			var tmB = goB.Components.Create<Tonemapping>();
			tmB.ExposureCompensation = 20.0f;

			scene.GameTick();

			Assert.AreEqual( 20.0f, cam.AutoExposure.Compensation, 0.001f, "The higher priority volume is applied last and overrides at full weight" );

			volA.Priority = 10;
			scene.GameTick();

			Assert.AreEqual( 10.0f, cam.AutoExposure.Compensation, 0.001f, "Raising the other volume's priority flips the winner" );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
		}
	}

	/// <summary>
	/// An effect that lives only inside a volume - with nothing on the camera - still
	/// registers its command list on the camera when the volume contains it, using the
	/// volume weight as its blend. Dropping the volume's BlendWeight to zero zeroes the
	/// weighted intensity, which makes the effect early-out and unregister.
	/// </summary>
	[TestMethod]
	public void VolumeOnlyEffectRegistersOnCamera()
	{
		var oldEnable = PostProcessSystem.EnablePostProcess;
		PostProcessSystem.EnablePostProcess = true;

		try
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var camGo = scene.CreateObject();
			var cam = camGo.Components.Create<CameraComponent>();

			var volumeGo = scene.CreateObject();
			var volume = volumeGo.Components.Create<PostProcessVolume>();
			var sv = volume.SceneVolume;
			sv.Type = SceneVolume.VolumeTypes.Infinite;
			volume.SceneVolume = sv;

			volumeGo.Components.Create<Vignette>();

			scene.GameTick();

			Assert.IsNotNull( FindLayer( cam, Stage.BeforePostProcess, "Vignette" ), "A volume-only effect registers on the camera through the volume" );

			volume.BlendWeight = 0.0f;
			scene.GameTick();

			Assert.IsNull( FindLayer( cam, Stage.BeforePostProcess, "Vignette" ), "Zero volume weight zeroes the blended intensity and the effect early-outs" );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
		}
	}

	/// <summary>
	/// BasePostProcess.Build can be driven directly with a crafted context to pin
	/// GetWeighted's math without ticking: the value starts at the default and is lerped
	/// towards each weighted effect in turn - weights 0.6 then 0.5 over compensations 1
	/// and 3 give lerp( lerp( 0, 1, 0.6 ), 3, 0.5 ) = 1.8 - and the build inserts the
	/// Tonemapping layer on the context camera. Outside of a build the context is cleared,
	/// so calling Render directly throws the "Should only be called during build" guard.
	/// </summary>
	[TestMethod]
	public void WeightedBuildMathAndContextGuard()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var camGo = scene.CreateObject();
		var cam = camGo.Components.Create<CameraComponent>();

		var goA = scene.CreateObject();
		var tmA = goA.Components.Create<Tonemapping>();
		tmA.ExposureCompensation = 1.0f;

		var goB = scene.CreateObject();
		var tmB = goB.Components.Create<Tonemapping>();
		tmB.ExposureCompensation = 3.0f;

		var ctx = new PostProcessContext
		{
			Camera = cam,
			Components = new WeightedEffect[]
			{
				new WeightedEffect { Effect = tmA, Weight = 0.6f },
				new WeightedEffect { Effect = tmB, Weight = 0.5f },
			}
		};

		tmA.Build( ctx );

		Assert.AreEqual( 1.8f, cam.AutoExposure.Compensation, 0.001f, "lerp( lerp( 0, 1, 0.6 ), 3, 0.5 ) = 1.8" );
		Assert.AreEqual( 1.0f, cam.AutoExposure.MinimumExposure, 0.001f, "Identical values are unchanged by the weighted lerp" );
		Assert.AreEqual( 3.0f, cam.AutoExposure.MaximumExposure, 0.001f );

		var tonemapLayer = FindLayer( cam, Stage.Tonemapping, "Tonemapping" );
		Assert.IsNotNull( tonemapLayer, "A direct build inserts the layer on the context camera" );

		Assert.ThrowsException<System.Exception>( () => tmA.Render(), "After the build the context is cleared and Render must throw" );

		var vignette = goA.Components.Create<Vignette>();
		Assert.ThrowsException<System.Exception>( () => vignette.Render(), "Render outside of any build throws the context guard" );
	}

	/// <summary>
	/// The standard per-pixel effects next to each other in a stage's order fold into one uber post pass: the run's first
	/// layer holds one command list with every effect's bit and parameters, the rest none. A game's own effect between two
	/// of them splits the run there, and an effect that reads its neighbours (chromatic aberration, pixelate) starts one.
	/// </summary>
	[TestMethod]
	public void StandardEffectsFoldIntoUberPostRuns()
	{
		var oldEnable = PostProcessSystem.EnablePostProcess;
		PostProcessSystem.EnablePostProcess = true;

		try
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var camGo = scene.CreateObject();
			var cam = camGo.Components.Create<CameraComponent>();

			camGo.Components.Create<Sharpen>();
			camGo.Components.Create<FilmGrain>();
			camGo.Components.Create<ChromaticAberration>();
			var adjust = camGo.Components.Create<ColorAdjustments>();
			adjust.Saturation = 1.5f;
			var grading = camGo.Components.Create<ColorGrading>();
			grading.GradingMethod = ColorGrading.GradingType.TemperatureControl;
			grading.ColorSpace = ColorGrading.ColorSpaceEnum.HSV;
			camGo.Components.Create<Pixelate>();

			scene.GameTick();

			static int Effects( PostProcessLayer layer ) => layer.UberAttributes.GetInt( "UberEffects" );

			var sharpen = FindLayer( cam, Stage.AfterPostProcess, "Sharpen" );
			var grain = FindLayer( cam, Stage.AfterPostProcess, "FilmGrain" );
			var ca = FindLayer( cam, Stage.AfterPostProcess, "ChromaticAberration" );
			var adjustLayer = FindLayer( cam, Stage.AfterPostProcess, "ColorAdjustments" );
			var gradingLayer = FindLayer( cam, Stage.AfterPostProcess, "ColorGrading" );
			var pixelate = FindLayer( cam, Stage.AfterPostProcess, "Pixelate" );

			Assert.IsNotNull( sharpen.CommandList, "Sharpen starts the first run" );
			Assert.IsNull( grain.CommandList, "Film grain is drawn by sharpen's pass" );
			Assert.AreEqual( (int)(UberPostEffect.Sharpen | UberPostEffect.FilmGrain), Effects( sharpen ) );
			Assert.AreEqual( 0.1f, sharpen.UberAttributes.GetFloat( "GrainIntensity" ), 0.0001f, "The run's parameters are together" );

			Assert.IsNotNull( ca.CommandList, "Chromatic aberration reads its neighbours, so starts a run" );
			Assert.IsNull( adjustLayer.CommandList );
			Assert.IsNull( gradingLayer.CommandList );
			Assert.AreEqual( (int)(UberPostEffect.ChromaticAberration | UberPostEffect.ColorAdjustments | UberPostEffect.ColorGrading), Effects( ca ) );
			Assert.AreEqual( 1.5f, ca.UberAttributes.GetFloat( "ColorSaturation" ), 0.0001f );
			Assert.AreEqual( 1 + 4 * 2, ca.UberAttributes.GetInt( "UberGrading" ), "Grading's method and colour space" );

			Assert.IsNotNull( pixelate.CommandList );
			Assert.AreEqual( (int)UberPostEffect.Pixelate, Effects( pixelate ) );

			// A game's own effect between chromatic aberration and the colour adjustments splits that run there
			var custom = camGo.Components.Create<CustomAfterPostEffect>();
			custom.Order = 2000;
			scene.GameTick();

			ca = FindLayer( cam, Stage.AfterPostProcess, "ChromaticAberration" );
			adjustLayer = FindLayer( cam, Stage.AfterPostProcess, "ColorAdjustments" );
			gradingLayer = FindLayer( cam, Stage.AfterPostProcess, "ColorGrading" );
			Assert.IsNotNull( FindLayer( cam, Stage.AfterPostProcess, "Custom" ).CommandList );
			Assert.AreEqual( (int)UberPostEffect.ChromaticAberration, Effects( ca ) );
			Assert.IsNotNull( adjustLayer.CommandList, "The colour adjustments start a run after the game's effect" );
			Assert.IsNull( gradingLayer.CommandList );
			Assert.AreEqual( (int)(UberPostEffect.ColorAdjustments | UberPostEffect.ColorGrading), Effects( adjustLayer ) );

			// Drawn in stage order: the runs, with the game's effect between them
			var drawn = cam.PostProcess.Layers[Stage.AfterPostProcess].Where( x => x.CommandList is not null ).Select( x => x.Name ).ToArray();
			CollectionAssert.AreEqual( new[] { "Sharpen", "ChromaticAberration", "Custom", "ColorAdjustments", "Pixelate" }, drawn );

			// The tonemap is the uber pass too, alone in its stage
			var tonemap = camGo.Components.Create<Tonemapping>();
			tonemap.Mode = Tonemapping.TonemappingMode.AgX;
			scene.GameTick();
			var tonemapLayer = FindLayer( cam, Stage.Tonemapping, "Tonemapping" );
			Assert.IsNotNull( tonemapLayer.CommandList );
			Assert.AreEqual( (int)UberPostEffect.Tonemap, Effects( tonemapLayer ) );
			Assert.AreEqual( (int)Tonemapping.TonemappingMode.AgX, tonemapLayer.UberAttributes.GetInt( "UberTonemap" ) );

			// The vignette alone keeps its own pass, a blend over the frame
			camGo.Components.Create<Vignette>();
			scene.GameTick();
			var vignette = FindLayer( cam, Stage.BeforePostProcess, "Vignette" );
			Assert.IsNotNull( vignette.CommandList );
			Assert.IsNull( vignette.UberAttributes, "Not drawn by the uber post pass" );

			// After bloom's composite it's part of that pass, which follows bloom's own commands in its list
			var bloom = camGo.Components.Create<Bloom>();
			scene.GameTick();
			var bloomLayer = FindLayer( cam, Stage.BeforePostProcess, "Bloom" );
			vignette = FindLayer( cam, Stage.BeforePostProcess, "Vignette" );
			Assert.IsNull( vignette.CommandList );
			Assert.AreEqual( (int)(UberPostEffect.Bloom | UberPostEffect.Vignette), Effects( bloomLayer ) );
			Assert.AreSame( bloomLayer.UberPrefix, bloomLayer.CommandList, "Bloom's chain, then the composite and vignette" );

			// Blur between them splits the run: the vignette has its own pass again
			camGo.Components.Create<Blur>();
			scene.GameTick();
			bloomLayer = FindLayer( cam, Stage.BeforePostProcess, "Bloom" );
			vignette = FindLayer( cam, Stage.BeforePostProcess, "Vignette" );
			Assert.AreEqual( (int)UberPostEffect.Bloom, Effects( bloomLayer ) );
			Assert.IsNotNull( vignette.CommandList );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
		}
	}

	/// <summary>
	/// The tonemap is left to the camera's output copy when its run is the last thing to draw in its stage, and the first
	/// run after post processing joins it when nothing draws before it there and it doesn't read pixelate's mips. The
	/// output's draw has both runs' parameters. The view's plan holds what it took.
	/// </summary>
	[TestMethod]
	public void OutputCopyDrawsTheTonemapAndTheFirstRunAfterIt()
	{
		var oldEnable = PostProcessSystem.EnablePostProcess;
		PostProcessSystem.EnablePostProcess = true;

		try
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var camGo = scene.CreateObject();
			var cam = camGo.Components.Create<CameraComponent>();
			var tonemap = camGo.Components.Create<Tonemapping>();
			tonemap.Mode = Tonemapping.TonemappingMode.ACES;
			camGo.Components.Create<ChromaticAberration>();
			var adjust = camGo.Components.Create<ColorAdjustments>();
			adjust.Saturation = 1.5f;
			scene.GameTick();

			var layers = cam.PostProcess;
			var into = RenderAttributes.CreateManaged();
			var plan = new StagePlan();

			// Only the tonemap
			Assert.IsNotNull( plan.OutputTonemap = layers.DeferTonemap( true ) );
			Assert.AreEqual( UberPostEffect.Tonemap, Output( plan, layers, false, into ) );
			Assert.AreEqual( (int)Tonemapping.TonemappingMode.ACES, into.GetInt( "UberTonemap" ) );

			// A volume can replace the camera curve. The output copy must not tonemap it again.
			var volume = scene.CreateObject().Components.Create<PostProcessVolume>();
			volume.SceneVolume = new SceneVolume { Type = SceneVolume.VolumeTypes.Infinite };
			var custom = volume.GameObject.Components.Create<Tonemapping>();
			custom.CurveMaterial = Material.FromShader( "shaders/passes/frame/copytexture.shader" );
			custom.MaximumExposure = 2;
			scene.GameTick();
			Assert.AreEqual( 2f, cam.AutoExposure.MaximumExposure );
			Assert.IsNotNull( FindLayer( cam, Stage.Tonemapping, "Tonemapping" ).CommandList );
			Assert.IsNull( cam.PostProcess.DeferTonemap( true ) );
			volume.GameObject.Destroy();
			scene.GameTick();
			layers = cam.PostProcess;
			Assert.IsNotNull( plan.OutputTonemap = layers.DeferTonemap( true ) );

			// With the first run after it: chromatic aberration and the colour adjustments
			into.Clear();
			Assert.IsNotNull( plan.OutputTonemap = layers.DeferTonemap( true ) );
			var effects = Output( plan, layers, true, into );
			Assert.AreEqual( UberPostEffect.Tonemap | UberPostEffect.ChromaticAberration | UberPostEffect.ColorAdjustments, effects );
			Assert.AreEqual( 1.5f, into.GetFloat( "ColorSaturation" ), 0.0001f, "The run's parameters with the tonemap's" );
			Assert.AreEqual( (int)Tonemapping.TonemappingMode.ACES, into.GetInt( "UberTonemap" ) );

			// Not allowed: the tonemap keeps its pass, and the run can still join a plain copy
			into.Clear();
			Assert.IsNull( plan.OutputTonemap = layers.DeferTonemap( false ) );
			Assert.AreEqual( UberPostEffect.None, Output( plan, layers, false, into ) );
			Assert.AreEqual( UberPostEffect.ChromaticAberration | UberPostEffect.ColorAdjustments, Output( plan, layers, true, into ), "The run joins a plain copy" );

			// A game's effect after the tonemap in its stage reads the tonemapped frame: the tonemap keeps its pass
			var late = camGo.Components.Create<CustomAfterPostEffect>();
			late.Stage = Stage.Tonemapping;
			late.Order = 10;
			scene.GameTick();
			Assert.IsNull( cam.PostProcess.DeferTonemap( true ) );
			late.Destroy();

			// A game's effect first after post processing draws over the copy before the run: the run keeps its pass
			var first = camGo.Components.Create<CustomAfterPostEffect>();
			first.Order = -10;
			scene.GameTick();
			layers = cam.PostProcess;
			into.Clear();
			Assert.IsNotNull( plan.OutputTonemap = layers.DeferTonemap( true ) );
			Assert.AreEqual( UberPostEffect.Tonemap, Output( plan, layers, true, into ) );
			first.Destroy();

			// Pixelate reads the output's mips, so its run can't be drawn from the frame
			camGo.Components.Create<Pixelate>();
			adjust.Destroy();
			cam.Components.Get<ChromaticAberration>().Destroy();
			scene.GameTick();
			layers = cam.PostProcess;
			into.Clear();
			Assert.IsNotNull( plan.OutputTonemap = layers.DeferTonemap( true ) );
			Assert.AreEqual( UberPostEffect.Tonemap, Output( plan, layers, true, into ) );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
		}
	}

	/// <summary>
	/// The render thread drawing a camera's taken layers (planning the output copy, running the stages) leaves their lists
	/// untouched, so the main thread can read them meanwhile: a video export updates the camera mid-frame, whose
	/// <c>WantsDepthNormals</c> enumerates <see cref="PostProcessLayers.Inputs"/> while the scene view's frame draws.
	/// </summary>
	[TestMethod]
	public void DrawingTakenLayersLeavesThemReadableByTheMainThread()
	{
		var oldEnable = PostProcessSystem.EnablePostProcess;
		PostProcessSystem.EnablePostProcess = true;

		try
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var camGo = scene.CreateObject();
			var cam = camGo.Components.Create<CameraComponent>();
			camGo.Components.Create<Tonemapping>().Mode = Tonemapping.TonemappingMode.ACES;
			camGo.Components.Create<ChromaticAberration>();
			camGo.Components.Create<ColorAdjustments>().Saturation = 1.5f;
			scene.GameTick();

			// The frame's extract: what the update built is what the render thread draws
			scene.TakePostProcess();
			var layers = cam.DrawnPostProcess;
			var inputs = layers.Inputs;

			// The main thread part way through reading every stage's layers
			var reading = new List<IEnumerator<PostProcessLayer>>();
			foreach ( var list in layers.Layers.Values )
			{
				IEnumerator<PostProcessLayer> e = list.GetEnumerator();
				Assert.IsTrue( e.MoveNext() );
				reading.Add( e );
			}

			Assert.IsTrue( layers.Layers.ContainsKey( Stage.Tonemapping ) && layers.Layers.ContainsKey( Stage.AfterPostProcess ), "The tonemap's stage and the run after post processing" );

			// The render thread plans the view's output copy and runs the stages, which skip what the copy took
			var plan = new StagePlan();
			Assert.IsNotNull( plan.OutputTonemap = layers.DeferTonemap( true ) );
			Assert.IsNotNull( plan.OutputRun = layers.OutputRun( true ) );
			layers.RenderEarlyPostProcess( Stage.Tonemapping, PostProcessQueue.Graphics );
			layers.OnRenderStage( Stage.Tonemapping, plan );
			layers.OnRenderStage( Stage.AfterPostProcess, plan );

			foreach ( var e in reading )
			{
				while ( e.MoveNext() ) { }
			}

			Assert.AreEqual( inputs, layers.Inputs );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
		}
	}

	// What the output copy draws, with the first AfterPostProcess run when withRun, as a view's plan gives it the layers
	static UberPostEffect Output( StagePlan plan, PostProcessLayers layers, bool withRun, RenderAttributes into )
	{
		plan.OutputRun = layers.OutputRun( withRun );
		return PostProcessLayers.OutputPostProcess( plan, into );
	}

	/// <summary>
	/// The obsolete PostProcess base class manages a raw camera command list instead of
	/// going through the PostProcessSystem: enabling creates a CommandList and adds it to
	/// the camera, OnUpdate resets and refills it once per tick, disabling removes and
	/// nulls it, and re-enabling creates a fresh list instance.
	/// </summary>
	[TestMethod]
	public void LegacyPostProcessCommandListLifecycle()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var cam = go.Components.Create<CameraComponent>();

		var probe = go.Components.Create<LegacyPostProcessProbe>( false );
		probe.CameraRef = cam;
		probe.Enabled = true;

		var first = probe.ActiveCommandList;
		Assert.IsNotNull( first, "Enabling should create the command list" );
		Assert.AreEqual( 0, probe.BuildCount, "UpdateCommandList only runs from OnUpdate" );

		scene.GameTick();
		Assert.AreEqual( 1, probe.BuildCount, "One update per tick" );

		scene.GameTick();
		Assert.AreEqual( 2, probe.BuildCount );

		probe.Enabled = false;
		Assert.IsNull( probe.ActiveCommandList, "Disabling should null the command list" );

		scene.GameTick();
		Assert.AreEqual( 2, probe.BuildCount, "A disabled effect no longer updates" );

		probe.Enabled = true;
		Assert.IsNotNull( probe.ActiveCommandList, "Re-enabling should create a new command list" );
		Assert.AreNotSame( first, probe.ActiveCommandList );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Component json with an old (or missing) __version runs the registered JsonUpgraders
	/// before the properties are applied: Bloom's v1 upgrader remaps the old Threshold range
	/// via t/2+1, and AmbientOcclusion's v1 upgrader throws away the old Radius/Intensity
	/// values so they fall back to the current defaults while untouched keys still apply.
	/// </summary>
	[TestMethod]
	public void JsonUpgradersRewriteOldComponentData()
	{
		// The upgrader method cache is global state that other tests reinitialize with
		// mocked type libraries - reset it to the host's library for determinism.
		JsonUpgrader.UpdateUpgraders( Game.TypeLibrary );

		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();

		var bloom = go.Components.Create<Bloom>( false );
		var bloomJson = Json.ParseToJsonObject( "{\"__type\":\"Bloom\",\"Threshold\":1}" );
		bloom.DeserializeImmediately( bloomJson );

		Assert.AreEqual( 1.5f, bloom.Threshold, 0.001f, "The v1 upgrader remaps the old threshold as t/2 + 1" );

		var ao = go.Components.Create<AmbientOcclusion>( false );
		var aoJson = Json.ParseToJsonObject( "{\"__type\":\"AmbientOcclusion\",\"Radius\":32,\"Intensity\":0.25,\"FalloffRange\":0.5}" );
		ao.DeserializeImmediately( aoJson );

		Assert.AreEqual( 128, ao.Radius, "The v1 upgrader discards the old radius, keeping the default" );
		Assert.AreEqual( 1.0f, ao.Intensity, 0.001f, "The v1 upgrader discards the old intensity, keeping the default" );
		Assert.AreEqual( 0.5f, ao.FalloffRange, 0.001f, "Keys the upgraders don't touch still apply" );

		go.Destroy();
		scene.ProcessDeletes();
	}
}

#pragma warning disable CS0618 // PostProcess is deliberately exercised while it still exists

/// <summary>
/// Minimal concrete implementation of the obsolete PostProcess base class, exposing the
/// protected command list and counting UpdateCommandList calls so the lifecycle test can
/// observe the enable/update/disable behavior.
/// </summary>
class LegacyPostProcessProbe : PostProcess
{
	/// <summary>
	/// How many times the per-update UpdateCommandList hook has run.
	/// </summary>
	public int BuildCount { get; private set; }

	/// <summary>
	/// The protected command list the base class manages, surfaced for assertions.
	/// </summary>
	public CommandList ActiveCommandList => CommandList;

	/// <summary>
	/// The required camera, surfaced so the test can assign it without relying on the
	/// [RequireComponent] machinery resolving test-assembly types.
	/// </summary>
	public CameraComponent CameraRef
	{
		get => Camera;
		set => Camera = value;
	}

	/// <summary>
	/// Counts each rebuild requested by the base class's OnUpdate.
	/// </summary>
	protected override void UpdateCommandList()
	{
		BuildCount++;
	}
}

#pragma warning restore CS0618

/// <summary>
/// A game's own post process effect: a command list of its own at AfterPostProcess, at <see cref="Order"/>.
/// </summary>
public sealed class CustomAfterPostEffect : BasePostProcess<CustomAfterPostEffect>
{
	public int Order { get; set; } = 2000;
	public Stage Stage { get; set; } = Stage.AfterPostProcess;

	readonly CommandList _commandList = new( "Custom" );

	public override void Render() => InsertCommandList( _commandList, Stage, Order, "Custom" );
}
