using NativeEngine;
using System;
using Sandbox.Rendering;

namespace EngineTests;

/// <summary>
/// A view's stage plan on a multisampled frame (a texture camera rendered with four samples, <see cref="BorealisVulkanFrame.TextureRenderSamples"/>):
/// the frame's resolved depth is bound for the stages that read it, and only for them. They draw at BeforePostProcess, a stage
/// of the frame's block; AfterTransparent and AfterViewmodel draw inside the scene, where its depth is always bound.
/// </summary>
[TestClass]
[DoNotParallelize]
public class StagePlanRenderingTests
{
	const int Size = 64;

	sealed class World : IDisposable
	{
		public readonly Scene Scene = new();
		public readonly CameraComponent Camera;
		public readonly Texture Target = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create( "stage plan msaa" );
		readonly IDisposable scope;
		readonly int samples = BorealisVulkanFrame.TextureRenderSamples;

		// The plan the last render ran, as its output's last stage saw it
		public StageStep[] Plan;

		public World()
		{
			scope = Scene.Push();
			BorealisVulkanFrame.TextureRenderSamples = 4;
			Camera = Scene.CreateObject().Components.Create<CameraComponent>();
			Camera.BackgroundColor = Color.Black;
			Camera.ClearFlags = ClearFlags.All;
			Camera.ZNear = 5;
			Camera.ZFar = 4096;
			Camera.FieldOfView = 60;
			Camera.WorldRotation = Rotation.LookAt( Vector3.Forward, Vector3.Up );
			Camera.AutoExposure.Enabled = false;
			Scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;

			var probe = new CommandList( "stage plan probe" );
			probe.AddAction( () => Plan = Camera.SceneCamera.StagePlan?.Snapshot() );
			Camera.AddCommandList( probe, Stage.AfterUI );
		}

		/// <summary>A box of <paramref name="material"/> straight ahead of the camera, filling its view, at <paramref name="distance"/>.</summary>
		public ModelRenderer Box( string material, float distance )
		{
			var box = Scene.CreateObject().Components.Create<ModelRenderer>();
			box.Model = Model.Load( "models/dev/box.vmdl" );
			box.MaterialOverride = Material.Load( material );
			Assert.IsTrue( box.Model.IsValid && box.MaterialOverride.IsValid );
			box.WorldPosition = new Vector3( distance, 0, 0 );
			box.WorldScale = new Vector3( 4 / box.Model.Bounds.Size.x, 4000 / box.Model.Bounds.Size.y, 4000 / box.Model.Bounds.Size.z );
			return box;
		}

		public Color32 Render( bool postProcess = true )
		{
			EngineGlobal.SourceEnginePanelAppFrame();
			Application.FrameCount++;
			Scene.GameTick( 1.0 / 60 );
			Scene.PreRender();
			var setup = new ViewSetup { EnablePostprocessing = postProcess, EnableUI = false, EnableDebugOverlays = false };
			Assert.IsTrue( Camera.RenderToTexture( Target, setup ) );
			Graphics.FlushGPU();
			EngineLoop.DrainFrameEndDisposables();
			RenderTarget.EndOfFrame();
			EngineLoop.RunAsyncTasks();
			return Target.GetPixels()[Size / 2 * Size + Size / 2];
		}

		public StageStep Step( Stage stage )
		{
			Assert.IsNotNull( Plan, "the render ran its stages" );
			foreach ( var step in Plan )
				if ( step.Kind == StageStepKind.Stage && step.Stage == stage ) return step;
			throw new AssertFailedException( $"No {stage} step" );
		}

		public void Dispose()
		{
			BorealisVulkanFrame.TextureRenderSamples = samples;
			Scene.Destroy();
			Target.Dispose();
			scope.Dispose();
		}
	}

	/// <summary>
	/// A list that draws a renderer at BeforePostProcess: its object, behind an opaque wall, stays hidden, because the frame binds
	/// its resolved depth for the stage. Without it (the stage's inputs read as none) the hidden object drew over the wall.
	/// </summary>
	[TestMethod]
	public void ADrawnRendererStaysBehindAnOccluder()
	{
		TestGraphics.Require();
		using var world = new World();
		world.Box( "materials/dev/primary_red.vmat", 200 );
		var hidden = world.Box( "materials/dev/noillum_primary_green.vmat", 400 );
		hidden.GameObject.Tags.Add( "drawn-by-list" );
		world.Camera.RenderExcludeTags.Add( "drawn-by-list" );

		var list = new CommandList( "draw the hidden box" );
		list.DrawRenderer( hidden );
		world.Camera.AddCommandList( list, Stage.BeforePostProcess );

		var binds = BorealisVulkanFrame.FrameDepthBinds;
		var pixel = default( Color32 );
		for ( var i = 0; i < 5; i++ ) pixel = world.Render();
		Assert.IsTrue( pixel.r > pixel.g + 20, $"the wall, not the box behind it: {pixel.r},{pixel.g},{pixel.b}" );
		Assert.IsTrue( BorealisVulkanFrame.FrameDepthBinds > binds, "the frame bound its resolved depth" );
		Assert.IsTrue( (world.Step( Stage.BeforePostProcess ).Inputs & StageInputs.Depth) != 0 );
	}

