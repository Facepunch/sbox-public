using System;
using System.Collections.Generic;
using Sandbox.Rendering;

namespace BorealisTests;

/// <summary>
/// A view's stage plan (<see cref="StagePlan"/>): the order its steps run in, the colour they write, what they read, and what
/// the output copy takes from post processing, which lives in the plan rather than on the recording thread.
/// </summary>
[TestClass]
[DoNotParallelize]
public class StagePlanTests
{
	/// <summary>A camera's stages as the plan asks about them: the camera's post processing layers and lists by stage.</summary>
	sealed class Contents : IStageContents
	{
		public readonly PostProcessLayers Layers = new();
		public readonly Dictionary<Stage, CommandList> Lists = new();

		public bool DrawsAt( Stage stage, StagePlan plan ) => Lists.ContainsKey( stage ) || Layers.DrawsAt( stage, plan );

		public StageInputs InputsAt( Stage stage, StagePlan plan )
			=> Layers.InputsAt( stage, plan ) | (Lists.TryGetValue( stage, out var list ) ? list.Inputs : StageInputs.None);

		public PostProcessLayer DeferredTonemap( bool allowed ) => Layers.DeferTonemap( allowed );

		public PostProcessLayer OutputRun( bool allowed ) => Layers.OutputRun( allowed );
	}

	static readonly StagePlan.OutputSetup Window = new() { Frame = true, UI = true, Encode = true, CopyFits = true };

	static string[] Names( ReadOnlySpan<StageStep> steps )
	{
		var names = new string[steps.Length];
		for ( var i = 0; i < steps.Length; i++ ) names[i] = steps[i].Name;
		return names;
	}

	// The scene's stages, as before Borealis schedules them, then the frame block's
	static void Resolve( StagePlan plan, in StagePlan.FrameSetup setup, IStageContents contents )
	{
		plan.ResolveScene( contents );
		plan.ResolveFrame( setup, contents );
	}

	static StageStep Step( StagePlan plan, Stage stage )
	{
		foreach ( var step in plan.Steps )
			if ( step.Kind == StageStepKind.Stage && step.Stage == stage ) return step;
		throw new AssertFailedException( $"No {stage} step" );
	}

	/// <summary>
	/// A standard effect's layer as <see cref="PostProcessLayers.FoldUberLayers"/> leaves the head of a run: drawing the run's
	/// effects with a list of its own (here one that doesn't run: these tests draw nothing).
	/// </summary>
	static PostProcessLayer Uber( PostProcessLayers layers, Stage stage, UberPostEffect effect )
	{
		var layer = layers.CreateLayer( stage );
		layer.Uber = effect;
		layer.UberRun = effect;
		layer.UberAttributes = RenderAttributes.ForRecording();
		layer.CommandList = new CommandList( effect.ToString() ) { Enabled = false };
		return layer;
	}

	/// <summary>
	/// The order the bridge runs a view's steps in after its scene, as the plan gives them both to it and to the dev tools.
	/// </summary>
	[TestMethod]
	public void StepsRunInTheBridgesOrder()
	{
		var plan = new StagePlan();
		var contents = new Contents();
		Resolve( plan, new StagePlan.FrameSetup { Upscaling = true, Exposure = true }, contents );
		plan.ResolveOutput( Window with { EarlyUI = true, Overlays = true }, contents );

		CollectionAssert.AreEqual( new[]
		{
			"AfterDepthPrepass", "AfterOpaque", "AfterSkybox",
			"AfterTransparent", "AfterViewmodel", "Upscale", "BeforePostProcess", "Exposure", "Tonemapping", "ReactiveMask",
			"OutputCopy", "EarlyUI", "AfterPostProcess", "Overlays", "UI", "AfterUI",
		}, Names( plan.Steps ) );

		foreach ( var step in plan.Steps )
		{
			var section = step.Kind == StageStepKind.Stage && step.Stage <= Stage.AfterViewmodel ? StageSection.Scene
				: Array.IndexOf( Names( plan.Steps ), step.Name ) < Array.IndexOf( Names( plan.Steps ), "OutputCopy" ) ? StageSection.Frame : StageSection.Output;
			Assert.AreEqual( section, step.Section, step.Name );
		}

		// AfterTransparent and AfterViewmodel run inside Borealis's scene, before the translucent viewmodels: never again in
		// the frame block the bridge runs (FrameSteps)
		foreach ( ref readonly var step in plan.FrameSteps )
			Assert.IsFalse( step.Kind == StageStepKind.Stage && step.Stage is Stage.AfterTransparent or Stage.AfterViewmodel, step.Name );

		Assert.AreEqual( StageColour.LinearHdr, Step( plan, Stage.Tonemapping ).Colour );
		Assert.AreEqual( StageColour.Linear, Step( plan, Stage.AfterPostProcess ).Colour, "post processing over an 8-bit output is written through its sRGB view" );
		Assert.AreEqual( StageColour.Gamma, Step( plan, Stage.UI ).Colour );
		Assert.AreEqual( StageColour.Linear, Step( plan, Stage.AfterUI ).Colour );
		Assert.IsFalse( plan.Steps[9].Runs, "the reactive mask's debug view is off" );
	}

