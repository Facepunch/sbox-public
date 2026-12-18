using Borealis.Culling;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Shaders;
using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>Records commands and opens rendering scopes on the first draw or clear that needs them.</summary>
/// <remarks>
/// Frame lists update texture layouts as they record. Parallel lists track their own first and final layouts so
/// submission can insert barriers in queue order.
/// </remarks>
internal sealed partial class BackendContext : GpuContext
{
	/// <summary>Recording state shared by segments that use the same command list.</summary>
	sealed class Session
	{
		public CommandList List;

		/// <summary>Submitted lists must not be discarded by <see cref="End"/>.</summary>
		public bool Submitted;

		/// <summary>The recording thread closed the list in <see cref="FinishRecording"/>.</summary>
		public bool Finished;

		/// <summary>Layout changes become permanent once the device accepts the list.</summary>
		public bool Accepted;

		/// <summary>Original texture layouts for rollback if the frame list is discarded or rejected.</summary>
		public readonly Dictionary<BackendTexture, ImageLayout> Before = new();
		public bool Rendering;
		public BackendTexture Color, Depth;

		/// <summary>The scope's second colour target, the opaque pass's normals and roughness (<see cref="StageTarget.Normals"/>).</summary>
		public BackendTexture Normals;
		public int Slice;
		public bool Srgb;
		public PipelineHandle Pipeline;
		public BackendContext Binder;

		/// <summary>Flush the active context's pending clears before another context records.</summary>
		public BackendContext Active;
		public int BindVersion = -1;

		/// <summary>A new generation on each reset distinguishes successive lists in the same session.</summary>
		public long Started;
		static long started;

		/// <summary>
		/// First and current texture layouts for a parallel list. Frame lists track layouts directly on each texture.
		/// </summary>
		public Dictionary<BackendTexture, (ImageLayout First, ImageLayout Current)> Layouts;

		/// <summary>Resident plans whose entry records the list expands: written again if it never reaches the queue.</summary>
		public readonly List<GpuDrivenPlan> Expanded = new();

		/// <summary>
		/// Attachments whose earlier stores the list has ordered before its next scope: by a barrier since a scope last stored
		/// them. A scope opening on any other waits for their stores, even in the same layout.
		/// </summary>
		public readonly HashSet<BackendTexture> Ordered = new();
		readonly Dictionary<BackendTexture, (ImageLayout First, ImageLayout Current)> layouts = new();
		public readonly List<(BufferHandle Buffer, int Bytes, GpuReadback Callback)> Readbacks = new();

		/// <summary>The list's own scope in <see cref="BackendDevice.PassTimer"/>, -1 if it's not timed.</summary>
		public int TimerScope = -1;

		/// <summary>The timed scope counting statistics in this list, -1 if none: they don't nest.</summary>
		public int Counting = -1;

		/// <summary>Start again on a new list: a context keeps one session and reuses it every frame.</summary>
		public void Reset( CommandList list, bool ownLayouts )
		{
			List = list;
			Started = System.Threading.Interlocked.Increment( ref started );
			Finished = false;
			Rendering = false;
			Color = Depth = null;
			Slice = 0;
			Srgb = false;
			Pipeline = default;
			Binder = Active = null;
			BindVersion = -1;
			layouts.Clear();
			Before.Clear();
			Ordered.Clear();
			Expanded.Clear();
			Layouts = ownLayouts ? layouts : null;
			TimerScope = Counting = -1;
			Submitted = Accepted = false;
		}
	}

	static readonly StringToken ViewConstantsName = new( "PerViewConstantBuffer_t" );
	static readonly StringToken FrameBufferCopyTexture = new( "FrameBufferCopyTexture" );
	static readonly StringToken FrameBufferCopyRectangle = new( "FrameBufferCopyRectangle" );

	readonly BackendDevice device;
	BackendContext frame;
	readonly BackendParameters attributes = new();
	Session recording;
	bool borrowed;
	GpuSemaphore wait, signal;

	// What's bound, which a rendering scope opens on
	StageTarget bound;
	bool boundValid;
	bool clearColor, clearDepth;
	Color clearValue;

	// Carrying a rendering scope across lists (CarryRendering): the first scope may resume the list before's, and scopes
	// suspend for the next list to resume
	bool resumeFirst, suspendScopes;

	// This context's own session, reused each time it records a list of its own
	Session session;

	// Initial texture layouts from the last frame of this shape let workers record expected transitions in their own
	// lists.
	readonly Dictionary<BackendTexture, ImageLayout> plannedLayouts = new();
	int planShape;
	bool planned;

	public BackendContext( BackendDevice device, BackendContext frame )
	{
		this.device = device;
		this.frame = frame;
	}

	Device Gpu => device.Gpu;

	CommandList List => recording?.List ?? throw new InvalidOperationException( "This context isn't recording" );

	public override bool AsyncCompute { get; set; }

	internal override bool GpuScopesEnabled => true;

	internal override bool IsFrame => frame is null;

	internal override bool IsRecording => recording is not null;

	internal override ShaderParameters Attributes => attributes;

	internal override (int Full, int Similar) MaterialBinds => default;

	internal override StageTarget Bound => bound;

	internal override ViewConstantsKey? ViewConstants => viewConstants;
	ViewConstantsKey? viewConstants;

	public override OverlayStencil OverlayStencil { get; set; }

	public override ToolsPass ToolsPass { get; set; }

	public override bool DepthDrawnFirst { get; set; }

	public override bool TwoSided { get; set; }

	public override GpuBuffer<uint> InstanceIds { get; set; }

	public override OcclusionCuller Occlusion { get; set; }

	//
	// Recording and submission
	//

	public override void BeginSegment( GpuContext frame, GpuContext shared )
	{
		if ( this.frame is null || frame is null ) throw new InvalidOperationException( "Only a segment context records a frame's segments" );
		this.frame = (BackendContext)frame;
		Begin( shared );
	}

	public override void Begin( GpuContext shared = null )
	{
		if ( recording is not null ) throw new InvalidOperationException( "Already recording" );

		if ( frame is not null )
		{
			attributes.Clear();
			attributes.Parent = frame.attributes;
			InstanceIds = frame.InstanceIds;
			Transforms = frame.Transforms;
			Occlusion = frame.Occlusion;
		}

		borrowed = shared is not null;
		lender = shared as BackendContext;
		if ( borrowed )
		{
			recording = lender.recording ?? throw new InvalidOperationException( "The shared context isn't recording" );

			// A clear the context before left pending (a pass that drew nothing) happens before this one records
			if ( recording.Active is { } previous && previous != this && previous.recording == recording ) previous.FlushClears();
		}
		else
		{
			// A segment with a list of its own may record while others do: its layouts are its own until it's submitted
			var queue = AsyncCompute && Gpu.Capabilities.AsyncCompute ? QueueType.Compute : QueueType.Graphics;
			recording = session ??= new Session();
			var cmd = Gpu.BeginCommandList( queue, frame is null ? "Borealis frame" : "Borealis segment" );
			cmd.WaitForPipelines = device.WaitsForAllPipelines;
			recording.Reset( cmd, ownLayouts: frame is not null );
			if ( frame is null && device.FrameStartTimestamp is { } stamp )
			{
				device.FrameStartTimestamp = null;
				recording.List.ResetTimestamps( stamp.Queries, stamp.Index, 2 );
				recording.List.WriteTimestamp( stamp.Queries, stamp.Index, PipelineStage.TopOfPipe );
			}

			if ( device.PassTimer is { } timer )
			{
				if ( frame is null ) timer.ResetIn( recording.List );
				recording.TimerScope = timer.Begin( recording.List, recording.List.Name, PassTimer.ScopeKind.List );
			}
		}

		wait = signal = default;
		drawScopes = -1;
		boundValid = false;
		bound = default;
		clearColor = clearDepth = false;
		resumeFirst = suspendScopes = false;
		planned = false;
		viewConstants = null;
		passStateCount = 0;
		if ( frame is null ) viewSetWritten = false;
		OverlayStencil = OverlayStencil.None;
		ToolsPass = ToolsPass.None;
		DepthDrawnFirst = false;
		TwoSided = false;
		SetObjectAttributes( null );
		recording.BindVersion = -1;
		recording.Active = this;
		CensusBegin();
	}

	internal override void FinishRecording()
	{
		// Not a list another context records into, or the census's (it counts at submission)
		if ( recording is null || borrowed || Census || recording.Finished || !recording.List.IsRecording ) return;
		if ( recording.Active is { } last && last != this && last.recording == recording ) return;

		CloseScope();
		device.PassTimer?.End( recording.List, recording.TimerScope );
		recording.List.Close();
		recording.Finished = true;
	}

