using Sandbox.Rendering;

namespace Sandbox;

/// <summary>
/// Holds a list of post processing layers for a camera
/// </summary>
internal partial class PostProcessLayers
{
	public Dictionary<Stage, List<PostProcessLayer>> Layers = new();

	// Layers are rebuilt every frame, so reuse them (and their blit command lists) in creation order
	readonly List<PostProcessLayer> _pool = [];
	int _poolUsed;

	public bool HasLayers => _poolUsed > 0;

	/// <summary>
	/// An effect built this frame reads its motion (<c>Motion::Get</c>: <see cref="MotionBlur"/>), so the renderer resolves its
	/// objects' motion for the frame (<see cref="SceneCamera.ReadsMotionVectors"/>).
	/// </summary>
	public bool ReadsMotionVectors;

	/// <summary>
	/// The layer built last reads objects' motion (<c>Motion::Get</c>): its stage's plan says so (<see cref="StageInputs.Motion"/>),
	/// and the renderer resolves the frame's object motion (<see cref="ReadsMotionVectors"/>). On the main thread, building.
	/// </summary>
	public void LastLayerReadsMotion()
	{
		ReadsMotionVectors = true;
		if ( _poolUsed > 0 ) _pool[_poolUsed - 1].ReadsMotion = true;
	}

	/// <summary>Cleared to be built again since the camera last took these for drawing (<c>CameraComponent.TakePostProcess</c>).</summary>
	internal bool Rebuilt;

	public void Clear()
	{
		Rebuilt = true;
		ReadsMotionVectors = false;
		foreach ( var list in Layers.Values )
			list.Clear();

		_poolUsed = 0;
	}

	/// <summary>
	/// Add a new post process layer to a specific stage
	/// </summary>
	public PostProcessLayer CreateLayer( Stage stage )
	{
		if ( _poolUsed == _pool.Count )
			_pool.Add( new PostProcessLayer() );

		var layer = _pool[_poolUsed++];
		layer.Reset();
		layer.Index = _poolUsed;

		if ( !Layers.TryGetValue( stage, out var list ) )
		{
			list = [];
			Layers[stage] = list;
		}

		list.Add( layer );

		return layer;
	}

	/// <summary>
	/// Called for each stage during this camera's render, with the plan of the view being drawn (<paramref name="plan"/>: what
	/// its output copy took, which the stage skips). This is called on the render thread.
	/// </summary>
	public void OnRenderStage( Stage stage, StagePlan plan = null )
	{
		if ( !Layers.TryGetValue( stage, out var list ) )
			return;

		SortForDrawing( list );

		foreach ( var entry in list )
		{
			// Already run ahead of this stage on its selected queue
			if ( entry.RanEarly )
			{
				entry.RanEarly = false;
				continue;
			}

			// Drawn by the camera's output copy this frame (StagePlan.OutputTonemap, OutputRun)
			if ( plan is not null && plan.TakenByOutput( entry ) ) continue;

			entry.Render();
		}
	}

	/// <summary>
	/// Whether <see cref="OnRenderStage"/> would draw a layer at <paramref name="stage"/>: one that hasn't run early, has
	/// something to draw (not folded into the uber run before it) and isn't <paramref name="plan"/>'s output copy's. On the
	/// render thread, before the stage.
	/// </summary>
	public bool DrawsAt( Stage stage, StagePlan plan = null )
	{
		if ( !Layers.TryGetValue( stage, out var list ) ) return false;

		foreach ( var entry in list )
		{
			if ( !entry.RanEarly && entry.CommandList is not null && (plan is null || !plan.TakenByOutput( entry )) ) return true;
		}

		return false;
	}

	/// <summary>
	/// What the layers that would draw at <paramref name="stage"/> read (<see cref="CommandList.Inputs"/>), with the output
	/// copy's left out (<paramref name="plan"/>). On the render thread, before the stage.
	/// </summary>
	public StageInputs InputsAt( Stage stage, StagePlan plan = null )
	{
		var inputs = StageInputs.None;
		if ( !Layers.TryGetValue( stage, out var list ) ) return inputs;

		foreach ( var entry in list )
		{
			if ( entry.CommandList is null || (plan is not null && plan.TakenByOutput( entry )) ) continue;
			inputs |= entry.CommandList.Inputs;
			if ( entry.ReadsMotion ) inputs |= StageInputs.Motion;
		}

		return inputs;
	}

	/// <summary>What every layer built reads, at any stage (<see cref="InputsAt"/>).</summary>
	public StageInputs Inputs
	{
		get
		{
			var inputs = StageInputs.None;
			foreach ( var stage in Layers.Keys ) inputs |= InputsAt( stage );
			return inputs;
		}
	}

