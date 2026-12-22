using System.Runtime.CompilerServices;

namespace Sandbox.Rendering;

/// <summary>
/// What a camera stage's drawing reads of the view's frame, beyond the target it draws into (<see cref="StagePlan"/>). Worked
/// out from what its command lists recorded (<see cref="CommandList.Inputs"/>): a recorded kind that can't be told is taken as
/// reading all of them.
/// </summary>
[Flags]
internal enum StageInputs : byte
{
	None = 0,

	/// <summary>A copy of the frame's colour (<c>GrabFrameTexture</c>, <see cref="RenderValue.ColorTarget"/>).</summary>
	Color = 1,

	/// <summary>
	/// The frame's depth bound with one sample: draws that test or write it, depth grabs, <see cref="RenderValue.DepthTarget"/>.
	/// A multisampled frame resolves it for this (<c>BorealisVulkanFrame.ResolvedDepth</c>). <c>Depth::Get</c> reads the view's
	/// depth chain instead, which every frame has.
	/// </summary>
	Depth = 2,

	/// <summary>The view's normals (<c>NeedsDepthNormals</c>).</summary>
	Normals = 4,

	/// <summary>Objects' own motion (<c>Motion::Get</c>).</summary>
	Motion = 8,

	/// <summary>
	/// The sun's shadow maps away from the surfaces the view's depth holds: a blit, quad or dispatch whose shader declares
	/// <c>BoolAttribute( ReadsSunShadowsOffSurfaces, true )</c> (<see cref="MaterialSunShadows"/>). Borealis's receiver masks
	/// then keep every sun shadow caster for the view. Not part of <see cref="Unknown"/>: only a declaring shader turns them off.
	/// </summary>
	SunShadows = 16,

	/// <summary>A stencil in the frame's depth: a draw whose material tests or writes stencil (<see cref="MaterialStencil"/>).</summary>
	Stencil = 32,

	/// <summary>What something that can't be told may read: as before inputs were planned.</summary>
	Unknown = Color | Depth | Normals,
}

/// <summary>Which part of a view's rendering a <see cref="StagePlan"/> step draws in.</summary>
internal enum StageSection : byte
{
	/// <summary>Inside Borealis's frame of the scene, between its layers, into the scene's HDR targets.</summary>
	Scene,

	/// <summary>In the frame's block after the scene, into its HDR colour, before the output copy.</summary>
	Frame,

	/// <summary>Over the camera's output (window or texture), after the frame is copied into it.</summary>
	Output,
}

/// <summary>How a step's shaders are expected to write colour.</summary>
internal enum StageColour : byte
{
	/// <summary>Linear HDR, into the frame's float colour.</summary>
	LinearHdr,

	/// <summary>Linear: an 8-bit output is written through its sRGB view, which encodes it.</summary>
	Linear,

	/// <summary>Gamma-encoded (<c>UIEncodeOutput</c>), blended in gamma space like a browser: the UI's.</summary>
	Gamma,
}

/// <summary>What a <see cref="StagePlan"/> step is.</summary>
internal enum StageStepKind : byte
{
	/// <summary>A camera stage: its post processing layers, command lists and what reacts to render stages.</summary>
	Stage,

	/// <summary>The temporal upscaler: the stages after it draw at the display size.</summary>
	Upscale,

	/// <summary>Auto exposure counting the frame's luminance.</summary>
	Exposure,

	/// <summary>The frame copied into the output, with the tonemap and first run of post processing it took (<see cref="StagePlan.OutputEffects"/>).</summary>
	OutputCopy,

	/// <summary>No frame: the output cleared to the camera's background.</summary>
	Background,

	/// <summary>The view's overlay layers, depth tested against the frame.</summary>
	Overlays,
}

/// <summary>One step of a <see cref="StagePlan"/>.</summary>
internal struct StageStep
{
	public StageStepKind Kind;

	/// <summary>The camera stage, for a <see cref="StageStepKind.Stage"/> step.</summary>
	public Stage Stage;

	public StageSection Section;
	public StageColour Colour;