	/// <summary>
	/// Each camera stage is drawn in one place on Borealis.Vulkan: the camera's stages inside Borealis's frame
	/// (<see cref="Sandbox.Rendering.Bridge.GpuCameraStages.RendersInsideFrame"/>) are the plan's scene stages, and the frame
	/// block and output the bridge runs from the plan hold none of them, so none runs twice or not at all.
	/// </summary>
	[TestMethod]
	public void SceneStagesAreTheOnesDrawnInsideTheFrame()
	{
		var plan = new StagePlan();
		var contents = new Contents();
		Resolve( plan, new StagePlan.FrameSetup { Upscaling = true, Exposure = true, ReactiveMask = true }, contents );
		plan.ResolveOutput( Window with { EarlyUI = true, Overlays = true }, contents );

		using var stages = new Sandbox.Rendering.Bridge.GpuCameraStages();
		foreach ( var stage in Enum.GetValues<Stage>() )
			Assert.AreEqual( Array.IndexOf( StagePlan.SceneStages, stage ) >= 0, stages.RendersInsideFrame( (Borealis.RenderStage)stage ), stage.ToString() );

		var drawnInside = 0;
		foreach ( var step in plan.Steps )
		{
			if ( step.Kind != StageStepKind.Stage ) continue;
			var inside = stages.RendersInsideFrame( (Borealis.RenderStage)step.Stage );
			Assert.AreEqual( step.Section == StageSection.Scene, inside, step.Name );
			if ( inside ) drawnInside++;
		}

		Assert.AreEqual( StagePlan.SceneStages.Length, drawnInside );
		foreach ( ref readonly var step in plan.FrameSteps )
			Assert.IsFalse( step.Kind == StageStepKind.Stage && stages.RendersInsideFrame( (Borealis.RenderStage)step.Stage ), step.Name );
		foreach ( ref readonly var step in plan.OutputSteps )
			Assert.IsFalse( step.Kind == StageStepKind.Stage && stages.RendersInsideFrame( (Borealis.RenderStage)step.Stage ), step.Name );
	}