	/// <summary>The stage wasn't run (nothing drew there): the layers that ran early are ready to again, as running it leaves them.</summary>
	public void SkippedStage( Stage stage )
	{
		if ( !Layers.TryGetValue( stage, out var list ) ) return;

		foreach ( var entry in list ) entry.RanEarly = false;
	}

	/// <summary>
	/// Whether a layer can run ahead of <paramref name="stage"/> on <paramref name="queue"/>.
	/// </summary>
	public bool HasEarlyPostProcess( Stage stage, PostProcessQueue queue )
	{
		if ( !Layers.TryGetValue( stage, out var list ) ) return false;

		foreach ( var entry in list )
		{
			if ( entry.EarlyQueue == queue ) return true;
		}

		return false;
	}

	/// <summary>
	/// Run independent layers on their selected queue, in order, ahead of the stage, which then skips them.
	/// Called on the render thread, inside a <see cref="Graphics"/> block for that queue.
	/// </summary>
	public void RenderEarlyPostProcess( Stage stage, PostProcessQueue queue )
	{
		if ( !Layers.TryGetValue( stage, out var list ) ) return;

		SortForDrawing( list );

		foreach ( var entry in list )
		{
			if ( entry.EarlyQueue != queue || entry.RanEarly ) continue;

			entry.Render();
			entry.RanEarly = true;
		}
	}

	/// <summary>
	/// Put a stage's layers in drawing order, leaving a list already in it untouched. The build leaves them in order
	/// (<see cref="FoldUberLayers"/>), and sorting changes a list even then, so a render thread drawing the layers would break
	/// the main thread's reading of them (<see cref="Inputs"/>, for a camera updated mid-frame as a video export's is).
	/// </summary>
	static void SortForDrawing( List<PostProcessLayer> list )
	{
		for ( int i = 1; i < list.Count; i++ )
		{
			if ( list[i - 1].CompareTo( list[i] ) <= 0 ) continue;

			list.Sort();
			return;
		}
	}
}

internal record struct WeightedEffect
{
	public BasePostProcess Effect;
	public float Weight;
	/// <summary>
	/// Structural camera or volume owner for camera effects; null for scene defaults or ordinary effects.
	/// </summary>
	public Component Owner;
}

/// <summary>
/// A layer is placed on a specific Render Stage is ordered relative to other layers on that stage
/// </summary>
internal class PostProcessLayer : IComparable<PostProcessLayer>
{
	public CommandList CommandList;
	public int Order;
	public string Name;

	/// <summary>
	/// Where it may run ahead of its stage (<see cref="BasePostProcess.EarlyQueue"/>), and whether it has this frame.
	/// </summary>
	public PostProcessQueue? EarlyQueue;
	public bool RanEarly;

	/// <summary>Creation order this build: equal orders run in it.</summary>
	public int Index;

	/// <summary>It reads objects' motion (<see cref="PostProcessLayers.LastLayerReadsMotion"/>).</summary>
	public bool ReadsMotion;

	/// <summary>
	/// A standard effect drawn by the uber post pass (<see cref="PostProcessLayers.FoldUberLayers"/>), with its parameters in
	/// <see cref="UberSource"/>; none for a layer with its own command list.
	/// </summary>
	public UberPostEffect Uber;
	public RenderAttributes UberSource;

	/// <summary>The effect's own commands, which the uber pass's draw follows in the same list (bloom's chain).</summary>
	public CommandList UberPrefix;

	/// <summary>Owned by this layer for the uber pass of the run it starts: the run's parameters together.</summary>
	public RenderAttributes UberAttributes;

	/// <summary>The effects of the uber pass run this layer starts and draws; none for any other layer.</summary>
	public UberPostEffect UberRun;

	/// <summary>
	/// Owned by this layer for <see cref="BasePostProcess"/> blits, reused while the layer is.
	/// </summary>
	public CommandList BlitCommandList;

	public void Reset()
	{
		CommandList = null;
		Order = 0;
		Name = null;
		EarlyQueue = null;
		RanEarly = false;
		Index = 0;
		ReadsMotion = false;
		Uber = UberPostEffect.None;
		UberSource = null;
		UberPrefix = null;
		UberRun = UberPostEffect.None;
	}

	public int CompareTo( PostProcessLayer other )
	{
		var order = Order.CompareTo( other.Order );
		return order != 0 ? order : Index.CompareTo( other.Index );
	}

	/// <summary>
	/// Render this layer. Nothing for one folded into the uber pass of the run before it.
	/// </summary>
	public void Render()
	{
		CommandList?.ExecuteOnRenderThread( planned: true );
	}
}

/// <summary>Queue for an independent effect that may run before its normal camera stage.</summary>
internal enum PostProcessQueue
{
	Graphics,
	AsyncCompute
}
