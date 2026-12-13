namespace Borealis;

/// <summary>
/// Child views can leave workers recording while the parent resumes its own segments.
/// The parent submits each child and runs its <see cref="AfterSubmit"/> callbacks before submitting the remaining parent segments.
/// </summary>
public sealed partial class RenderSystem
{
	/// <summary>Whether child views are left to finish after their workers. <c>BOREALIS_DEFERCHILD=0</c> turns it off.</summary>
	internal static bool LeaveChildrenUnfinished { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_DEFERCHILD" ) != "0";

	// State retained between Record and Finish.
	struct Unfinished
	{
		public RenderWorld World;
		public RenderView View;
		public RenderStats Stats;
		public long Start, Collected, Prepared, AllocStart, AllocCollected, AllocPrepared;
		public FramePlan Plan;
		public RenderFrame SkyFrame;
		public bool Window;
		public RenderSystem Parent;

		// Left by a top-level frame (FinishesWhenAsked): no parent finishes it
		public bool Alone;
	}

	Unfinished unfinished;

	// This system's own deferred children, oldest first. Allocated only by a system that actually defers a child.
	List<RenderSystem> deferredChildren;

	readonly List<(Action<GpuTexture> Action, GpuTexture Texture)> afterSubmit = new();

	/// <summary>
	/// Allow deferred submission when the parent consumes the child view in a later draw.
	/// </summary>
	internal bool MayFinishLater { get; set; }

	/// <summary>
	/// Defer a top-level frame until <see cref="FinishLeft"/> or the next frame. Callers finish independent views in submission order.
	/// </summary>
	internal bool FinishesWhenAsked { get; set; }

	/// <summary>Whether the frame being recorded is left to finish after its workers: a child view's, not a window's.</summary>
	bool LeavesUnfinished( in RenderOutput output ) => LeaveChildrenUnfinished && !output.Window
		&& (MayFinishLater && recordingHere is not null || FinishesWhenAsked && recordingHere is null);

	/// <summary>Finish the top-level frame this system left (<see cref="FinishesWhenAsked"/>): wait for its workers and submit it.</summary>
	internal void FinishLeft()
	{
		if ( unfinished.World is not null && unfinished.Alone ) Finish();
	}

	/// <summary>Whether this system's last frame is still waiting for its workers.</summary>
	internal bool IsUnfinished => unfinished.World is not null;

	/// <summary>
	/// Run the callback after the current frame is submitted, or immediately if it has already been submitted.
	/// If it makes the texture readable, the parent can already record draws sampling it.
	/// </summary>
	internal void AfterSubmit( Action<GpuTexture> action, GpuTexture texture, bool makesReadable = false )
	{
		ArgumentNullException.ThrowIfNull( action );
		if ( unfinished.World is null )
		{
			action( texture );
			return;
		}

		afterSubmit.Add( (action, texture) );
		if ( makesReadable ) texture.PendingShaderRead = true;
	}

	void RunAfterSubmit()
	{
		try
		{
			foreach ( var (action, texture) in afterSubmit ) action( texture );
		}
		finally
		{
			ClearAfterSubmit();
		}
	}

	void ClearAfterSubmit()
	{
		foreach ( var (_, texture) in afterSubmit ) texture.PendingShaderRead = false;
		afterSubmit.Clear();
	}

	/// <summary>
	/// Finish descendants before parents and siblings in recording order. Propagate the first failure after finishing all children.
	/// </summary>
	void FinishChildren()
	{
		Exception failed = null;
		while ( deferredChildren is { Count: > 0 } children )
		{
			try
			{
				children[0].Finish();
			}
			catch ( Exception e )
			{
				failed ??= e;
			}
		}
		if ( failed is not null ) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw( failed );
	}
}