	public override void Submit()
	{
		if ( recording is null ) return;

		try
		{
			if ( Census ) CensusScope( null, pop: false );

			if ( borrowed )
			{
				// The owner submits; leave the list as a scope boundary for whoever records next
				CloseScope();
				return;
			}

			if ( !recording.Finished )
			{
				if ( recording.Active is { } last && last != this && last.recording == recording ) last.FlushClears();
				CloseScope();
				device.PassTimer?.End( recording.List, recording.TimerScope );
			}
			Span<SyncPoint> waits = stackalloc SyncPoint[1];
			var waitCount = 0;
			if ( wait.Handle != IntPtr.Zero ) waits[waitCount++] = device.PointOf( wait );
			if ( recording.Layouts is not null )
			{
				var fixUpStart = GraphMeasure.Now();
				var fixUpLists = LayoutFixUps;
				using ( Zones.LayoutFixUps.Start() ) SubmitLayoutFixUps( recording, waits[..waitCount] );
				if ( GraphMeasure.Enabled ) GraphMeasure.AddFixUps( GraphMeasure.Now() - fixUpStart, LayoutFixUps != fixUpLists );
			}

			recording.Submitted = true;
			var point = waitCount == 0 && device.BatchSubmits ? Gpu.SubmitLater( recording.List ) : Gpu.Submit( recording.List, waits[..waitCount] );
			recording.Accepted = true;
			recording.Before.Clear();

			// Publish a parallel list's final layouts only after the queue accepts it.
			if ( recording.Layouts is { } own )
			{
				foreach ( var (texture, (_, current)) in own ) texture.Layout = current;
			}
			var readbacks = recording.Readbacks;
			var transferred = 0;
			try
			{
				for ( ; transferred < readbacks.Count; transferred++ )
				{
					var (buffer, bytes, callback) = readbacks[transferred];
					device.AddReadback( point, buffer, bytes, callback );
				}
			}
			finally
			{
				readbacks.RemoveRange( 0, transferred );
			}

			if ( signal.Handle != IntPtr.Zero ) device.Signalled( signal, point );
		}
		finally
		{
			End();
		}
	}

	internal override void CarryRendering( bool fromPrevious, bool intoNext )
	{
		// Only lists of their own, submitted together: a suspended scope can't cross a submission
		var carry = device.CarryScopes && device.BatchSubmits && !borrowed && recording is not null;
		resumeFirst = carry && fromPrevious;
		suspendScopes = carry && intoNext;
	}

	internal override void PlanLayouts( int shape )
	{
		if ( borrowed || recording?.Layouts is null ) return;

		// Another shape of frame: what the lists before leave where is learnt again at submission
		if ( shape != planShape || !device.LayoutPlans ) plannedLayouts.Clear();
		planShape = shape;
		planned = device.LayoutPlans;
	}

	/// <summary>Return the predicted initial layout for this list, using the lender's plan for a shared list.</summary>
	bool PlannedLayout( BackendTexture texture, out ImageLayout layout )
	{
		if ( lender is not null ) return lender.PlannedLayout( texture, out layout );
		layout = default;
		return planned && plannedLayouts.TryGetValue( texture, out layout );
	}

	/// <summary>
	/// For textures missing from the plan, predict the last submitted layout unless it is undefined or presentable.
	/// Submission corrects a missed prediction.
	/// </summary>
	bool UnplannedLayout( BackendTexture texture, out ImageLayout layout )
	{
		layout = texture.Layout;
		var plans = lender is not null ? lender.planned : planned;
		return plans && layout is not (ImageLayout.Undefined or ImageLayout.Present);
	}

	// The context whose list this one records into (Begin's shared), or null
	BackendContext lender;

	/// <summary>
	/// Reconcile the segment's initial layouts in submission order. Fix-ups inherit the segment's queue waits because
	/// work on another queue may still use the textures.
	/// </summary>
	void SubmitLayoutFixUps( Session session, ReadOnlySpan<SyncPoint> waits )
	{
		if ( planned ) plannedLayouts.Clear();

		CommandList fixUps = null;
		var timed = -1;
		try
		{
			foreach ( var (texture, (first, _)) in session.Layouts )
			{
				if ( planned && texture.Layout != ImageLayout.Undefined ) plannedLayouts[texture] = texture.Layout;

				if ( texture.Layout != first )
				{
					if ( fixUps is null )
					{
						fixUps = Gpu.BeginCommandList( session.List.Queue, "Borealis layouts" );
						timed = device.PassTimer?.Begin( fixUps, fixUps.Name, PassTimer.ScopeKind.List ) ?? -1;
					}

					fixUps.Barrier( LayoutBarrier( texture.Handle, texture.Layout, first ) );
				}
			}

			if ( fixUps is not null ) device.PassTimer?.End( fixUps, timed );
		}
		catch
		{
			fixUps?.Discard();
			throw;
		}

		if ( fixUps is null ) return;
		if ( device.BatchSubmits && waits.IsEmpty ) Gpu.SubmitLater( fixUps );
		else Gpu.Submit( fixUps, waits );
		LayoutFixUps++;

		// The fix-ups are the queue's: each texture is where the segment needs it at its start
		foreach ( var (texture, (first, _)) in session.Layouts ) texture.Layout = first;
	}

	/// <summary>Fix-up lists submitted before segments recorded beside others, for tests.</summary>
	internal static int LayoutFixUps;

	/// <summary>Return the latest layout visible to this recorder.</summary>
	internal ImageLayout LayoutOf( BackendTexture texture )
	{
		if ( recording?.Layouts is { } local && local.TryGetValue( texture, out var known ) ) return known.Current;
		return PlannedLayout( texture, out var planned ) ? planned : texture.Layout;
	}

	/// <summary>On first use, record the predicted layout or require <paramref name="start"/> at submission.</summary>
	(ImageLayout First, ImageLayout Current) FirstUse( Dictionary<BackendTexture, (ImageLayout First, ImageLayout Current)> local, BackendTexture texture, ImageLayout start )
	{
		var known = PlannedLayout( texture, out var planned ) ? (planned, planned) : (start, start);
		local[texture] = known;
		return known;
	}

	/// <summary>
	/// Close the current scope and bind the frame's view set for the borrower. The borrower reports texture layouts
	/// with <see cref="SetLayout"/> before <see cref="Reclaim"/>.
	/// </summary>
	internal CommandList Lend()
	{
		CloseScope();

		// The borrower may draw to any of them
		recording.Ordered.Clear();
		BindViewSet( List );
		return List;
	}

	/// <summary>Return the layout for the borrower, registering the first use on a parallel list if needed.</summary>
	internal ImageLayout LendLayout( BackendTexture texture, ImageLayout start )
	{
		if ( recording?.Layouts is not { } local ) return texture.Layout;
		if ( local.TryGetValue( texture, out var known ) ) return known.Current;
		return FirstUse( local, texture, start ).Current;
	}

	/// <summary>Where another recorder left <paramref name="texture"/> in the list it was lent (<see cref="Lend"/>).</summary>
	internal void SetLayout( BackendTexture texture, ImageLayout layout )
	{
		if ( recording?.Layouts is { } local ) local[texture] = (local.TryGetValue( texture, out var known ) ? known.First : PlannedLayout( texture, out var planned ) ? planned : texture.Layout, layout);
		else if ( recording is { } r ) MoveFrameLayout( r, texture, layout );
		else texture.Layout = layout;
	}

	/// <summary>A frame's list moved <paramref name="texture"/>: noted so it can be put back if the list never reaches the queue.</summary>
	static void MoveFrameLayout( Session session, BackendTexture texture, ImageLayout layout )
	{
		session.Before.TryAdd( texture, texture.Layout );
		texture.Layout = layout;
	}

	/// <summary>Carry on recording after a lend: the list's pipeline and sets are another's now, so they're bound again.</summary>
	internal void Reclaim()
	{
		if ( recording is not { } r ) return;
		r.Pipeline = default;
		r.Binder = null;
		r.BindVersion = -1;
		boundValid = false;
	}

	/// <summary>
	/// The layout of a texture a draw samples: as <see cref="LayoutOf"/>, and when a list recorded beside others reads one
	/// it hasn't used yet, it notes that it needs it readable at its start.
	/// </summary>
	internal ImageLayout SampledLayoutOf( BackendTexture texture )
	{
		var local = recording?.Layouts;
		if ( local is not null && local.TryGetValue( texture, out var known ) ) return known.Current;

		var layout = texture.PendingShaderRead ? ImageLayout.ShaderRead
			: PlannedLayout( texture, out var planned ) ? planned : texture.Layout;
		if ( layout == ImageLayout.ShaderRead && local is not null ) local.Add( texture, (layout, layout) );
		return layout;
	}

	public override void End()
	{
		if ( GraphMeasure.Enabled )
		{
			GraphMeasure.AddTransitions( measuredTransitions, measuredTicks, measuredBarriers );
			measuredTransitions = measuredTicks = measuredBarriers = 0;
		}

		if ( !borrowed && recording is { } owned )
		{
			try
			{
				if ( !owned.Submitted )
				{
					owned.Submitted = true;
					owned.List?.Discard();
				}
			}
			finally
			{
				// Thrown away or refused: the textures are where they were before it moved them
				if ( !owned.Accepted )
				{
					foreach ( var (texture, layout) in owned.Before ) texture.Layout = layout;
					owned.Before.Clear();

					// Nor are its resident plans' entry records written: the next setup writes them
					foreach ( var plan in owned.Expanded ) plan.EntryRecordsWritten = false;
				}

				owned.Expanded.Clear();

				// Undelivered readbacks have no data: cancel their callbacks and release their buffers.
				foreach ( var (buffer, _, _) in owned.Readbacks ) Gpu.Destroy( buffer );
				owned.Readbacks.Clear();
			}
		}

		recording = null;
		borrowed = false;
		lender = null;
	}