	/// <summary>
	/// EarlyUI's migration rule: it keeps drawing where shipped games have always seen it, over the output copy (after bloom,
	/// exposure and the tonemap) and before AfterPostProcess, gamma-encoded; and while it draws, the output copy doesn't take
	/// AfterPostProcess's first run, which must draw over it.
	/// </summary>
	[TestMethod]
	public void EarlyUIDrawsOverTheOutputCopyBeforeAfterPostProcess()
	{
		var contents = new Contents();
		var grade = Uber( contents.Layers, Stage.AfterPostProcess, UberPostEffect.ColorAdjustments );
		contents.Lists[Stage.EarlyUI] = new CommandList( "early ui" );

		var plan = new StagePlan();
		Resolve( plan, default, contents );
		plan.ResolveOutput( Window with { EarlyUI = true }, contents );

		var names = Names( plan.Steps );
		Assert.IsTrue( Array.IndexOf( names, "Tonemapping" ) < Array.IndexOf( names, "OutputCopy" ) );
		Assert.AreEqual( Array.IndexOf( names, "OutputCopy" ) + 1, Array.IndexOf( names, "EarlyUI" ), "EarlyUI draws right over the output copy" );
		Assert.AreEqual( Array.IndexOf( names, "EarlyUI" ) + 1, Array.IndexOf( names, "AfterPostProcess" ) );

		var early = Step( plan, Stage.EarlyUI );
		Assert.IsTrue( early.Runs && early.Draws );
		Assert.AreEqual( StageSection.Output, early.Section );
		Assert.AreEqual( StageColour.Gamma, early.Colour, "EarlyUI blends in gamma space like the UI" );
		Assert.AreEqual( StagePlan.EarlyUIRule, early.Why );
		Assert.IsNull( plan.OutputRun, "the grade draws over the early UI, so the copy doesn't take it" );
		Assert.IsTrue( Step( plan, Stage.AfterPostProcess ).Draws );

		// Without anything at EarlyUI the copy takes the run, and the stage has nothing left to draw
		plan.ResolveOutput( Window, contents );
		Assert.AreSame( grade, plan.OutputRun );
		Assert.IsFalse( Step( plan, Stage.EarlyUI ).Runs );
		Assert.IsFalse( Step( plan, Stage.AfterPostProcess ).Draws );
	}

	/// <summary>
	/// What the output copy takes lives in each view's plan: two views of the same camera's layers, drawn in turn on one thread
	/// (or at once on two), each skip only what their own copy draws.
	/// </summary>
	[TestMethod]
	public void OutputFusionIsHeldByEachViewsPlan()
	{
		var contents = new Contents();
		var tonemap = Uber( contents.Layers, Stage.Tonemapping, UberPostEffect.Tonemap );

		var fused = new StagePlan();
		Resolve( fused, new StagePlan.FrameSetup { FoldTonemap = true }, contents );
		var unfused = new StagePlan();
		Resolve( unfused, new StagePlan.FrameSetup { FoldTonemap = false }, contents );

		Assert.AreSame( tonemap, fused.OutputTonemap );
		Assert.IsNull( unfused.OutputTonemap );
		Assert.IsFalse( contents.Layers.DrawsAt( Stage.Tonemapping, fused ), "the fused view's stage leaves the tonemap to its copy" );
		Assert.IsTrue( contents.Layers.DrawsAt( Stage.Tonemapping, unfused ), "the other view still tonemaps in its stage" );
		Assert.AreEqual( "tonemap drawn by the output copy", Step( fused, Stage.Tonemapping ).Why );

		// A frame that was never output (rendered unseen) leaves nothing behind: its next plan decides again
		Resolve( fused, new StagePlan.FrameSetup { FoldTonemap = false }, contents );
		Assert.IsNull( fused.OutputTonemap );
		Assert.IsTrue( contents.Layers.DrawsAt( Stage.Tonemapping, fused ) );
	}

	/// <summary>
	/// A folded layer, left with no command list of its own, doesn't make its stage look drawn (DrawsAt checked only the skip
	/// flags before).
	/// </summary>
	[TestMethod]
	public void AFoldedLayerDoesNotDraw()
	{
		var layers = new PostProcessLayers();
		var folded = layers.CreateLayer( Stage.BeforePostProcess );
		folded.Uber = UberPostEffect.Vignette;
		Assert.IsNull( folded.CommandList );
		Assert.IsFalse( layers.DrawsAt( Stage.BeforePostProcess ) );
		Assert.AreEqual( StageInputs.None, layers.InputsAt( Stage.BeforePostProcess ) );
	}