	/// <summary>What its drawing reads (<see cref="StageInputs"/>).</summary>
	public StageInputs Inputs;

	/// <summary>Whether it runs for this view; <see cref="Why"/> says why not.</summary>
	public bool Runs;

	/// <summary>Whether anything is there to draw (a stage with nothing registered runs and draws nothing).</summary>
	public bool Draws;

	/// <summary>Why it doesn't run, or a note on how it runs; a constant, so a plan allocates nothing.</summary>
	public string Why;

	public readonly string Name => Kind == StageStepKind.Stage ? StagePlan.StageName( Stage ) : Kind.ToString();
}

/// <summary>
/// What draws for one view of a camera after its scene, in order: each camera stage and the renderer's own steps between them,
/// which part of the view they draw in and into what target, how they're expected to write colour, and what they read. The
/// game bridge resolves one for each view each frame (<see cref="ResolveScene"/> before Borealis schedules the scene, which
/// schedules its stages from it, <see cref="ResolveFrame"/> in the frame's block, <see cref="ResolveOutput"/>
/// before its output) and runs the steps from it; the dev tools's frame plan shows the same list. It also holds what the
/// output copy took from post processing (the tonemap and the first run after it), which their stages then skip.
/// <para>
/// <b>EarlyUI's migration rule.</b> <see cref="Stage.EarlyUI"/>'s number sorts it before post processing, and Borealis's own
/// layer list once put it there, but the game bridge has always drawn it over the finished output: after the tonemap and the
/// output copy, before <see cref="Stage.AfterPostProcess"/>, gamma-encoded like <see cref="Stage.UI"/>, and only when the camera
/// has something there (<c>enableEarlyUI</c>). Bloom and exposure never saw it; post processing at AfterPostProcess does, and
/// the output copy then doesn't take that stage's first run. The plan keeps exactly that (<see cref="EarlyUIRule"/>), so
/// shipped games keep their output; the stage's number says nothing about where it runs.
/// </para>
/// </summary>
internal sealed class StagePlan
{
	/// <summary>Where EarlyUI runs, as the plan shows it (see the class's migration rule).</summary>
	public const string EarlyUIRule = "over the output copy, before AfterPostProcess (kept as shipped)";

	/// <summary>
	/// The stages Borealis runs inside its frame of the scene, in order: AfterTransparent and AfterViewmodel after the opaque
	/// viewmodels, before the translucent ones (<c>RenderSystem</c>'s layers).
	/// </summary>
	public static readonly Stage[] SceneStages = [Stage.AfterDepthPrepass, Stage.AfterOpaque, Stage.AfterSkybox, Stage.AfterTransparent, Stage.AfterViewmodel];

	/// <summary>Whether <paramref name="stage"/> is one of <see cref="SceneStages"/>: drawn inside the scene, never in the frame's block.</summary>
	public static bool InScene( Stage stage )
	{
		foreach ( var scene in SceneStages )
		{
			if ( scene == stage ) return true;
		}

		return false;
	}

	readonly StageStep[] steps = new StageStep[16];
	int count, outputStart;

	/// <summary>The steps resolved so far, in the order they run.</summary>
	public ReadOnlySpan<StageStep> Steps => steps.AsSpan( 0, count );

	/// <summary>The steps of the frame's block after the scene.</summary>
	public ReadOnlySpan<StageStep> FrameSteps => steps.AsSpan( SceneStages.Length, Math.Max( outputStart - SceneStages.Length, 0 ) );

	/// <summary>The steps over the output, once <see cref="ResolveOutput"/> has run.</summary>
	public ReadOnlySpan<StageStep> OutputSteps => steps.AsSpan( outputStart, count - outputStart );

	/// <summary>What the frame block's steps read, together.</summary>
	public StageInputs FrameInputs { get; private set; }

	/// <summary>What the output's steps read, together.</summary>
	public StageInputs OutputInputs { get; private set; }

	/// <summary>The tonemap layer the output copy draws instead of its stage this frame, or null.</summary>
	internal PostProcessLayer OutputTonemap { get; set; }