	public override GpuSemaphore SignalAtEnd()
	{
		if ( signal.Handle != IntPtr.Zero ) throw new InvalidOperationException( "A context signals once" );
		return signal = device.NewSemaphore();
	}

	public override void WaitAtBegin( GpuSemaphore semaphore )
	{
		if ( wait.Handle != IntPtr.Zero ) throw new InvalidOperationException( "A context waits once" );
		wait = semaphore;
	}

	public override void Dispose()
	{
		End();

		if ( viewSet.IsValid ) Gpu.Destroy( viewSet );
		viewSet = default;

		// Its drawers' pipelines (culls, skinning, parameterised dispatches): a closed game's views' contexts kept theirs for good, about 18 a session
		cullDrawer?.Dispose();
		readyDrawer?.Dispose();
		cullDrawer = null;
		readyDrawer = null;
		skinningDrawer?.Dispose();
		skinningDrawer = null;
		dispatchDrawer?.Dispose();
		dispatchDrawer = null;
		residentPipeline = default;
		residentShader = null;
		plannedLayouts.Clear();
		session = null;

		// Its slot in every material object goes back to the cache; recording again takes a new one
		if ( passResolver is not null ) device.MaterialCache.ReleaseSlot( passResolver.Slot );
		passResolver = null;
	}

	//
	// The view set
	//

	// The descriptor ABI's names never change; resolve them once instead of hashing them for every view.
	static readonly (int Binding, BindingType Type, StringToken Name, bool IsEnvironment)[] ViewSetBindings =
		Array.ConvertAll( ShaderAbi.ViewSetBindings, static entry => (entry.Binding, entry.Type, new StringToken( entry.Attribute ), entry.Attribute == ShaderAbi.ViewEnvironment) );
	static readonly (StringToken Name, int Offset, int Size)[] ViewEnvironmentBlocks =
		Array.ConvertAll( ShaderAbi.ViewEnvironmentBlocks, static entry => (new StringToken( entry.Attribute ), entry.Offset, entry.Size) );
	static readonly StringToken[] ViewEnvironmentLookups =
		Array.ConvertAll( ShaderAbi.ViewEnvironmentLookups, static name => new StringToken( name ) );

	// A frame context's view set (ShaderAbi.ViewSet): a new one each frame, the last destroyed once the GPU is done with it
	BindingSetHandle viewSet;
	bool viewSetWritten;
	Binding[] viewBindings;

	/// <summary>
	/// Build and bind the frame's view set from environment constants, named buffers and defaults for missing bindings.
	/// </summary>
	public override void WriteViewSet()
	{
		if ( frame is not null ) throw new InvalidOperationException( "Only a frame context writes the view set" );
		if ( viewSetWritten ) return;
		viewSetWritten = true;

		var cache = device.MaterialCache;
		viewBindings ??= new Binding[ViewSetBindings.Length];
		for ( int i = 0; i < viewBindings.Length; i++ )
		{
			var (binding, type, name, isEnvironment) = ViewSetBindings[i];
			if ( isEnvironment )
			{
				// The environment's blocks, each from the constant buffer set by its name, back to back
				var offset = cache.AllocatePassConstants( ShaderAbi.ViewEnvironmentSize, out var target, out var passBuffer );
				target.Clear();
				foreach ( var (block, blockOffset, blockSize) in ViewEnvironmentBlocks )
				{
					if ( attributes.Get( block ) is not byte[] data ) continue;
					data.AsSpan( 0, Math.Min( data.Length, blockSize ) ).CopyTo( target[blockOffset..] );

					// Cut short or zero-filled: development builds say so, once
					if ( data.Length != blockSize && ShaderDrawer.CheckBindingsByDefault )
						BindingChecks.SayOnce( $"the view environment's {block} block is {blockSize} bytes, and was set with {data.Length}: {(data.Length > blockSize ? "the rest is dropped" : "the rest reads zeros")}" );
				}

				// Then the lookup textures' bindless indices, read through the bindless set
				var lookups = MemoryMarshal.Cast<byte, uint>( target[ShaderAbi.ViewEnvironmentLookupsOffset..] );
				for ( int l = 0; l < ViewEnvironmentLookups.Length; l++ )
				{
					lookups[l] = attributes.Get( ViewEnvironmentLookups[l] ) is BackendTexture texture
						? (uint)texture.BindlessIndex
						: (uint)Math.Max( Gpu.BindlessIndex( device.Defaults.Texture( SpirvImageDimension.Texture2D ) ), 0 );
				}

				viewBindings[i] = Binding.Uniform( binding, passBuffer, offset, ShaderAbi.ViewEnvironmentSize );
				continue;
			}

			var value = attributes.Get( name );
			if ( type == BindingType.UniformBuffer )
			{
				if ( value is byte[] { Length: > 0 } data )
				{
					var size = (data.Length + 15) & ~15;
					var offset = cache.AllocatePassConstants( size, out var target, out var passBuffer );
					target.Clear();
					data.CopyTo( target );
					viewBindings[i] = Binding.Uniform( binding, passBuffer, offset, size );
				}
				else
				{
					viewBindings[i] = Binding.Uniform( binding, device.Defaults.Uniform, 0, ShaderDefaults.UniformSize );
				}
			}
			else
			{
				viewBindings[i] = value is GpuBuffer { Resource: BackendBuffer { Live: true } buffer } ? Binding.Storage( binding, buffer.Handle ) : Binding.Storage( binding, device.Defaults.Storage );
			}
		}

		if ( viewSet.IsValid ) Gpu.Destroy( viewSet );
		viewSet = Gpu.CreateBindingSet( Gpu.ViewSetLayout, viewBindings );
		recording?.List.SetViewSet( viewSet );
	}

	/// <summary>
	/// Frame view set shared with subsequent lists, including post-processing. The handle is default until
	/// <see cref="WriteViewSet"/>.
	/// </summary>
	internal BindingSetHandle FrameViewSet => (frame ?? this).viewSet;

	/// <summary>Bind the frame's view set on <paramref name="list"/>, once it has one.</summary>
	void BindViewSet( CommandList list )
	{
		var owner = frame ?? this;
		if ( owner.viewSet.IsValid ) list.SetViewSet( owner.viewSet );
	}

	//
	// Targets and rendering scopes
	//

	public override void ResetMaterialBind() => ForceRebind();

	void ForceRebind()
	{
		if ( recording is not null ) recording.BindVersion = -1;
	}

	public override void Bind( in StageTarget target )
	{
		if ( boundValid && target.Color == bound.Color && target.Depth == bound.Depth && target.Normals == bound.Normals && target.DepthSlice == bound.DepthSlice && target.SrgbWrite == bound.SrgbWrite )
		{
			bound = target;
			ApplyViewport();
			return;
		}

		FlushClears();
		bound = target;
		boundValid = true;
		if ( recording is { Rendering: true } && !ScopeMatches() ) CloseScope();
		ApplyViewport();
	}

	internal override void RestoreBound()
	{
		Invalidate();
		Bind( bound );
	}

	internal override void Invalidate()
	{
		FlushClears();
		boundValid = false;
		ForceRebind();
	}

	bool ScopeMatches()
	{
		var r = recording;
		return r.Rendering && r.Color == bound.Color && r.Depth == bound.Depth && r.Normals == bound.Normals && r.Slice == bound.DepthSlice && r.Srgb == bound.SrgbWrite;
	}

	/// <summary>
	/// Open a rendering scope on the bound targets, unless one's open on them already: move them to target layouts and
	/// apply pending clears.
	/// </summary>
	bool EnsureScope()
	{
		var r = recording;
		if ( r is null || !boundValid ) return false;
		if ( ScopeMatches() ) return true;
		CloseScope( flushClears: false );

		var color = bound.Color as BackendTexture;
		var depth = bound.Depth as BackendTexture;
		if ( color is null && depth is null ) return false;

		// The opaque pass's normals go beside colour only
		var normals = color is null ? null : bound.Normals as BackendTexture;
		if ( color is not null ) Transition( color, ImageLayout.ColorTarget );
		if ( normals is not null ) Transition( normals, ImageLayout.ColorTarget );
		if ( depth is not null ) Transition( depth, ImageLayout.DepthTarget );

		// Unless it resumes the list before's scope, it loads or clears what scopes before stored: wait for their stores
		if ( !resumeFirst || clearColor || clearDepth )
		{
			OrderStores( color, ImageLayout.ColorTarget );
			OrderStores( normals, ImageLayout.ColorTarget );
			OrderStores( depth, ImageLayout.DepthTarget );
		}

		Span<ColorTarget> colors = stackalloc ColorTarget[2];
		var colorCount = 0;
		if ( color is not null )
		{
			colors[colorCount++] = new ColorTarget
			{
				Texture = color.Handle,
				Srgb = bound.SrgbWrite && BackendDevice.FormatOf( color ).HasSrgb(),
				Load = clearColor ? LoadOp.Clear : LoadOp.Load,
				Store = StoreOp.Store,
				ClearColor = new System.Numerics.Vector4( clearValue.r, clearValue.g, clearValue.b, clearValue.a ),
			};
		}

		// Cleared with colour, to nothing written
		if ( normals is not null )
		{
			colors[colorCount++] = new ColorTarget
			{
				Texture = normals.Handle,
				Load = clearColor ? LoadOp.Clear : LoadOp.Load,
				Store = StoreOp.Store,
			};
		}

		if ( depth is not null && clearDepth ) System.Threading.Interlocked.Increment( ref depth.DepthClears );
		var depthTarget = depth is null ? default : new DepthTarget
		{
			Texture = depth.Handle,
			Layer = bound.DepthSlice,
			Load = clearDepth ? LoadOp.Clear : LoadOp.Load,
			Store = StoreOp.Store,
			ClearDepth = 0,
		};

		// A scope that clears begins anew; one carried from the list before resumes it
		var flags = (resumeFirst && !clearColor && !clearDepth ? RenderingFlags.Resume : RenderingFlags.None) | (suspendScopes ? RenderingFlags.Suspend : RenderingFlags.None);
		resumeFirst = false;
		clearColor = clearDepth = false;
		r.List.BeginRendering( colors[..colorCount], depthTarget, flags );
		r.Rendering = true;
		r.Color = color;
		r.Depth = depth;
		r.Normals = normals;
		r.Slice = bound.DepthSlice;
		r.Srgb = bound.SrgbWrite;
		r.Pipeline = default;
		r.BindVersion = -1;
		ApplyViewport();
		return true;
	}