	/// <summary>
	/// A blit whose material was seen drawing without depth, its prediction now stale (another combo, a shader change): the
	/// plan leaves the frame's depth out, and the draw binds it before it draws, on its first replay.
	/// </summary>
	[TestMethod]
	public void AStalePredictionBindsDepthBeforeTheDraw()
	{
		TestGraphics.Require();
		using var world = new World();
		var material = Material.Load( "materials/dev/primary_red.vmat" );
		MaterialDepthUse.Observe( material, false );

		var list = new CommandList( "blit a depth-tested material" );
		list.DrawQuad( new Rect( 0, 0, 1, 1 ), material, Color.White );
		world.Camera.AddCommandList( list, Stage.BeforePostProcess );

		var late = BorealisVulkanFrame.LateDepthBinds;
		world.Render();
		Assert.AreEqual( StageInputs.None, world.Step( Stage.BeforePostProcess ).Inputs & StageInputs.Depth, "the stale prediction left depth out" );
		Assert.AreEqual( late + 1, BorealisVulkanFrame.LateDepthBinds, "the draw bound the frame's depth itself" );

		// It drew with depth: the next plan binds it up front
		world.Render();
		Assert.AreNotEqual( StageInputs.None, world.Step( Stage.BeforePostProcess ).Inputs & StageInputs.Depth );
		Assert.AreEqual( late + 1, BorealisVulkanFrame.LateDepthBinds );
	}

	/// <summary>
	/// A post processing list where the view turns post processing off doesn't run: the plan shows it not drawing and the
	/// frame doesn't resolve depth for it. With post processing on, the same registration draws and binds depth.
	/// </summary>
	[TestMethod]
	public void AListTheViewSkipsBindsNoDepth()
	{
		TestGraphics.Require();
		using var world = new World();
		var wall = world.Box( "materials/dev/primary_red.vmat", 200 );
		var list = new CommandList( "post processing draw" ) { Flags = CommandList.Flag.PostProcess };
		list.DrawRenderer( wall );
		world.Camera.AddCommandList( list, Stage.BeforePostProcess );

		var binds = BorealisVulkanFrame.FrameDepthBinds;
		world.Render( postProcess: false );
		Assert.IsFalse( world.Step( Stage.BeforePostProcess ).Draws, "the view skips it" );
		Assert.AreEqual( StageInputs.None, world.Step( Stage.BeforePostProcess ).Inputs );
		Assert.AreEqual( binds, BorealisVulkanFrame.FrameDepthBinds, "no depth resolved for a list that doesn't run" );

		world.Render( postProcess: true );
		Assert.IsTrue( world.Step( Stage.BeforePostProcess ).Draws );
		Assert.IsTrue( BorealisVulkanFrame.FrameDepthBinds > binds );
	}

	/// <summary>
	/// What a hook asking for normals gets on Borealis without screen-space reflections: the camera asks
	/// (<c>NeedsDepthNormals</c>), but Borealis makes its forward normals target only for reflections
	/// (<c>ScreenSpaceReflectionsLayer.NormalsFor</c>), so the stage inside the scene that would see it (AfterOpaque) is
	/// given no <c>NormalsGBuffer</c>, and the documented fallback instead: <c>NormalsTextureIndex</c> -1, which
	/// <c>Normals::Sample</c> answers with normals rebuilt from depth.
	/// </summary>
	[TestMethod]
	public void WithoutReflectionsANormalsReadingHookGetsTheFallback()
	{
		TestGraphics.Require();
		var oldRatio = ScreenSpaceReflectionsPass.DownsampleRatio;
		ScreenSpaceReflectionsPass.DownsampleRatio = 0;
		try
		{
			using var world = new World();
			world.Box( "materials/dev/primary_red.vmat", 200 );
			int? index = null;
			Texture normals = null;
			var legacy = new CommandList( "a package's hook" );
			legacy.AddAction( () =>
			{
				index = Graphics.Attributes.GetInt( "NormalsTextureIndex", 12345 );
				normals = Graphics.Attributes.GetTexture( "NormalsGBuffer" );
			} );
			world.Camera.AddCommandList( legacy, Stage.AfterOpaque );

			world.Render();
			Assert.IsTrue( world.Camera.SceneCamera.Attributes.GetBool( "NeedsDepthNormals" ), "the camera asks for normals for it" );
			Assert.IsNull( normals, "no forward normals target without reflections" );
			Assert.AreEqual( -1, index, "the rebuilt-from-depth fallback" );
		}
		finally
		{
			ScreenSpaceReflectionsPass.DownsampleRatio = oldRatio;
		}
	}
}