	/// <summary>The first AfterPostProcess run the output copy draws instead of its stage this frame, or null.</summary>
	internal PostProcessLayer OutputRun { get; set; }

	/// <summary>What the output copy draws with the uber post shader (none: a plain copy).</summary>
	public UberPostEffect OutputEffects { get; set; }

	/// <summary>Whether the frame's output is encoded (an 8-bit target bound linear: the UI's colour is gamma-encoded).</summary>
	public bool Encode { get; private set; }

	/// <summary>Whether EarlyUI runs (the camera has something there and draws its UI).</summary>
	public bool EarlyUI { get; private set; }

	/// <summary>Whether <paramref name="layer"/> is drawn by the output copy, so its stage skips it.</summary>
	internal bool TakenByOutput( PostProcessLayer layer ) => layer is not null && (layer == OutputTonemap || layer == OutputRun);

	/// <summary>What a view's frame looks like, for <see cref="ResolveFrame"/>.</summary>
	public struct FrameSetup
	{
		public bool Upscaling, Exposure;

		/// <summary>The output copy may draw the tonemap (the uber post shader is there).</summary>
		public bool FoldTonemap;
	}

	/// <summary>What a view's output looks like, for <see cref="ResolveOutput"/>.</summary>
	public struct OutputSetup
	{
		/// <summary>There's a frame to copy (else the background is cleared).</summary>
		public bool Frame;

		/// <summary>The camera draws its UI, and has something at EarlyUI (<c>enableEarlyUI</c>).</summary>
		public bool UI, EarlyUI;

		/// <summary>An 8-bit output bound linear, written encoded.</summary>
		public bool Encode;

		/// <summary>The view has overlay layers to draw over the frame, and some are depth tested against it.</summary>
		public bool Overlays, OverlaysWithDepth;

		/// <summary>
		/// The frame is copied unmirrored into an output its size, filling it, so the first run after post processing could
		/// read the frame where the copy puts it.
		/// </summary>
		public bool CopyFits;

		/// <summary>The camera blends over the cameras before it (no colour clear): its run must see what's under it.</summary>
		public bool BlendsOver;
	}

	/// <summary>
	/// Start the view's plan with the stages Borealis runs inside its frame of the scene: whether anything may draw at each, which
	/// Borealis then schedules from (<see cref="DrawsInScene"/>; a stage nothing draws at isn't, except the first, which starts
	/// the frame's pipeline textures). Before the scene is rendered; <see cref="ResolveFrame"/> follows in the frame's block.
	/// </summary>
	public void ResolveScene( IStageContents stages )
	{
		count = 0;
		OutputTonemap = OutputRun = null;
		OutputEffects = UberPostEffect.None;
		EarlyUI = Encode = false;
		FrameInputs = OutputInputs = StageInputs.None;

		foreach ( var stage in SceneStages )
		{
			var draws = stages.DrawsAt( stage, this );
			var runs = draws || stage == Stage.AfterDepthPrepass;
			Add( StageStepKind.Stage, StageSection.Scene, StageColour.LinearHdr, runs ? stages.InputsAt( stage, this ) : StageInputs.None, runs, draws, runs ? null : "nothing draws here: not scheduled" );
			steps[count - 1].Stage = stage;
		}

		outputStart = count;
	}

	/// <summary>
	/// Whether anything draws at scene stage <paramref name="stage"/> for this view (<see cref="ResolveScene"/>), which Borealis
	/// schedules it by. The first runs whether or not (it starts the frame's pipeline textures); with nothing drawing there it
	/// reads nothing of the frame, so a frame whose stages draw nothing (an empty scene) builds no depth chain for them.
	/// </summary>
	public bool DrawsInScene( Stage stage )
	{
		for ( var i = 0; i < SceneStages.Length && i < count; i++ )
			if ( steps[i].Stage == stage ) return steps[i].Draws;
		return true;
	}