	void CloseScope( bool flushClears = true )
	{
		// A count ends with its scope: whatever the object draws after that isn't in it, so it can't say hidden
		if ( counting >= 0 )
		{
			countingFor.CountSum++;
			EndCount();
		}

		if ( flushClears ) FlushClears();
		if ( recording is { Rendering: true } r )
		{
			r.List.EndRendering();
			r.Rendering = false;
			Stored( r.Color );
			Stored( r.Normals );
			Stored( r.Depth );
		}
	}

	/// <summary>
	/// Before a scope on <paramref name="attachment"/>, already in <paramref name="layout"/>: order the stores of the scopes
	/// before it, in this list or (for its first scope on it) the lists before, which a layout change would have.
	/// </summary>
	void OrderStores( BackendTexture attachment, ImageLayout layout )
	{
		if ( attachment is null || !recording.Ordered.Add( attachment ) ) return;
		recording.List.Barrier( LayoutBarrier( attachment.Handle, layout, layout ) );
	}

	/// <summary>A scope stored <paramref name="attachment"/>: the next one on it waits for that (<see cref="OrderStores"/>).</summary>
	void Stored( BackendTexture attachment )
	{
		if ( attachment is not null ) recording.Ordered.Remove( attachment );
	}

	// The occlusion query counting an object's draws (BeginCount), or -1
	int counting = -1;
	DrawCallbacks countingFor;

	internal override void BeginCount( DrawCallbacks counted )
	{
		if ( recording is null || !boundValid || (bound.Color is null && bound.Depth is null) ) return;

		var query = device.TakeCount( counted );
		if ( query < 0 ) return;

		// Queries are reset outside rendering
		CloseScope();
		recording.List.ResetQueries( device.Counts, query, 1 );
		if ( !EnsureScope() ) return;
		recording.List.BeginQuery( device.Counts, query );
		counting = query;
		countingFor = counted;
	}

	internal override void EndCount()
	{
		if ( counting < 0 ) return;
		recording.List.EndQuery( device.Counts, counting );
		counting = -1;
		countingFor = null;
	}

	/// <summary>
	/// A clear nothing has drawn after yet: open and close a scope so it happens.
	/// </summary>
	void FlushClears()
	{
		if ( !clearColor && !clearDepth ) return;
		if ( EnsureScope() ) CloseScope( flushClears: false );
		clearColor = clearDepth = false;
	}

	void ApplyViewport()
	{
		if ( recording is not { Rendering: true } r || !ScopeMatches() ) return;
		ApplyViewport( r );
	}

	void ApplyViewport( Session r )
	{
		var rect = bound.Viewport;
		var (width, height) = r.List.RenderSize;
		if ( rect.Width <= 0 || rect.Height <= 0 ) rect = new Rect( 0, 0, width, height );
		// Preserve the requested depth range, including the sky's [0, 0] at the far plane.
		r.List.SetViewport( rect.Left, rect.Top, rect.Width, rect.Height, bound.MinZ, bound.MaxZ );
		r.List.SetScissor( (int)rect.Left, (int)rect.Top, (int)MathF.Ceiling( rect.Width ), (int)MathF.Ceiling( rect.Height ) );
	}

	public override void SetViewport( Rect rect, float minZ = 0, float maxZ = 1 )
	{
		bound = bound with { Viewport = rect, MinZ = minZ, MaxZ = maxZ };
		ApplyViewport();
	}

	public override void Clear( Color color, bool clearColor = true, bool clearDepth = true )
	{
		if ( recording is null || !boundValid ) return;

		// A scope already open on these targets has drawn: clear by reopening it
		if ( recording.Rendering && ScopeMatches() ) CloseScope( flushClears: false );
		this.clearColor |= clearColor && bound.Color is not null;
		this.clearDepth |= clearDepth && bound.Depth is not null;
		clearValue = color;
	}

	public override void ClearDepthRegion( int x, int y, int width, int height )
	{
		if ( recording is null || !boundValid || bound.Depth is not BackendTexture depth ) return;

		// Cache regions can overlap, including in separately recorded lists: the scope waits for the stores before it
		// (OrderStores) and doesn't resume one
		CloseScope();
		System.Threading.Interlocked.Increment( ref depth.DepthClears );
		Transition( depth, ImageLayout.DepthTarget );
		resumeFirst = false;
		if ( EnsureScope() ) List.ClearDepthRegion( x, y, width, height );
	}

	//
	// Layouts: every texture remembers where its last recorded use left it
	//

	// Layout tracking's calls, time and barriers since this context's list began, while measuring (GraphMeasure)
	long measuredTransitions, measuredTicks, measuredBarriers;

	void Transition( BackendTexture texture, ImageLayout layout, bool always = false, int firstMip = 0 )
	{
		if ( texture is null ) return;
		if ( !GraphMeasure.Enabled )
		{
			Move( texture, layout, always, firstMip );
			return;
		}

		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		var moved = Move( texture, layout, always, firstMip );
		measuredTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
		measuredTransitions++;
		if ( moved ) measuredBarriers++;
		if ( GraphMeasure.Listing ) GraphMeasure.Used( recording.List, texture.Handle.Index, texture.Handle.Generation, texture.Name, (int)layout, moved );
	}

	/// <summary>
	/// Move a texture to the layout this list uses, returning whether that took a barrier.
	/// If <paramref name="firstMip"/> is specified, preceding mips are already in the destination layout.
	/// </summary>
	bool Move( BackendTexture texture, ImageLayout layout, bool always, int firstMip )
	{
		// A list recorded beside others: its first use of a texture is what it needs, moved there before it's submitted,
		// unless the plan says where the lists before leave it
		var local = recording.Layouts;
		var known = default( (ImageLayout First, ImageLayout Current) );
		if ( local is not null && !local.TryGetValue( texture, out known ) )
		{
			if ( !PlannedLayout( texture, out var planned ) && !UnplannedLayout( texture, out planned ) )
			{
				local[texture] = (layout, layout);
				return false;
			}

			local[texture] = known = (planned, planned);
		}

		var from = local is null ? texture.Layout : known.Current;
		if ( from == layout && !always ) return false;
		if ( recording.Rendering ) CloseScope();

		// A barrier can't sit between a suspended scope and its resumption: this list's scopes begin anew
		resumeFirst = false;
		recording.List.Barrier( LayoutBarrier( texture.Handle, from, layout ) with { BaseMip = firstMip } );
		if ( firstMip == 0 ) recording.Ordered.Add( texture );
		if ( local is null ) MoveFrameLayout( recording, texture, layout );
		else local[texture] = (known.First, layout);
		return true;
	}

	const MemoryAccess Writes = MemoryAccess.ShaderWrite | MemoryAccess.ColorTargetWrite | MemoryAccess.DepthTargetWrite | MemoryAccess.TransferWrite | MemoryAccess.HostWrite | MemoryAccess.MemoryWrite;
	const PipelineStage Shaders = PipelineStage.VertexShader | PipelineStage.FragmentShader | PipelineStage.ComputeShader;
	const PipelineStage DepthTests = PipelineStage.EarlyFragmentTests | PipelineStage.LateFragmentTests;

	/// <summary>Stages and access masks for a barrier entering or leaving this layout.</summary>
	static (PipelineStage Stages, MemoryAccess Access) UseOf( ImageLayout layout ) => layout switch
	{
		ImageLayout.ColorTarget => (PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetRead | MemoryAccess.ColorTargetWrite),
		ImageLayout.DepthTarget => (DepthTests, MemoryAccess.DepthTargetRead | MemoryAccess.DepthTargetWrite),
		ImageLayout.DepthReadOnly => (DepthTests | Shaders, MemoryAccess.DepthTargetRead | MemoryAccess.ShaderRead),
		ImageLayout.ShaderRead => (Shaders, MemoryAccess.ShaderRead),
		ImageLayout.General => (Shaders, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite),
		ImageLayout.CopySource => (PipelineStage.Transfer, MemoryAccess.TransferRead),
		ImageLayout.CopyDestination => (PipelineStage.Transfer, MemoryAccess.TransferWrite),
		_ => (PipelineStage.None, MemoryAccess.None),
	};