	/// <summary>
	/// A list's inputs come from what it records: a colour grab and attributes read the colour alone, a draw whose reads can't
	/// be told reads everything, and a blit uses depth until its material is seen not to.
	/// </summary>
	[TestMethod]
	public void CommandListInputsFollowWhatTheyRecord()
	{
		var list = new CommandList( "colour only" );
		list.Attributes.Set( "Strength", 0.5f );
		list.Attributes.GrabFrameTexture( "ColorBuffer" );
		list.Clear( Color.Black, clearColor: true, clearDepth: false, clearStencil: false );
		Assert.AreEqual( StageInputs.Color, list.Inputs );

		list.Attributes.GrabDepthTexture( "DepthBuffer" );
		Assert.AreEqual( StageInputs.Color | StageInputs.Depth, list.Inputs );

		list.Reset();
		Assert.AreEqual( StageInputs.None, list.Inputs, "a reset list reads nothing" );

		list.Blit( null );
		Assert.AreEqual( StageInputs.Depth | StageInputs.Normals, list.Inputs, "a blit whose material hasn't drawn yet may test depth, and nobody said it reads no normals" );

		list.Reset();
		list.InsertList( new CommandList( "other" ) );
		Assert.AreEqual( StageInputs.Unknown, list.Inputs, "what an inserted list reads isn't known when it's recorded" );

		list.Enabled = false;
		Assert.AreEqual( StageInputs.None, list.Inputs, "a disabled list doesn't run" );
	}

	/// <summary>
	/// A draw of geometry with a material (a painter's batch: the HUD's crosshair) reads what can't be told, but depth as its
	/// material's draws have shown, as a blit does: a HUD painted over a multisampled frame made it resolve its depth every frame.
	/// </summary>
	[TestMethod]
	public void AGeometryDrawsDepthUseFollowsItsMaterial()
	{
		var material = Fake();
		var list = new CommandList( "hud" );
		list.DrawIndexedInstanced( null, material, 1 );
		Assert.AreEqual( StageInputs.Unknown, list.Inputs & StageInputs.Unknown, "until its material has drawn, it may test depth" );

		MaterialDepthUse.Observe( material, false );
		Assert.AreEqual( StageInputs.Color | StageInputs.Normals, list.Inputs, "its material's draws don't use depth" );

		MaterialDepthUse.Observe( material, true );
		Assert.AreEqual( StageInputs.Unknown, list.Inputs & StageInputs.Unknown, "and once one does, it reads depth again" );
	}

	/// <summary>
	/// A colour-only effect doesn't make the frame resolve depth: the frame block's inputs (which decide a multisampled frame's
	/// depth resolve) leave it out once its blit's material is known not to use depth; an effect that draws geometry keeps it.
	/// AfterTransparent and AfterViewmodel run inside the scene, not in the frame block.
	/// </summary>
	[TestMethod]
	public void AColourOnlyEffectReadsNoDepth()
	{
		var material = Fake();
		MaterialDepthUse.Observe( material, false );
		var contents = new Contents();
		var tint = contents.Layers.CreateLayer( Stage.BeforePostProcess );
		tint.CommandList = new CommandList( "tint" );
		tint.CommandList.Attributes.GrabFrameTexture( "ColorBuffer" );
		tint.CommandList.Blit( material );
		tint.CommandList.DeclaredInputs = StageInputs.Color;

		var plan = new StagePlan();
		Resolve( plan, default, contents );
		Assert.AreEqual( StageInputs.Color, plan.FrameInputs );
		Assert.AreEqual( StageInputs.Color, Step( plan, Stage.BeforePostProcess ).Inputs );

		// In the frame block (AfterTransparent draws inside the scene, which has its depth)
		var outline = contents.Layers.CreateLayer( Stage.BeforePostProcess );
		outline.CommandList = new CommandList( "outline" );
		outline.CommandList.InsertList( new CommandList( "models" ) );
		Resolve( plan, default, contents );
		Assert.AreEqual( StageInputs.Unknown, plan.FrameInputs & StageInputs.Unknown );
	}

	// A material with no native one behind it: only its identity and shader version matter to MaterialDepthUse
	static Material Fake()
	{
		var material = (Material)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject( typeof( Material ) );
		GC.SuppressFinalize( material );
		return material;
	}