	/// <summary>
	/// The frame block's steps after the scene's (<see cref="ResolveScene"/>), with what <paramref name="stages"/> says draws at
	/// each stage and reads, and what the output copy may take dropped (<see cref="ResolveOutput"/> decides it). In the frame's
	/// block, before its first step.
	/// </summary>
	public void ResolveFrame( in FrameSetup setup, IStageContents stages )
	{
		count = SceneStages.Length;
		OutputTonemap = OutputRun = null;
		OutputEffects = UberPostEffect.None;

		Add( StageStepKind.Upscale, StageSection.Frame, StageColour.LinearHdr, StageInputs.None, setup.Upscaling, setup.Upscaling, setup.Upscaling ? null : "not upscaling" );
		AddStage( stages, Stage.BeforePostProcess, StageSection.Frame, StageColour.LinearHdr, true, null );
		Add( StageStepKind.Exposure, StageSection.Frame, StageColour.LinearHdr, StageInputs.Color, setup.Exposure, setup.Exposure, setup.Exposure ? null : "no auto exposure" );

		// The tonemap drawn by the output copy when its run is the last thing to draw in its stage
		OutputTonemap = stages.DeferredTonemap( setup.FoldTonemap );
		AddStage( stages, Stage.Tonemapping, StageSection.Frame, StageColour.LinearHdr, true, OutputTonemap is not null ? "tonemap drawn by the output copy" : null );

		outputStart = count;
		FrameInputs = Union( FrameSteps );
		OutputInputs = StageInputs.None;
	}

	/// <summary>A view with no scene (a UI-only camera): none of the scene's or frame's steps run, only its output's.</summary>
	public void ResolveFrameless()
	{
		count = 0;
		OutputTonemap = OutputRun = null;
		OutputEffects = UberPostEffect.None;
		EarlyUI = Encode = false;
		foreach ( var stage in SceneStages ) AddOff( stage, StageSection.Scene, "no scene: UI only" );
		foreach ( var stage in FrameStages ) AddOff( stage, StageSection.Frame, "no scene: UI only" );
		outputStart = count;
		FrameInputs = OutputInputs = StageInputs.None;
	}

	/// <summary>
	/// A cube capture face's plan: a hooked capture camera runs only <see cref="Stage.AfterTransparent"/> on each face, in a
	/// block on the face's frame (no post processing, no output).
	/// </summary>
	public void ResolveCubeFace( IStageContents stages )
	{
		count = 0;
		OutputTonemap = OutputRun = null;
		OutputEffects = UberPostEffect.None;
		EarlyUI = Encode = false;
		// A face has no camera stages inside its scene: its one stage runs in the face's block
		foreach ( var stage in SceneStages ) AddOff( stage, StageSection.Scene, stage == Stage.AfterTransparent ? "cube face: run in the face's block" : "cube face: AfterTransparent only" );
		AddStage( stages, Stage.AfterTransparent, StageSection.Frame, StageColour.LinearHdr, true, "cube face" );
		foreach ( var stage in FrameStages ) AddOff( stage, StageSection.Frame, "cube face: AfterTransparent only" );

		outputStart = count;
		FrameInputs = Union( FrameSteps );
		OutputInputs = StageInputs.None;
	}

	// The camera stages of the frame block, in order (AfterTransparent and AfterViewmodel run inside the scene)
	static readonly Stage[] FrameStages = [Stage.BeforePostProcess, Stage.Tonemapping];

	void AddOff( Stage stage, StageSection section, string why )
	{
		Add( StageStepKind.Stage, section, StageColour.LinearHdr, StageInputs.None, false, false, why );
		steps[count - 1].Stage = stage;
	}

