namespace Borealis;

/// <summary>
/// Supplies renderer settings and receives frame diagnostics. s&amp;box provides these through convars and developer tools.
/// </summary>
public class RenderHost
{
	static RenderHost current = new();

	// The host of the render system whose work this thread is doing (Rendering)
	[ThreadStatic] static RenderHost rendering;

	/// <summary>
	/// Host used to create new render systems. During rendering, each participating thread sees the host captured by its system.
	/// </summary>
	public static RenderHost Current
	{
		get => rendering ?? current;
		set => current = value;
	}

	/// <summary>
	/// Until disposed, this thread works for a render system of <paramref name="host"/>'s: <see cref="Current"/> is it.
	/// </summary>
	internal static RenderingScope Rendering( RenderHost host )
	{
		var previous = rendering;
		rendering = host;
		return new RenderingScope( previous );
	}

	/// <summary>
	/// Puts back the host a thread worked for before <see cref="Rendering"/>.
	/// </summary>
	internal readonly struct RenderingScope( RenderHost previous ) : IDisposable
	{
		public void Dispose() => rendering = previous;
	}

	/// <summary>
	/// The graphics device to render with. A host that renders has to supply one.
	/// </summary>
	public virtual GpuDevice Device => throw new InvalidOperationException( "This RenderHost has no graphics device: set RenderHost.Current to one that does" );

	// Whether this host's type supplies a device (overrides Device), worked out on first use
	bool? suppliesDevice;

	/// <summary>
	/// The host's graphics device, or null if it inherits the default <see cref="Device"/> implementation.
	/// </summary>
	internal GpuDevice DeviceIfAny => (suppliesDevice ??= GetType().GetProperty( nameof( Device ) )?.DeclaringType != typeof( RenderHost )) ? Device : null;

	/// <summary>
	/// Allow contact shadows and AO to run on the async compute queue beside graphics work.
	/// </summary>
	public virtual bool AsyncCompute => true;

	/// <summary>
	/// The application's frame. Views rendered in one frame share shadow maps, which re-render at most once a frame. By
	/// default, how many times <see cref="NextFrame"/> has been called.
	/// </summary>
	public virtual ulong FrameCount => frameCount;

	ulong frameCount;

	/// <summary>
	/// Start the next frame, for a host that doesn't count its own (<see cref="FrameCount"/>).
	/// </summary>
	public void NextFrame() => frameCount++;

	/// <summary>
	/// The time shaders see this frame (<c>g_flTime</c>), in seconds. Null uses the device's clock.
	/// </summary>
	public virtual float? RenderTime => null;

	/// <summary>
	/// How shadows are budgeted and filtered.
	/// </summary>
	public virtual ShadowSettings Shadows { get; } = new();

	/// <summary>
	/// Screen-space shadows from the sun, on top of its shadow maps.
	/// </summary>
	public virtual bool ContactShadows => true;

	/// <summary>
	/// Enable volumetric fog for views whose scene supplies it. Read once per view.
	/// </summary>
	public virtual bool VolumetricFog => true;

	/// <summary>
	/// Fog grid dimensions in froxels, read once per view. Width and height round down to whole thread groups.
	/// </summary>
	public virtual Vector3Int VolumetricFogSize => Borealis.VolumetricFog.DefaultSize;

	/// <summary>
	/// Skip opaque meshes hidden by the depth prepass.
	/// </summary>
	public virtual bool OcclusionCulling => true;

	/// <summary>
	/// How aggregate fragments are occlusion culled.
	/// </summary>
	public virtual FragmentOcclusion FragmentOcclusion => FragmentOcclusion.Compact;

	/// <summary>
	/// What occlusion culling's debug view draws.
	/// </summary>
	public virtual OcclusionDebugView OcclusionDebugView => OcclusionDebugView.Off;

	/// <summary>
	/// Create a target for the occlusion debug view. A null target disables debug output.
	/// </summary>
	internal virtual OcclusionDebugOutput CreateOcclusionDebug() => null;

	/// <summary>
	/// How the early occlusion cull runs.
	/// </summary>
	public virtual OcclusionEarlyCull OcclusionEarlyCull => OcclusionEarlyCull.On;

	/// <summary>
	/// Keep culling against the depth and view from when the freeze started.
	/// </summary>
	public virtual bool OcclusionFrozen => false;

	/// <summary>
	/// How many times a freeze has started. A new freeze drops the last one's depth.
	/// </summary>
	public virtual int OcclusionFreezes => 0;

	/// <summary>
	/// Whether a profiler is recording CPU zones (<see cref="BeginZone"/>).
	/// </summary>
	public virtual bool ProfilesZones => false;

	/// <summary>
	/// Start a CPU profiler zone: a UTF-8 name that lives as long as the process, and an RGBA colour.
	/// </summary>
	public virtual void BeginZone( IntPtr name, uint color ) { }

	/// <summary>
	/// End the zone <see cref="BeginZone"/> started on this thread.
	/// </summary>
	public virtual void EndZone() { }

	/// <summary>
	/// Whether the next frame drawn into a window should describe itself (<see cref="PublishFramePlan"/>).
	/// </summary>
	public virtual bool WantsFramePlan => false;

	/// <summary>
	/// A frame's plan, with its timings, once it's submitted.
	/// </summary>
	public virtual void PublishFramePlan( FramePlan plan ) { }

	/// <summary>
	/// A frame of <paramref name="view"/> drawn into a window is being submitted at <paramref name="ticks"/>. Returns a tag
	/// that names its plan (<see cref="FramePlan.SubmitTag"/>), or 0.
	/// </summary>
	public virtual long Submitting( long ticks, RenderView view ) => 0;

	/// <summary>
	/// A view has been rendered, with these counts and timings.
	/// </summary>
	public virtual void Rendered( in RenderStats stats ) { }

	/// <summary>
	/// Borealis's debug views to draw. Read once a frame.
	/// </summary>
	public virtual DebugViews DebugViews => DebugViews.None;

	/// <summary>
	/// What a frame drawn into a window found while <see cref="DebugViews"/> had any on, for the host to label. The report is
	/// filled again next frame.
	/// </summary>
	public virtual void PublishDebugViews( DebugViewReport report ) { }
}
