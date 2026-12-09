using Sandbox.MovieMaker;
using Sandbox.Rendering;

namespace Sandbox;

/// <summary>
/// The base class for all post process effects.
/// </summary>
public abstract class BasePostProcess : Component, Component.ExecuteInEditor, Component.DontExecuteOnServer
{
	PostProcessContext? _currentContext;

	internal PostProcessContext context
	{
		get
		{
			if ( !_currentContext.HasValue ) throw new System.Exception( "Should only be called during build" );
			return _currentContext.Value;
		}
	}

	/// <summary>
	/// The camera we're being applied to. This is only valid during the Render call.
	/// </summary>
	protected CameraComponent Camera => context.Camera;

	/// <summary>
	/// Build this effect when preparing a render camera, instead of building command lists at the end of the update.
	/// Camera effects can supply settings through TargetCamera and use scene-wide defaults outside cameras and volumes.
	/// This declaration must be the same for every instance of an effect type.
	/// </summary>
	public virtual bool IsCameraEffect => false;

	/// <summary>
	/// The render camera receiving this effect's settings. Only available during Render for camera effects.
	/// This may be an editor viewport or capture rather than Camera.SceneCamera.
	/// </summary>
	protected SceneCamera TargetCamera => context.TargetCamera;

	/// <summary>
	/// The default attributes for this post process. This will be used by helper functions like Blit.
	/// </summary>
	protected readonly RenderAttributes Attributes = RenderAttributes.ForRecording();

	internal void Build( PostProcessContext ctx )
	{
		var previousContext = _currentContext;
		_currentContext = ctx;

		try
		{
			// always cleared before build
			Attributes.Clear();
			Render();
		}
		finally
		{
			_currentContext = previousContext;
		}
	}

	/// <summary>
	/// Build command lists, or apply settings to TargetCamera when IsCameraEffect is true.
	/// Called on the main thread with the camera's weighted effect instances available through GetWeighted.
	/// </summary>
	public abstract void Render();


	public ref struct BlitMode
	{
		/// <summary>
		/// The material to use for the blit.
		/// </summary>
		public Material Material;

		/// <summary>
		/// We'll use this instead of BasePostProcess.Attributes if set.
		/// </summary>
		public RenderAttributes Attributes;

		/// <summary>
		/// Where to place this in the render pipeline
		/// </summary>
		public Stage RenderStage;

		/// <summary>
		/// The order within the stage. Lower numbers get rendered first.
		/// </summary>
		public int Order;

		/// <summary>
		/// If true, the backbuffer will be copied to a texture called "ColorBuffer" before the blit.
		/// </summary>
		public bool WantsBackbuffer;

		/// <summary>
		/// If both WantsBackbuffer and this is true the backbuffer will be mipped after being copied.
		/// </summary>
		public bool WantsBackbufferMips;

		/// <summary>
		/// Shortcut to build a simple blit mode
		/// </summary>
		public static BlitMode Simple( Material m, Stage stage, int order = 0 ) => new BlitMode { Material = m, RenderStage = stage, Order = order };

		/// <summary>
		/// Shortcut to build a blit mode that copies the backbuffer first
		/// </summary>
		public static BlitMode WithBackbuffer( Material m, Stage stage, int order = 0, bool mip = false ) => new BlitMode { Material = m, RenderStage = stage, Order = order, WantsBackbuffer = true, WantsBackbufferMips = mip };
	}

	/// <summary>
	/// Helper to do a blit with the current camera's post process
	/// </summary>
	protected void Blit( BlitMode blit, string debugName ) => BlitLayer( blit, debugName );

	PostProcessLayer BlitLayer( BlitMode blit, string debugName )
	{
		if ( !blit.Material.IsValid() ) return null;

		var layer = AddLayer( blit.RenderStage, blit.Order, debugName );

		var cl = layer.BlitCommandList ??= new CommandList();
		cl.Reset();
		cl.DebugName = debugName;

		if ( blit.WantsBackbuffer )
		{
			cl.Attributes.GrabFrameTexture( "ColorBuffer", blit.WantsBackbufferMips );
		}

		cl.Blit( blit.Material, blit.Attributes ?? Attributes );
		cl.DeclaredInputs = DeclaredInputs;

		layer.CommandList = cl;
		return layer;
	}