	/// <summary>
	/// Exact barriers wait for the source layout's writes and block the destination layout's users. The swap chain
	/// acquire wait covers transitions from Present.
	/// </summary>
	Borealis.Vulkan.TextureBarrier LayoutBarrier( TextureHandle texture, ImageLayout from, ImageLayout to )
	{
		if ( !device.ExactBarriers )
			return Borealis.Vulkan.TextureBarrier.Transition( texture, from, to, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite );

		var (dstStages, dstAccess) = UseOf( to );
		var (srcStages, srcAccess) = from switch
		{
			ImageLayout.Undefined => (PipelineStage.AllCommands, MemoryAccess.None),
			ImageLayout.Present => (dstStages, MemoryAccess.None),
			_ => UseOf( from ),
		};

		return Borealis.Vulkan.TextureBarrier.Transition( texture, from, to, srcStages, srcAccess & Writes, dstStages, dstAccess );
	}

	/// <summary>As <see cref="LayoutBarrier"/>, for one mip of the first layer.</summary>
	Borealis.Vulkan.TextureBarrier MipBarrier( TextureHandle texture, int mip, ImageLayout from, ImageLayout to ) => LayoutBarrier( texture, from, to ) with { BaseMip = mip, MipCount = 1, LayerCount = 0 };

	static PipelineStage Map( GpuStage stage )
	{
		var stages = PipelineStage.None;
		if ( (stage & GpuStage.DrawIndirect) != 0 ) stages |= PipelineStage.DrawIndirect;
		if ( (stage & GpuStage.VertexInput) != 0 ) stages |= PipelineStage.VertexInput;
		if ( (stage & GpuStage.PreRasterizationShaders) != 0 ) stages |= PipelineStage.PreRasterizationShaders;
		if ( (stage & GpuStage.FragmentShader) != 0 ) stages |= PipelineStage.FragmentShader;
		if ( (stage & GpuStage.EarlyFragmentTests) != 0 ) stages |= PipelineStage.EarlyFragmentTests;
		if ( (stage & GpuStage.LateFragmentTests) != 0 ) stages |= PipelineStage.LateFragmentTests;
		if ( (stage & GpuStage.ColorAttachmentOutput) != 0 ) stages |= PipelineStage.ColorTargetOutput;
		if ( (stage & GpuStage.ComputeShader) != 0 ) stages |= PipelineStage.ComputeShader;
		if ( (stage & GpuStage.Transfer) != 0 ) stages |= PipelineStage.Transfer;
		if ( (stage & GpuStage.AllGraphics) != 0 ) stages |= PipelineStage.AllGraphics;
		return stages;
	}

	static MemoryAccess Map( GpuAccess access )
	{
		var accesses = MemoryAccess.None;
		if ( (access & GpuAccess.IndirectCommandRead) != 0 ) accesses |= MemoryAccess.IndirectRead;
		if ( (access & GpuAccess.IndexRead) != 0 ) accesses |= MemoryAccess.IndexRead;
		if ( (access & GpuAccess.VertexAttributeRead) != 0 ) accesses |= MemoryAccess.VertexRead;
		if ( (access & GpuAccess.UniformRead) != 0 ) accesses |= MemoryAccess.UniformRead;
		if ( (access & (GpuAccess.ShaderRead | GpuAccess.InputAttachmentRead)) != 0 ) accesses |= MemoryAccess.ShaderRead;
		if ( (access & GpuAccess.ShaderWrite) != 0 ) accesses |= MemoryAccess.ShaderWrite;
		if ( (access & GpuAccess.ColorAttachmentRead) != 0 ) accesses |= MemoryAccess.ColorTargetRead;
		if ( (access & GpuAccess.ColorAttachmentWrite) != 0 ) accesses |= MemoryAccess.ColorTargetWrite;
		if ( (access & GpuAccess.DepthStencilAttachmentRead) != 0 ) accesses |= MemoryAccess.DepthTargetRead;
		if ( (access & GpuAccess.DepthStencilAttachmentWrite) != 0 ) accesses |= MemoryAccess.DepthTargetWrite;
		if ( (access & GpuAccess.TransferRead) != 0 ) accesses |= MemoryAccess.TransferRead;
		if ( (access & GpuAccess.TransferWrite) != 0 ) accesses |= MemoryAccess.TransferWrite;
		return accesses;
	}

	static ImageLayout Map( TextureLayout layout ) => layout switch
	{
		TextureLayout.General => ImageLayout.General,
		TextureLayout.ColorAttachment => ImageLayout.ColorTarget,
		TextureLayout.DepthAttachment => ImageLayout.DepthTarget,
		_ => ImageLayout.ShaderRead,
	};

	void Barrier( GpuTexture texture, ImageLayout layout )
	{
		if ( recording is null || texture is not BackendTexture t ) return;
		CloseScope();
		Transition( t, layout, always: true );
	}

	public override void TextureBarrier( GpuTexture texture, GpuStage srcStage, GpuAccess srcAccess, GpuStage dstStage, GpuAccess dstAccess, TextureLayout layout )
	{
		if ( texture is not BackendTexture t ) return;
		Barrier( t, Map( layout ) );

		// The caller's stages too, beyond what the layouts imply (a compute write left in General): a memory barrier beside it
		if ( !device.ExactBarriers || recording is null ) return;
		var (src, dst) = (Map( srcStage ), Map( dstStage ));
		if ( src != PipelineStage.None && dst != PipelineStage.None ) List.Barrier( src, Map( srcAccess ) & Writes, dst, Map( dstAccess ) );
	}

	public override void BarrierToDepthWrite( GpuTexture depth ) => Barrier( depth, ImageLayout.DepthTarget );
	public override void BarrierToComputeRead( GpuTexture depth ) => Barrier( depth, ImageLayout.ShaderRead );
	public override void BarrierComputeToPixelShaderRead( GpuTexture texture ) => Barrier( texture, ImageLayout.ShaderRead );
	public override void BarrierToPixelShaderRead( GpuTexture depth ) => Barrier( depth, ImageLayout.ShaderRead );

