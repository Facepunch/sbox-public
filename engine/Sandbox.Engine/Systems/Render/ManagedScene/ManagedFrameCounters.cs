namespace Sandbox.Rendering;

/// <summary>
/// What the managed scene renderer did in a frame, added up over every camera it rendered: the frame stats
/// (<see cref="Sandbox.Diagnostics.FrameStats"/>, the dev tools's Rendering tab) read these.
/// </summary>
internal struct ManagedFrameCounters
{
	/// <summary>Camera frames the managed renderer rendered.</summary>
	public int Renders;

	/// <summary>Objects in the worlds rendered, those submitted after CPU culling, those too small on screen, and those occlusion culled.</summary>
	public int Objects, ObjectsVisible, ObjectsSizeCulled, ObjectsOcclusionCulled;

	/// <summary>Instanced draws: forward (translucent included), depth prepass, translucent alone, shadow views, and custom objects drawing themselves.</summary>
	public int Draws, DepthDraws, TranslucentDraws, ShadowDraws, CustomDraws;

	/// <summary>Objects drawn, counting every instance of an instanced draw.</summary>
	public int Instances;

	/// <summary>Triangles the forward passes drew.</summary>
	public long Triangles;

	/// <summary>Lights binned for the main views, and shadow views rendered.</summary>
	public int Lights, ShadowViews;

	/// <summary>Main thread time in each phase, in milliseconds, and the worker threads' recording time added up.</summary>
	public double SyncMs, CollectMs, PrepareMs, SetupMs, RecordMs, RecordWaitMs, SubmitMs, WorkerRecordMs;

	/// <summary>Draw calls in every pass.</summary>
	public readonly int TotalDraws => Draws + DepthDraws + ShadowDraws + CustomDraws;

	/// <summary>Main thread time, sync to submit.</summary>
	public readonly double MainThreadMs => SyncMs + CollectMs + PrepareMs + SetupMs + RecordMs + SubmitMs;

	/// <summary>One render's counters, from what Borealis counted (<see cref="global::Borealis.RenderSystem.Stats"/>).</summary>
	internal static ManagedFrameCounters From( in global::Borealis.RenderStats stats ) => new()
	{
		Renders = 1,
		Objects = stats.Objects,
		ObjectsVisible = stats.ObjectsVisible,
		ObjectsSizeCulled = stats.ObjectsSizeCulled,
		ObjectsOcclusionCulled = stats.ObjectsOcclusionCulled,
		Draws = stats.Draws,
		DepthDraws = stats.DepthDraws,
		TranslucentDraws = stats.TranslucentDraws,
		ShadowDraws = stats.ShadowDraws,
		CustomDraws = stats.CustomDraws,
		Instances = stats.Instances,
		Triangles = stats.Triangles,
		Lights = stats.Lights,
		ShadowViews = stats.ShadowViews,
		CollectMs = stats.CollectMs,
		PrepareMs = stats.PrepareMs,
		SetupMs = stats.SetupMs,
		RecordMs = stats.RecordMs,
		RecordWaitMs = stats.RecordWaitMs,
		SubmitMs = stats.SubmitMs,
		WorkerRecordMs = stats.WorkerRecordMs,
	};

	internal void Add( in ManagedFrameCounters other )
	{
		Renders += other.Renders;
		Objects += other.Objects;
		ObjectsVisible += other.ObjectsVisible;
		ObjectsSizeCulled += other.ObjectsSizeCulled;
		ObjectsOcclusionCulled += other.ObjectsOcclusionCulled;
		Draws += other.Draws;
		DepthDraws += other.DepthDraws;
		TranslucentDraws += other.TranslucentDraws;
		ShadowDraws += other.ShadowDraws;
		CustomDraws += other.CustomDraws;
		Instances += other.Instances;
		Triangles += other.Triangles;
		Lights += other.Lights;
		ShadowViews += other.ShadowViews;
		SyncMs += other.SyncMs;
		CollectMs += other.CollectMs;
		PrepareMs += other.PrepareMs;
		SetupMs += other.SetupMs;
		RecordMs += other.RecordMs;
		RecordWaitMs += other.RecordWaitMs;
		SubmitMs += other.SubmitMs;
		WorkerRecordMs += other.WorkerRecordMs;
	}
}

internal static partial class ManagedSceneRendering
{
	[ThreadStatic] static ManagedFrameCounters thisFrame;
	static readonly object completedLock = new();
	static ManagedFrameCounters completed;
	static bool hasCompleted, handedOver;

	/// <summary>
	/// What the managed renderer did last frame. <see cref="ManagedFrameCounters.Renders"/> is 0 when nothing
	/// rendered.
	/// </summary>
	public static ManagedFrameCounters LastFrame { get; private set; }

	/// <summary>
	/// What the managed renderer drew in the frame that just ended, without taking it: the main thread's own counters, or for
	/// a frame handed to the render thread what it completed (the last published frame until it has). Main thread only.
	/// </summary>
	internal static ManagedFrameCounters ThisFrame
	{
		get
		{
			if ( !handedOver ) return thisFrame;
			lock ( completedLock ) return hasCompleted ? completed : LastFrame;
		}
	}

	/// <summary>
	/// Add a camera's counters on the thread recording it.
	/// </summary>
	internal static void Report( in ManagedFrameCounters counters ) => thisFrame.Add( counters );

	internal static ManagedFrameCounters HandOver()
	{
		handedOver = true;
		return TakeFrame();
	}

	internal static void CompleteHandedOver( ManagedFrameCounters counters )
	{
		counters.Add( TakeFrame() );
		lock ( completedLock )
		{
			completed = counters;
			hasCompleted = true;
		}
	}

	static ManagedFrameCounters TakeFrame()
	{
		var counters = thisFrame;
		thisFrame = default;
		return counters;
	}

	/// <summary>
	/// At the start of the main frame, publish the completed inline or handed-over render counters without waiting for drawing.
	/// </summary>
	internal static void EndFrame()
	{
		if ( !handedOver )
		{
			LastFrame = TakeFrame();
			lock ( completedLock ) hasCompleted = false;
			return;
		}

		handedOver = false;
		lock ( completedLock )
		{
			if ( !hasCompleted ) return;
			LastFrame = completed;
			hasCompleted = false;
		}
	}
}