	/// <summary>
	/// Helper to do a blit with the current camera's post process
	/// </summary>
	protected void BlitSimple( Material shader, Stage stage, int order, string debugName )
	{
		Blit( BlitMode.Simple( shader, stage, order ), debugName );
	}

	/// <summary>
	/// Helper to add a command list to the current camera's post process
	/// </summary>
	protected void InsertCommandList( CommandList cl, Sandbox.Rendering.Stage stage, int order, string debugName )
	{
		AddLayer( stage, order, debugName ).CommandList = cl;
	}

	/// <summary>
	/// Add this standard effect to the camera's post process as a part of the uber post pass, with its parameters in
	/// <see cref="Attributes"/>. Layers next to each other in the stage's order are drawn as one pass
	/// (<see cref="PostProcessLayers.FoldUberLayers"/>). The draw follows <c>prefix</c>, the effect's own commands (bloom's
	/// copy and chain), when there are any.
	/// </summary>
	internal void AddUberEffect( UberPostEffect effect, Sandbox.Rendering.Stage stage, int order, string debugName, CommandList prefix = null )
	{
		var layer = AddLayer( stage, order, debugName );
		layer.Uber = effect;
		layer.UberSource = Attributes;
		layer.UberPrefix = prefix;
	}

	/// <summary>
	/// The same for an effect with a cheaper pass of its own (<paramref name="alone"/>, drawn as <see cref="Blit"/> draws it),
	/// which it keeps when no standard effect is next to it.
	/// </summary>
	internal void AddUberEffect( UberPostEffect effect, BlitMode alone, string debugName )
	{
		if ( BlitLayer( alone, debugName ) is not { } layer ) return;
		layer.Uber = effect;
		layer.UberSource = Attributes;
	}

	PostProcessLayer AddLayer( Sandbox.Rendering.Stage stage, int order, string debugName )
	{
		var layer = context.Camera.PostProcess.CreateLayer( stage );
		layer.Order = order;
		layer.Name = debugName;
		layer.EarlyQueue = stage == Sandbox.Rendering.Stage.AfterDepthPrepass ? EarlyQueue : null;
		return layer;
	}

	/// <summary>
	/// Queue for an independent effect that can run before ordinary <c>AfterDepthPrepass</c> hooks. It may read prepass depth,
	/// normals and its own history, but not other effects' results or shadow maps. Async compute lists must contain no draws
	/// or clears. Graphics lists may run beside those compute effects once Hi-Z is ready. Serial frames retain the original
	/// stage order. Null keeps a command list at its normal stage.
	/// </summary>
	internal virtual PostProcessQueue? EarlyQueue => null;

	/// <summary>
	/// What this effect's blits read, declared by the engine's own effects whose shaders it knows (<see cref="CommandList.DeclaredInputs"/>);
	/// null for any other, whose blits are taken as maybe reading normals.
	/// </summary>
	internal virtual StageInputs? DeclaredInputs => null;
}

/// <summary>
/// Like BasePostProcess but enables access to helper methods for accessing from multiple instances using GetWeighted.
/// </summary>
public abstract class BasePostProcess<T> : BasePostProcess where T : BasePostProcess
{
	/// <summary>
	/// The highest-priority effect with at least half weight supplies discrete settings.
	/// A group of lighter volumes keeps the first effect's settings.
	/// </summary>
	internal T GetDiscreteSettings()
	{
		var effects = context.Components;
		for ( int i = effects.Count - 1; i > 0; i-- )
		{
			if ( effects[i].Weight >= 0.5f )
				return (T)effects[i].Effect;
		}

		return (T)effects[0].Effect;
	}

	/// <summary>
	/// Helper to get a weighted value from all active post process volumes
	/// </summary>
	protected U GetWeighted<U>( System.Func<T, U> value, U defaultVal = default, bool onlyLerpBetweenVolumes = false )
	{
		U v = defaultVal;
		var lerper = Interpolator.GetDefault<U>();

		var components = context.Components;
		for ( int i = 0; i < components.Count; i++ )
		{
			var e = components[i];
			var target = value( (T)e.Effect );
			v = lerper.Interpolate( v, target, e.Weight );

			if ( onlyLerpBetweenVolumes && i == 0 )
				v = target;
		}

		return v;
	}
}