	/// <summary>
	/// Finish the plan with the steps over the output, and whether the output copy takes the first AfterPostProcess run. Before
	/// the output draws; again for a frame drawn into more than one output.
	/// </summary>
	public void ResolveOutput( in OutputSetup setup, IStageContents stages )
	{
		count = outputStart;
		OutputRun = null;
		Encode = setup.Encode;
		EarlyUI = setup.UI && setup.EarlyUI;

		// The first run joins the copy when it would read the frame's pixels where the copy puts them, with nothing drawn
		// between them (early UI), over this camera's frame alone
		OutputRun = stages.OutputRun( setup.Frame && setup.CopyFits && !EarlyUI && !setup.BlendsOver );

		var ui = setup.Encode ? StageColour.Gamma : StageColour.Linear;
		// The copy encodes what it writes into an 8-bit target bound linear itself
		var copy = setup.Encode ? StageColour.Gamma : StageColour.Linear;
		if ( setup.Frame ) Add( StageStepKind.OutputCopy, StageSection.Output, copy, StageInputs.Color, true, true, OutputRun is not null ? "with AfterPostProcess's first run" : null );
		else Add( StageStepKind.Background, StageSection.Output, copy, StageInputs.None, true, true, null );

		AddStage( stages, Stage.EarlyUI, StageSection.Output, ui, EarlyUI, EarlyUI ? EarlyUIRule : setup.UI ? "nothing at EarlyUI" : "no UI" );
		AddStage( stages, Stage.AfterPostProcess, StageSection.Output, StageColour.Linear, true, OutputRun is not null ? "first run drawn by the output copy" : null );
		var overlays = setup.Frame && setup.Overlays;
		Add( StageStepKind.Overlays, StageSection.Output, StageColour.Linear, setup.OverlaysWithDepth ? StageInputs.Depth : StageInputs.None, overlays, overlays, overlays ? null : "no overlay layers" );
		AddStage( stages, Stage.UI, StageSection.Output, ui, setup.UI, setup.UI ? null : "no UI" );
		AddStage( stages, Stage.AfterUI, StageSection.Output, StageColour.Linear, true, null );

		OutputInputs = Union( OutputSteps );
	}

	void AddStage( IStageContents stages, Stage stage, StageSection section, StageColour colour, bool runs, string why )
	{
		var draws = runs && stages.DrawsAt( stage, this );
		Add( StageStepKind.Stage, section, colour, draws ? stages.InputsAt( stage, this ) : StageInputs.None, runs, draws, why );
		steps[count - 1].Stage = stage;
	}

	void Add( StageStepKind kind, StageSection section, StageColour colour, StageInputs inputs, bool runs, bool draws, string why )
	{
		steps[count++] = new StageStep { Kind = kind, Section = section, Colour = colour, Inputs = runs ? inputs : StageInputs.None, Runs = runs, Draws = draws, Why = why };
	}

	static StageInputs Union( ReadOnlySpan<StageStep> steps )
	{
		var inputs = StageInputs.None;
		foreach ( ref readonly var step in steps ) inputs |= step.Inputs;
		return inputs;
	}

	/// <summary>Whether a step from <paramref name="index"/> on in <paramref name="steps"/> reads <paramref name="input"/>.</summary>
	public static bool ReadsFrom( ReadOnlySpan<StageStep> steps, int index, StageInputs input )
	{
		for ( var i = index; i < steps.Length; i++ )
			if ( (steps[i].Inputs & input) != 0 ) return true;
		return false;
	}

	/// <summary>A stage's name, made once.</summary>
	public static string StageName( Stage stage ) => stage switch
	{
		Stage.AfterDepthPrepass => "AfterDepthPrepass",
		Stage.AfterOpaque => "AfterOpaque",
		Stage.AfterSkybox => "AfterSkybox",
		Stage.AfterTransparent => "AfterTransparent",
		Stage.AfterViewmodel => "AfterViewmodel",
		Stage.EarlyUI => "EarlyUI",
		Stage.BeforePostProcess => "BeforePostProcess",
		Stage.Tonemapping => "Tonemapping",
		Stage.AfterPostProcess => "AfterPostProcess",
		Stage.UI => "UI",
		Stage.AfterUI => "AfterUI",
		_ => "Stage",
	};

	/// <summary>A copy of the steps for showing (the dev tools's frame plan), made only when one is published.</summary>
	public StageStep[] Snapshot() => Steps.ToArray();
}

/// <summary>What a view's camera has at each stage, for its <see cref="StagePlan"/>.</summary>
internal interface IStageContents
{
	/// <summary>Whether anything may draw at <paramref name="stage"/>, with what <paramref name="plan"/> has given the output copy so far.</summary>
	bool DrawsAt( Stage stage, StagePlan plan );