	public override void BufferBarrier( GpuBuffer buffer, GpuStage srcStage, GpuAccess srcAccess, GpuStage dstStage, GpuAccess dstAccess )
	{
		if ( recording is null ) return;
		CloseScope();
		var (src, dst) = (Map( srcStage ), Map( dstStage ));
		if ( device.ExactBarriers && src != PipelineStage.None && dst != PipelineStage.None ) List.Barrier( src, Map( srcAccess ) & Writes, dst, Map( dstAccess ) );
		else List.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite );
	}

	//
	// Parameters
	//

	public override void SetViewConstants( in ViewConstants constants, ViewConstantsKey? key )
	{
		SetConstants( ViewConstantsName, constants );
		viewConstants = key;
	}

	internal override void InheritViewConstants( ViewConstantsKey key ) => viewConstants = key;

	public override void SetCombo( StringToken name, int value ) => attributes.SetCombo( name, value );

	public override void Set( StringToken name, GpuTexture value ) => attributes.Set( name, value );

	readonly (StringToken Name, bool Combo)[] passState = new (StringToken, bool)[8];
	int passStateCount;

	public override void SetPassCombo( StringToken name, int value )
	{
		RememberPassState( name, combo: true );
		SetCombo( name, value );
	}

	public override void SetPassAttribute( StringToken name, int value )
	{
		RememberPassState( name, combo: false );
		attributes.Set( name, value );
	}

	void RememberPassState( StringToken name, bool combo )
	{
		for ( int i = 0; i < passStateCount; i++ )
		{
			if ( passState[i].Name.Value == name.Value ) return;
		}

		if ( passStateCount == passState.Length ) throw new InvalidOperationException( "Too many pass combos and attributes" );
		passState[passStateCount++] = (name, combo);
	}

	public override void EndPass()
	{
		for ( int i = 0; i < passStateCount; i++ )
		{
			var (name, combo) = passState[i];
			if ( combo ) attributes.SetCombo( name, 0 );
			else attributes.Set( name, 0 );
		}

		passStateCount = 0;
		OverlayStencil = OverlayStencil.None;
		ToolsPass = ToolsPass.None;
		DepthDrawnFirst = false;
		TwoSided = false;
	}

	public override void SetConstants<T>( StringToken name, in T value ) => attributes.SetData( name, value );

	public override void SetConstantBuffer<T>( StringToken name, IntPtr buffer, in T value ) => attributes.SetData( name, value );

	public override GpuScope BeginGpuScope( string name )
	{
		if ( recording is null ) return default;
		if ( Census ) CensusScope( name, pop: false );
		List.BeginLabel( name );
		if ( device.PassTimer is not { } timer ) return new GpuScope( 1, false );

		// Statistics queries begin and end outside rendering here, so the scope can't straddle one; an outer scope counts for the ones inside
		var count = timer.Statistics && recording.Counting < 0;
		if ( count || timer.SplitRendering && !timer.ListsOnly ) CloseScope();
		var timed = timer.Begin( List, name, PassTimer.ScopeKind.Pass, count );
		if ( count && timer.Counts( timed ) ) recording.Counting = timed;
		if ( timed >= 0 && drawScopes < 0 && BackendDevice.DrawScopesLayer is { } layer && name == layer ) drawScopes = timed;
		return new GpuScope( timed + 2, false );
	}

	public override void EndGpuScope( GpuScope scope )
	{
		if ( recording is null || scope.Marker == IntPtr.Zero ) return;
		if ( Census ) CensusScope( null, pop: true );
		if ( scope.Marker > 1 && device.PassTimer is { } timer )
		{
			var timed = (int)scope.Marker - 2;
			if ( timed == drawScopes ) drawScopes = -1;
			if ( recording.Counting == timed )
			{
				CloseScope();
				recording.Counting = -1;
			}
			else if ( timed >= 0 && timer.SplitRendering ) CloseScope();

			timer.End( List, timed );
		}

		List.EndLabel();
	}

	//
	// Drawing with s&box's shaders: every binding the variant reflects gets the material's value, the attribute
	// of its name from this context's parameters, or a default
	//

	bool DrawByReflection( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int firstInstance, int instances, int depthBias, float slopeScaledDepthBias, bool stripPixelShader, in IndirectDraws indirect )
	{
		if ( material is not BackendMaterial { Shader: { } shader } m || mesh.Geometry is not IBackendGeometry source || !source.Use() ) return false;
		if ( (indirect.InstanceIds ?? InstanceIds?.Resource as BackendBuffer) is not { } instanceIds ) return false;

		var mode = ModeName( shader, shaderMode );
		if ( mode is null ) return false;

		var variant = Variant( m, mode );
		if ( variant?.Vertex?.Bytecode is null ) return false;
		if ( !EnsureScope() ) return false;

		var r = recording;
		var color = r.Color is null ? Format.Unknown : FormatOfTarget( r.Color, r.Srgb );
		var depth = r.Depth is null ? Format.Unknown : BackendDevice.FormatOf( r.Depth );
		var noColor = stripPixelShader || r.Color is null;
		var depthOnly = StripsPixelShader( m, variant, noColor, stripPixelShader, LookupCombo( OpaqueFadeCombo ) is > 0 );
		var geometry = GeometryFor( source, draw );
		var pipeline = device.Pipeline( variant, geometry.Layout, noColor ? Format.Unknown : color, depth, (r.Color ?? r.Depth).Samples, depthOnly, normals: !noColor && r.Normals is not null, tools: noColor ? ToolsPass.None : ToolsPass, stencil: OverlayStencil, waits: waitsForPipelines );

		if ( r.Pipeline != pipeline )
		{
			r.List.SetPipeline( pipeline );
			r.Pipeline = pipeline;
		}

		uncompressedTangentFrame = geometry.UncompressedTangentFrame;
		BindSets( m, variant, depthOnly );
		if ( noColor ) r.List.SetDepthBias( depthBias, slopeScaledDepthBias );
		else if ( variant.State.HasDepthBias ) r.List.SetDepthBias( variant.State.DepthBiasConstant, variant.State.DepthBiasSlope, variant.State.DepthBiasClamp );
		BackendDevice.SetStencilReference( r.List, depth, OverlayStencil, variant.State );

		RecordDraw( r.List, geometry, instanceIds, draw, firstInstance, instances, indirect, variant );
		return true;
	}

	/// <summary>
	/// Keep the pixel shader when it controls depth or coverage. A material's alpha test also overrides a cached
	/// batch's strip flag.
	/// </summary>
	internal static bool StripsPixelShader( BackendMaterial material, ShaderVariant variant, bool noColor, bool stripPixelShader, bool opaqueFade = false )
		=> !material.IsAlphaTest && (stripPixelShader || (noColor && !material.IsTranslucent && !opaqueFade)) && variant.Pixel?.Reflection is not { Discards: true };

	/// <summary>Whether a vertex shader reads nothing of these vertices but their positions.</summary>
	static bool ReadsOnlyPositions( ShaderVariant variant, VertexLayout layout )
	{
		// By index: a foreach over the list would allocate its enumerator every draw
		var inputs = variant.VertexInputs;
		for ( int i = 0; i < inputs.Count; i++ )
		{
			var input = inputs[i];
			if ( input.Semantic != VertexSemantic.Position && layout.Find( input.Semantic, input.SemanticIndex ) is not null ) return false;
		}

		return true;
	}

	/// <summary>Whether the draw being bound has plain normals and tangents (<c>UncompressedTangentFrame</c>).</summary>
	bool uncompressedTangentFrame = true;

	static Format FormatOfTarget( BackendTexture texture, bool srgb )
	{
		var format = BackendDevice.FormatOf( texture );
		return srgb && format.HasSrgb() ? format.Srgb() : format;
	}

	static readonly StringToken ForwardMode = new( "Forward" );

	/// <summary>Resolve a mode token, falling back from Forward to VrForward and then Default.</summary>
	internal static string ModeName( ShaderFile shader, StringToken mode )
	{
		foreach ( var candidate in shader.Modes )
		{
			if ( Token( candidate.Name ).Value == mode.Value ) return candidate.Name;
		}

		if ( mode.Value == ForwardMode.Value )
		{
			foreach ( var candidate in shader.Modes )
			{
				if ( string.Equals( candidate.Name, "VrForward", StringComparison.OrdinalIgnoreCase ) ) return candidate.Name;
			}

			foreach ( var candidate in shader.Modes )
			{
				if ( string.Equals( candidate.Name, "Default", StringComparison.OrdinalIgnoreCase ) ) return candidate.Name;
			}
		}

		// The error shader draws every mode with its one (ShaderFile.Mode)
		return shader.IsErrorShader && shader.Modes.Count > 0 ? shader.Modes[0].Name : null;
	}

	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, StringToken> tokens = new();

	/// <summary>A mode's name from its token, for reports: one this backend has made a token of, else the number.</summary>
	internal static string ModeNameOf( uint mode ) => System.Linq.Enumerable.FirstOrDefault( tokens, t => t.Value.Value == mode ).Key ?? mode.ToString( System.Globalization.CultureInfo.InvariantCulture );

	internal static StringToken Token( string name ) => tokens.GetOrAdd( name, n => new StringToken( n ) );

	/// <summary>
	/// The material's variant for a mode with this context's dynamic combo values (<c>D_*</c>, set as combos).
	/// </summary>
	ShaderVariant Variant( BackendMaterial material, string mode )
	{
		// The key DrawWithMaterialObject uses, made from the values: this path doesn't move the pass state on
		var variant = KeyedVariant( material, mode, gpuDriven: false, out _, byValue: true );
		return TwoSided ? variant?.TwoSided : variant;
	}

	static int? Integer( object value ) => value switch
	{
		int i => i,
		uint u => (int)u,
		bool b => b ? 1 : 0,
		float f => (int)f,
		_ => null,
	};

	/// <summary>
	/// An attribute as floats for constants, in an array this thread reuses by component count.
	/// The caller reads it before its next call.
	/// </summary>
	internal static float[] ScratchFloats( object value )
	{
		switch ( value )
		{
			case int i: return Scratch( 1, i );
			case uint u: return Scratch( 1, u );
			case float f: return Scratch( 1, f );
			case bool b: return Scratch( 1, b ? 1 : 0 );
			case Vector2 v: return Scratch( 2, v.x, v.y );
			case Vector3 v: return Scratch( 3, v.x, v.y, v.z );
			case Vector4 v: return Scratch( 4, v.x, v.y, v.z, v.w );
			case Color c: return Scratch( 4, c.r, c.g, c.b, c.a );
			case Vector2Int v: return Scratch( 2, v.x, v.y );
			case Matrix m:
				var a = Scratch( 16 );
				(a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7]) = (m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24);
				(a[8], a[9], a[10], a[11], a[12], a[13], a[14], a[15]) = (m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44);
				return a;
			default: return null;
		}
	}

	[ThreadStatic] static float[][] scratchFloats;

	static float[] Scratch( int count, float x = 0, float y = 0, float z = 0, float w = 0 )
	{
		scratchFloats ??= new float[17][];
		var array = scratchFloats[count] ??= new float[count];
		if ( count <= 4 )
		{
			array[0] = x;
			if ( count > 1 ) array[1] = y;
			if ( count > 2 ) array[2] = z;
			if ( count > 3 ) array[3] = w;
		}

		return array;
	}

	/// <summary>
	/// Bind a variant's sets 0 to 3 for a draw with <paramref name="material"/>.
	/// </summary>
	void BindSets( BackendMaterial material, ShaderVariant variant, bool depthOnly )
	{
		var r = recording;
		BindViewSet( r.List );
		var defaults = device.Defaults;
		Span<Binding> bindings = stackalloc Binding[64];

		for ( int set = 0; set < variant.Sets.Length; set++ )
		{
			if ( !variant.Sets[set].IsValid ) continue;
			if ( set == ShaderAbi.FragmentSet && depthOnly ) continue;

			var count = 0;
			foreach ( var resource in variant.ResourceSpan )
			{
				if ( resource.Set != set ) continue;
				if ( count == bindings.Length ) throw new InvalidOperationException( $"{variant} binds more than {bindings.Length} resources in set {set}" );

				var stage = set == ShaderAbi.FragmentSet ? variant.Pixel : variant.Compute ?? variant.Vertex;
				bindings[count++] = resource.Kind switch
				{
					ShaderResourceKind.MaterialConstants => MaterialConstants( material, stage, resource.Binding ),
					ShaderResourceKind.ConstantBuffer => ConstantBuffer( stage, resource ),
					ShaderResourceKind.Buffer => Lookup( Token( resource.Name ) ) is GpuBuffer { Resource: BackendBuffer { Live: true } buffer }
						? Binding.Storage( resource.Binding, buffer.Handle )
						: defaults.For( resource ),
					ShaderResourceKind.Texture => Texture( material, resource ),
					_ => defaults.For( resource ),
				};
			}

			r.List.SetBindings( set, variant.Sets[set], bindings[..count] );
		}

		// Pixel set skipped for depth-only draws: the pipeline has no pixel shader
		r.Binder = null;
	}

	/// <summary>
	/// A stage's material constants, from the material and this context's attributes over the shader's defaults, in
	/// upload memory.
	/// </summary>
	Binding MaterialConstants( BackendMaterial material, ShaderStage stage, int binding )
	{
		var size = stage.MaterialBuffer.Size;
		var allocation = List.AllocateUpload( size, Gpu.Capabilities.UniformAlignment );
		WriteMaterialConstants( material, stage, uncompressedTangentFrame, allocation.Data[..size] );
		return Binding.Uniform( binding, allocation.Buffer, allocation.Offset, size );
	}

	void WriteMaterialConstants( BackendMaterial material, ShaderStage stage, bool uncompressedTangentFrame, Span<byte> buffer )
	{
		buffer.Clear();
		var features = material.Features;
		for ( int i = 0; i < stage.MaterialConstants.Length; i++ )
		{
			var variable = stage.MaterialConstants[i].Variable;
			if ( variable.Source == VariableSource.Attribute && ShadowHint( variable.Attribute ) && stage.GpuDriven ) continue;
			var value = variable.Source switch
			{
				VariableSource.Material or VariableSource.MaterialAndExpression => material.Value( variable.Name ),
				VariableSource.ShaderVersion => Scratch( 1, material.ShaderVersion ),
				// Per draw from its vertex layout, as native's BindModelDrawCall sets it
				VariableSource.Attribute when variable.Attribute == "UncompressedTangentFrame" => Scratch( 1, uncompressedTangentFrame ? 1 : 0 ),
				VariableSource.Attribute => ScratchFloats( Lookup( Token( variable.Attribute ) ) ),
				_ => null,
			};
			stage.WriteMaterialConstant( buffer, i, value, features );
		}
	}

	/// <summary>
	/// A constant buffer the engine fills, copied into upload memory at the size the shader was compiled with; zeros
	/// if it was never set.
	/// </summary>
	Binding ConstantBuffer( ShaderStage stage, in ShaderResource resource )
	{
		var data = Lookup( Token( resource.Name ) ) as byte[];
		var size = data?.Length ?? 0;
		foreach ( var layout in stage.Program.ConstantBuffers )
		{
			if ( layout.Name == resource.Name ) size = Math.Max( size, layout.Size );
		}

		if ( size == 0 ) return device.Defaults.For( resource );

		size = (size + 15) & ~15;
		var allocation = List.AllocateUpload( size, Gpu.Capabilities.UniformAlignment );
		allocation.Data.Clear();
		data?.CopyTo( allocation.Data );
		return Binding.Uniform( resource.Binding, allocation.Buffer, allocation.Offset, size );
	}

	/// <summary>
	/// A texture: the material's for material variables, else the attribute of its name, when it's ready to sample
	/// and the shape the shader expects; a default otherwise.
	/// </summary>
	Binding Texture( BackendMaterial material, in ShaderResource resource )
	{
		BackendTexture texture = null;
		if ( resource.Variable.Source == VariableSource.Material ) material.Textures.TryGetValue( resource.Variable.Name, out texture );
		else texture = Lookup( Token( resource.Name ) ) as BackendTexture;

		// The same checks as material objects' bindings, a texture of the wrong shape said in development builds
		return TextureBinding( Gpu, device.Defaults, texture, texture is { IsValid: true } ? SampledLayoutOf( texture ) : ImageLayout.Undefined, resource );
	}

	//
	// Transfers
	//

	bool batchingBufferUploads;

	internal override void BeginBufferUploadBatch()
	{
		if ( recording is null ) return;
		CloseScope();
		List.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryRead, PipelineStage.Transfer, MemoryAccess.TransferWrite );
		batchingBufferUploads = true;
	}

	internal override void EndBufferUploadBatch()
	{
		if ( !batchingBufferUploads ) return;
		batchingBufferUploads = false;
		List.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead );
	}

	public override void UploadBuffer<T>( GpuBuffer buffer, ReadOnlySpan<T> data, int offsetBytes )
	{
		if ( recording is null || buffer.Resource is not BackendBuffer target ) return;
		if ( batchingBufferUploads )
		{
			List.UpdateBuffer( target.Handle, MemoryMarshal.AsBytes( data ), offsetBytes );
			return;
		}

		CloseScope();
		List.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryRead, PipelineStage.Transfer, MemoryAccess.TransferWrite );
		List.UpdateBuffer( target.Handle, MemoryMarshal.AsBytes( data ), offsetBytes );
		List.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead );
	}

	public override bool FillBuffer( GpuBuffer buffer, uint value )
	{
		if ( recording is null || buffer.Resource is not BackendBuffer target ) return false;
		CloseScope();
		List.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryRead, PipelineStage.Transfer, MemoryAccess.TransferWrite );
		List.FillBuffer( target.Handle, value );
		List.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead );
		return true;
	}

	public override void ReadBuffer( GpuBuffer buffer, int offset, int bytes, GpuReadback callback )
	{
		if ( recording is null || buffer.Resource is not BackendBuffer source ) return;
		CloseScope();

		var readback = Gpu.CreateBuffer( new BufferInfo { Size = bytes, Memory = MemoryLocation.Readback, Name = "Borealis readback" } );
		List.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead );
		List.CopyBuffer( source.Handle, offset, readback, 0, bytes );
		List.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Host, MemoryAccess.HostRead );
		recording.Readbacks.Add( (readback, bytes, callback) );
	}

	public override void CopyTexture( GpuTexture source, GpuTexture destination, int slices )
	{
		if ( recording is null || source is not BackendTexture from || destination is not BackendTexture to ) return;
		CloseScope();
		Transition( from, ImageLayout.CopySource, always: true );
		Transition( to, ImageLayout.CopyDestination, always: true );

		// A multisampled source into a single-sampled copy (the frame buffer copy refraction reads) is resolved
		if ( from.Samples > 1 && to.Samples <= 1 ) List.ResolveTexture( from.Handle, to.Handle );
		else List.CopyTexture( from.Handle, to.Handle, 0, Math.Max( slices, 1 ) );
	}

	/// <summary>Recorded with the rest of the work, rather than the device's clear, which waits for the GPU.</summary>
	public override void ClearTexture( GpuTexture texture, Color color )
	{
		if ( recording is null || texture is not BackendTexture t ) return;
		CloseScope();
		Transition( t, ImageLayout.CopyDestination, always: true );
		List.ClearTexture( t.Handle, new System.Numerics.Vector4( color.r, color.g, color.b, color.a ) );
	}

	public override void CopyTextureRegion( GpuTexture source, GpuTexture destination, int sourceX, int sourceY, int destinationX, int destinationY, int width, int height )
	{
		if ( recording is null || source is not BackendTexture from || destination is not BackendTexture to ) return;
		CloseScope();
		Transition( from, ImageLayout.CopySource, always: true );
		Transition( to, ImageLayout.CopyDestination, always: true );
		List.CopyTextureRegion( from.Handle, to.Handle, sourceX, sourceY, destinationX, destinationY, width, height );
	}

	public override void CopyToOutput( in RenderOutput output, Rect viewport )
	{
		// Only texture outputs: windows present what a ViewTarget holds themselves (BackendDevice.Unwrap)
		if ( recording is null || output.Texture is not BackendTexture texture || output.Target?.Resolved is not BackendTexture source ) return;
		CloseScope();
		Invalidate();

		Transition( source, ImageLayout.CopySource, always: true );
		Transition( texture, ImageLayout.CopyDestination, always: true );
		var rect = ((int)viewport.Left, (int)viewport.Top, (int)viewport.Width, (int)viewport.Height);
		List.Blit( source.Handle, rect, texture.Handle, rect );
	}

	public override GpuTexture OutputColor( in RenderOutput output, out bool srgbWrite )
	{
		if ( output.Texture is { } texture )
		{
			srgbWrite = !texture.Format.IsFloat();
			return output.Scratch ?? texture;
		}

		srgbWrite = output.Target.SrgbWrite;
		return output.Target.Samples > 1 ? output.Target.Resolved : output.Target.Color;
	}

	public override void Resolve( in RenderOutput output )
	{
		if ( recording is null || output.Target is not { Samples: > 1 } target ) return;
		var (source, destination) = (target.Color as BackendTexture, target.Resolved as BackendTexture);
		if ( !ResolveWeighted( source, destination, 0, 0 ) ) ResolveInto( source, destination );
	}

	public override void ResolveScratch( in RenderOutput output, RectInt viewport )
	{
		if ( recording is null || output.Scratch is not BackendTexture scratch || output.Texture is not BackendTexture texture ) return;
		if ( viewport.Width <= 0 || viewport.Height <= 0 ) return;
		Invalidate();
		CloseScope();
		Transition( scratch, ImageLayout.CopySource, always: true );
		Transition( texture, ImageLayout.CopyDestination, always: true );
		List.ResolveTextureRegion( scratch.Handle, texture.Handle, (viewport.Left, viewport.Top, viewport.Width, viewport.Height) );
	}

	void ResolveInto( BackendTexture source, BackendTexture destination )
	{
		if ( source is null || destination is null ) return;
		CloseScope();
		Transition( source, ImageLayout.CopySource, always: true );
		Transition( destination, ImageLayout.CopyDestination, always: true );
		List.ResolveTexture( source.Handle, destination.Handle );
	}

	GpuTexture frameBufferCopy;
	Rect frameBufferCopyViewport;
	bool frameBufferCopied, frameBufferMadeBefore;

	public override void BeginFrameBufferReads( GpuTexture copy, Rect viewport, bool madeBefore = false )
	{
		frameBufferCopy = copy;
		frameBufferCopyViewport = viewport;
		frameBufferCopied = false;
		frameBufferMadeBefore = madeBefore;
		FrameBufferReadArea = FrameBufferReadArea.All;
	}

	public override void EndFrameBufferReads() => frameBufferCopy = null;

	public override void CopyFrameBuffer()
	{
		if ( recording is null || frameBufferCopied || frameBufferCopy is not BackendTexture copy || bound.Color is not BackendTexture source ) return;
		frameBufferCopied = true;

		// Made by an earlier part of the layer, in a list submitted before this one, which left it readable. Timed on its own,
		// its mips (and mask) apart
		var scope = frameBufferMadeBefore ? default : BeginGpuScope( "Frame Buffer Copy" );
		var viewport = frameBufferCopyViewport;

		// With mips, the depth-aware mask, made with the copy in one pass where it can be; then the mips for blurred refraction
		var masked = !frameBufferMadeBefore && device.FrameBufferCopyMips && copy.Mips > 1;
		if ( !frameBufferMadeBefore && !(masked && CopyFrameBufferMasked( source, copy, viewport )) )
		{
			int x = (int)viewport.Left, y = (int)viewport.Top;
			if ( !ResolveWeighted( source, copy, x, y ) )
			{
				CloseScope();
				Transition( source, ImageLayout.CopySource, always: true );
				Transition( copy, ImageLayout.CopyDestination, always: true );
				if ( source.Samples > 1 )
					List.ResolveTexture( source.Handle, copy.Handle, (x, y, copy.Width, copy.Height) );
				else if ( source.Format == copy.Format )
					List.CopyTextureRegion( source.Handle, copy.Handle, x, y, 0, 0, copy.Width, copy.Height );
				else
					List.Blit( source.Handle, (x, y, copy.Width, copy.Height), copy.Handle, (0, 0, copy.Width, copy.Height), Filter.Nearest );
			}
			if ( masked ) MaskFrameBufferCopy( copy, viewport, null );
		}

		if ( masked )
		{
			var mips = BeginGpuScope( "Frame Buffer Copy Mips" );
			GenerateFrameBufferCopyMips( copy, viewport );
			EndGpuScope( mips );
		}

		// Then readable by the draws after it: they bind only what's readable
		Transition( copy, ImageLayout.ShaderRead );

		EndGpuScope( scope );

		attributes.Set( FrameBufferCopyTexture, frameBufferCopy );
		attributes.Set( FrameBufferCopyRectangle, new Vector4( 0, 0, viewport.Width / frameBufferCopy.Width, viewport.Height / frameBufferCopy.Height ) );
	}

	//
	// What only Source 2 has: skipped, as the headless device skips a mesh with no geometry
	//

	public override bool BindVertexCacheIds( RenderMesh mesh, in RenderMesh.Draw draw ) => false;
	public override bool BindGeometry( RenderMesh mesh, in RenderMesh.Draw draw ) => false;

	public override bool SetRenderState( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int depthBias = 0, float slopeScaledDepthBias = 0, bool stripPixelShader = false, bool vertexCache = false ) => false;

	/// <summary>
	/// Set the starting instance ID for custom draws recorded on the lent list. Ordinary model draws bind their own
	/// instance IDs.
	/// </summary>
	public override void BindInstances( int stream, int firstInstance )
	{
		if ( stream == 1 ) boundFirstInstance = firstInstance;
	}

	int boundFirstInstance;

	/// <summary>
	/// Custom draws index the frame's transform buffer through TEXCOORD13 in the instance stream. Handles are default
	/// until the frame uploads its transforms.
	/// </summary>
	internal (BufferHandle Transforms, BufferHandle Ids, long Offset) LentInstances
	{
		get
		{
			var transforms = attributes.Get( TransformBufferName ) is GpuBuffer { Resource: BackendBuffer buffer } ? buffer.Handle : default;
			if ( InstanceIds?.Resource is not BackendBuffer ids ) return (transforms, default, 0);
			return (transforms, ids.Handle, boundFirstInstance * (long)sizeof( uint ));
		}
	}

	static readonly StringToken TransformBufferName = new( "g_TransformBuffer" );

	/// <summary>
	/// Run a compute shader over <paramref name="x"/> by <paramref name="y"/> by <paramref name="z"/> threads (divided
	/// by its thread group size, as native does), with its bindings from this context's parameters.
	/// </summary>
	public override void Dispatch( GpuMaterial computeShader, int x, int y, int z )
	{
		if ( recording is null || computeShader is not BackendMaterial { Shader: { } shader } m ) return;
		if ( shader[ShaderProgramType.Compute] is null || shader.Modes.Count == 0 ) return;
		device.NoteUse( m );

		var variant = Variant( m, shader.Modes[0].Name );
		if ( variant?.Compute?.Bytecode is null ) return;

		CloseScope();
		if ( device.MaterialObjects )
		{
			DispatchWithMaterialObject( m, variant, x, y, z );
			return;
		}

		var r = recording;
		var pipeline = device.ComputePipeline( variant );
		r.List.SetPipeline( pipeline );
		r.Pipeline = default;
		BindSets( m, variant, depthOnly: false );

		var (gx, gy, gz) = variant.Compute.Bytecode.ThreadGroupSize;
		r.List.Dispatch( (x + Math.Max( gx, 1 ) - 1) / Math.Max( gx, 1 ), (y + Math.Max( gy, 1 ) - 1) / Math.Max( gy, 1 ), (z + Math.Max( gz, 1 ) - 1) / Math.Max( gz, 1 ) );
	}

	readonly List<BackendTexture> fullscreenTextures = new();

	/// <summary>
	/// Draw a clip-space quad using the supplied parameters over the context's attributes. The material's first mode is
	/// the fallback.
	/// </summary>
	public override void DrawFullscreen( GpuMaterial material, ShaderParameters parameters, StringToken shaderMode ) => Fullscreen( material, parameters, shaderMode );

	public override bool DrawFullscreenNow( GpuMaterial material, ShaderParameters parameters, StringToken shaderMode )
		=> Fullscreen( material, parameters, shaderMode ) && recording is not null && !recording.List.SkippingDraws;

	internal override bool DrawFullscreenWaiting( GpuMaterial material, ShaderParameters parameters, StringToken shaderMode )
	{
		waitsForPipelines = true;
		using var stages = PassModules.WaitHere();
		try
		{
			return DrawFullscreenNow( material, parameters, shaderMode );
		}
		finally
		{
			waitsForPipelines = false;
		}
	}

	// Set while a draw that must happen records (DrawFullscreenWaiting): its pipeline is made before it draws
	bool waitsForPipelines;

	internal override bool DrawFullscreenInstances( GpuMaterial material, ShaderParameters parameters, StringToken shaderMode, int instances )
		=> Fullscreen( material, parameters, shaderMode, instances ) && recording is not null && !recording.List.SkippingDraws;

	bool Fullscreen( GpuMaterial material, ShaderParameters parameters, StringToken shaderMode, int instances = 1 )
	{
		if ( recording is null || material is not BackendMaterial { Shader: { } shader } || shader.Modes.Count == 0 ) return false;
		device.NoteUse( material );

		// The mode's name is looked up once per shader: the lookup walks the shader's modes, whose enumerator is an allocation
		var mode = CachedModeName( shader, shaderMode ) is null ? Token( shader.Modes[0].Name ) : shaderMode;

		// What it samples is read where it was drawn: a frame's colour, moved there first, as Source 2's blit does
		if ( parameters is BackendParameters own )
		{
			fullscreenTextures.Clear();
			own.TexturesInto( fullscreenTextures );
			foreach ( var texture in fullscreenTextures ) Transition( texture, ImageLayout.ShaderRead );
			fullscreenTextures.Clear();
		}

		var quad = device.FullscreenQuad;
		SetObjectAttributes( parameters );
		var drew = DrawModel( material, mode, quad, quad.DrawsForLod( 0 )[0], 0, instances );
		SetObjectAttributes( null );
		return drew;
	}

	public override void DrawIndexedInstanced( in RenderMesh.Draw draw, int instanceCount ) { }
}