	static void ChangeShader( Material material )
	{
		var property = typeof( Material ).GetProperty( "ShaderVersion", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic );
		property.SetValue( material, (int)property.GetValue( material ) + 1 );
	}

	/// <summary>
	/// A registered list's blit is asked about its material's depth use each time the view is planned, not when it was recorded:
	/// recorded before the material first draws it uses depth, then not once a draw shows it doesn't, then again once the
	/// material's shader changes, all without recording the list again.
	/// </summary>
	[TestMethod]
	public void ABlitsDepthUseFollowsItsMaterialAcrossReplays()
	{
		var material = Fake();
		var list = new CommandList( "persistent blit" );
		list.Attributes.GrabFrameTexture( "ColorBuffer" );
		list.Blit( material );
		Assert.AreEqual( StageInputs.Depth, list.Inputs & StageInputs.Depth, "not drawn yet: it may test depth" );

		MaterialDepthUse.Observe( material, false );
		Assert.AreEqual( StageInputs.None, list.Inputs & StageInputs.Depth, "its draws don't use depth" );

		ChangeShader( material );
		Assert.AreEqual( StageInputs.Depth, list.Inputs & StageInputs.Depth, "a new shader may test depth" );

		MaterialDepthUse.Observe( material, true );
		Assert.AreEqual( StageInputs.Depth, list.Inputs & StageInputs.Depth );
	}

	/// <summary>
	/// The scene's stages are planned before Borealis schedules them, and it schedules from the plan: a stage nothing draws at
	/// isn't (except the first, which starts the frame's pipeline textures), and the plan says so. The first runs without
	/// drawing, so the plan says nothing draws there: it reads nothing of the frame.
	/// </summary>
	[TestMethod]
	public void SceneStagesArePlannedBeforeTheyAreScheduled()
	{
		var contents = new Contents();
		contents.Lists[Stage.AfterSkybox] = new CommandList( "sky" );
		var plan = new StagePlan();
		plan.ResolveScene( contents );

		Assert.IsTrue( Step( plan, Stage.AfterDepthPrepass ).Runs, "the first stage always runs" );
		Assert.IsFalse( Step( plan, Stage.AfterDepthPrepass ).Draws );
		Assert.IsFalse( plan.DrawsInScene( Stage.AfterDepthPrepass ), "nothing draws at the first stage" );
		Assert.IsFalse( plan.DrawsInScene( Stage.AfterOpaque ), "nothing draws after opaque: not scheduled" );
		Assert.IsFalse( Step( plan, Stage.AfterOpaque ).Runs );
		Assert.IsTrue( plan.DrawsInScene( Stage.AfterSkybox ) );
		Assert.IsTrue( Step( plan, Stage.AfterSkybox ).Runs && Step( plan, Stage.AfterSkybox ).Draws );

		// The frame block keeps the scene's rows
		plan.ResolveFrame( default, contents );
		Assert.IsFalse( Step( plan, Stage.AfterOpaque ).Runs );
	}

	/// <summary>A UI-only camera's plan runs none of the scene's or frame's steps; a cube face runs only AfterTransparent.</summary>
	[TestMethod]
	public void FramelessViewsAndCubeFacesPlanWhatTheyRun()
	{
		var contents = new Contents();
		contents.Lists[Stage.AfterTransparent] = new CommandList( "probe" );
		contents.Lists[Stage.BeforePostProcess] = new CommandList( "post" );

		var ui = new StagePlan();
		ui.ResolveFrameless();
		ui.ResolveOutput( Window with { Frame = false }, contents );
		foreach ( var step in ui.Steps )
			if ( step.Section != StageSection.Output ) Assert.IsFalse( step.Runs, step.Name );
		Assert.IsTrue( Step( ui, Stage.UI ).Runs && Step( ui, Stage.AfterUI ).Runs );
		Assert.AreEqual( "Background", ui.OutputSteps[0].Name );

		var face = new StagePlan();
		face.ResolveCubeFace( contents );
		Assert.AreEqual( 0, face.OutputSteps.Length );
		// AfterTransparent runs in the face's block (FrameSteps), not inside its scene
		foreach ( var step in face.Steps )
			Assert.AreEqual( step.Kind == StageStepKind.Stage && step.Stage == Stage.AfterTransparent && step.Section == StageSection.Frame, step.Runs, step.Name );
		var ran = 0;
		foreach ( var step in face.FrameSteps )
		{
			if ( !step.Runs ) continue;
			Assert.AreEqual( Stage.AfterTransparent, step.Stage );
			Assert.IsTrue( step.Draws );
			ran++;
		}

		Assert.AreEqual( 1, ran, "once per face" );
	}