	/// <summary>What the drawing at <paramref name="stage"/> reads.</summary>
	StageInputs InputsAt( Stage stage, StagePlan plan );

	/// <summary>The tonemap layer the output copy can draw instead of its stage (<see cref="PostProcessLayers.DeferTonemap"/>), or null; null unless <paramref name="allowed"/>.</summary>
	PostProcessLayer DeferredTonemap( bool allowed );

	/// <summary>The first AfterPostProcess run the output copy can draw instead of its stage, or null; null unless <paramref name="allowed"/>.</summary>
	PostProcessLayer OutputRun( bool allowed );
}

/// <summary>
/// Whether a material's shader declares it reads the sun's shadow maps away from surfaces
/// (<c>BoolAttribute( ReadsSunShadowsOffSurfaces, true )</c>): what a recorded blit, quad or compute dispatch reads
/// (<see cref="StageInputs.SunShadows"/>, <see cref="CommandList.Inputs"/>). Asked of the render backend once per shader version.
/// </summary>
internal static class MaterialSunShadows
{
	sealed class Seen
	{
		public volatile int ShaderVersion = int.MinValue;
		public volatile bool Reads;
	}

	static readonly ConditionalWeakTable<Material, Seen> seen = new();

	/// <summary>The render backend's answer for a material (Borealis.Vulkan's reads its shader file); none without one.</summary>
	internal static Func<Material, bool> Resolve { get; set; }

	/// <summary><see cref="StageInputs.SunShadows"/> if <paramref name="material"/>'s shader declares it, else none.</summary>
	public static StageInputs Of( Material material )
	{
		if ( material is null || Resolve is not { } resolve ) return StageInputs.None;
		var s = seen.GetOrCreateValue( material );
		var version = material.ShaderVersion;
		if ( s.ShaderVersion != version )
		{
			s.Reads = resolve( material );
			s.ShaderVersion = version;
		}

		return s.Reads ? StageInputs.SunShadows : StageInputs.None;
	}
}

/// <summary>
/// Whether a material tests or writes stencil: what a recorded draw with it needs (<see cref="StageInputs.Stencil"/>).
/// </summary>
internal static class MaterialStencil
{
	/// <summary>The render backend's answer for a material; none without one.</summary>
	internal static Func<Material, bool> Resolve { get; set; }

	/// <summary><see cref="StageInputs.Stencil"/> if <paramref name="material"/> tests or writes stencil, else none.</summary>
	public static StageInputs Of( Material material )
		=> material is not null && Resolve?.Invoke( material ) == true ? StageInputs.Stencil : StageInputs.None;
}

/// <summary>
/// Whether a material's draws test or write depth, as its draws have shown on Borealis.Vulkan (<see cref="Observe"/>): what a
/// recorded blit reads (<see cref="CommandList.Inputs"/>). Until one has drawn, or after its shader changes, it's taken as
/// using depth.
/// </summary>
internal static class MaterialDepthUse
{
	sealed class Seen
	{
		public volatile int ShaderVersion = int.MinValue;
		public volatile bool Uses;
	}

	static readonly ConditionalWeakTable<Material, Seen> seen = new();

	/// <summary><see cref="StageInputs.Depth"/> unless <paramref name="material"/>'s draws are known not to use depth.</summary>
	public static StageInputs Of( Material material )
	{
		if ( material is null || !seen.TryGetValue( material, out var s ) ) return StageInputs.Depth;
		return s.ShaderVersion == material.ShaderVersion && !s.Uses ? StageInputs.None : StageInputs.Depth;
	}

	/// <summary>A draw with <paramref name="material"/> tested or wrote depth, or didn't. Once one has, it stays so.</summary>
	public static void Observe( Material material, bool usesDepth )
	{
		if ( material is null ) return;
		var s = seen.GetOrCreateValue( material );
		var version = material.ShaderVersion;
		if ( s.ShaderVersion != version )
		{
			s.Uses = usesDepth;
			s.ShaderVersion = version;
			return;
		}

		if ( usesDepth ) s.Uses = true;
	}
}