	/// <summary>
	/// A view's stage plan goes with the frame plan published for that view, so a picked frame shows its own stages, and
	/// another view's plan isn't given them.
	/// </summary>
	[TestMethod]
	public void StagesGoWithTheirViewsFramePlan()
	{
		ManagedFramePlan.Want();
		object view = new(), other = new();
		var older = new ManagedFramePlan { View = view };
		older.Publish();
		var steps = new[] { new StageStep { Kind = StageStepKind.Stage, Stage = Stage.UI, Runs = true } };
		Assert.IsTrue( ManagedFramePlan.WantsStages( view ) );
		ManagedFramePlan.AttachStages( view, "first", steps );
		Assert.AreEqual( "first", older.Stages?.Camera );
		Assert.IsFalse( ManagedFramePlan.WantsStages( view ), "attached once" );

		var otherPlan = new ManagedFramePlan { View = other };
		otherPlan.Publish();
		var newer = new ManagedFramePlan { View = view };
		newer.Publish();
		ManagedFramePlan.AttachStages( view, "second", steps );
		Assert.AreEqual( "second", newer.Stages?.Camera );
		Assert.AreEqual( "first", older.Stages.Camera, "the older frame keeps its own" );
		Assert.IsNull( otherPlan.Stages, "another view's plan gets none" );
	}

	/// <summary>
	/// An undeclared blit may sample the view's normals (every existing package's is taken so); a list the engine declares
	/// colour-only doesn't, and one declared to read motion does, whatever its entries show.
	/// </summary>
	[TestMethod]
	public void DeclaredInputsDecideNormalsAndMotion()
	{
		var material = Fake();
		MaterialDepthUse.Observe( material, false );
		var list = new CommandList( "tint" );
		list.Attributes.GrabFrameTexture( "ColorBuffer" );
		list.Blit( material );
		Assert.AreEqual( StageInputs.Color | StageInputs.Normals, list.Inputs, "nobody said its shader reads no normals" );

		list.DeclaredInputs = StageInputs.Color;
		Assert.AreEqual( StageInputs.Color, list.Inputs );

		list.DeclaredInputs = StageInputs.Color | StageInputs.Motion;
		Assert.AreEqual( StageInputs.Color | StageInputs.Motion, list.Inputs );

		// A declaration doesn't hide depth its draws are seen to use
		MaterialDepthUse.Observe( material, true );
		Assert.AreEqual( StageInputs.Color | StageInputs.Depth | StageInputs.Motion, list.Inputs );
	}

	/// <summary>
	/// A UI-only window camera, which Borealis publishes no frame plan for, publishes one of its own with its output's stages.
	/// </summary>
	[TestMethod]
	public void AUIOnlyCameraPublishesItsOutputPlan()
	{
		ManagedFramePlan.Want();
		var view = new object();
		var plan = new StagePlan();
		plan.ResolveFrameless();
		plan.ResolveOutput( Window with { Frame = false }, new Contents() );

		System.Threading.Thread.Sleep( 120 );
		ManagedFramePlan.PublishOutputOnly( view, "menu", plan );
		Assert.AreSame( view, ManagedFramePlan.Latest?.View );
		Assert.AreEqual( "menu", ManagedFramePlan.Latest.Stages?.Camera );
		Assert.AreEqual( plan.Steps.Length, ManagedFramePlan.Latest.Stages.Steps.Length );
	}
}
