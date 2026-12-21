namespace Sandbox;

internal sealed partial class BorealisVulkanRenderBackend
{
	BorealisVulkanFrameThread frameThread;
	BorealisVulkanWindow aheadWindow;
	ulong aheadFrame, aheadDeviceFrame;
	Action startAhead;

	/// <summary>True until the main thread joins the device frame started ahead.</summary>
	internal bool FrameAhead => frameThread?.Pending ?? false;

	/// <summary>
	/// Starts the next device frame and acquires the window image on the frame thread.
	/// Game settings are read on the main thread before handover.
	/// </summary>
	internal void HandOverFrame( BorealisVulkanWindow window )
	{
		if ( !followsFrames || !BorealisVulkanFrameThread.Enabled || lendNext is not null || gpu.IsLost ) return;
		JoinFrameThread();

		var next = Application.FrameCount + 1;
		PrepareNextFrame( next );

		frameThread ??= NewFrameThread( BorealisVulkanFrameThread.Draws );
		aheadFrame = next;
		aheadDeviceFrame = gpu.FrameNumber + 1;
		aheadWindow = window;
		ArmKeepPresenting( window );
		frameThread.HandOver();
	}

	/// <summary>
	/// Hands drawing and presentation to the render thread, followed by the next device frame and acquire.
	/// Returns false when the caller must draw the frame.
	/// </summary>
	internal bool HandOverRenderFrame( BorealisVulkanWindow window, Action draw )
	{
		if ( !followsFrames || !BorealisVulkanFrameThread.Draws || lendNext is not null || gpu.IsLost || list is not null ) return false;
		JoinFrameThread();

		// Replay staged writes before submitting uploads for the next frame.
		var next = Application.FrameCount + 1;
		if ( staged.Count > 0 ) WriteStaged();
		PrepareNextFrame( next );

		frameThread ??= NewFrameThread( renderThread: true );
		renderDraw = draw;
		drawFrame = Application.FrameCount;
		drawCounters = Sandbox.Rendering.ManagedSceneRendering.HandOver();
		aheadFrame = next;
		aheadDeviceFrame = gpu.FrameNumber + 1;
		aheadWindow = window;
		ArmKeepPresenting( window );
		drawn.Reset();
		drawing = true;
		Sandbox.Rendering.RenderSync.RenderThreadDrawing = true;
		Sandbox.Rendering.RenderSync.HandOver();
		frameThread.HandOver();
		return true;
	}

	void PrepareNextFrame( ulong next )
	{
		SubmitUploads( later: true );
		LimitAnisotropy();
		LimitTextureSize();
		BiasMips( next );
		BorealisVulkanFrame.LoadViewTextures();
		services.LoadShadowFilterQuality = Rendering.ShadowMapper.ShadowFilter;
		services.Loading = GameLoading( Sandbox.Engine.GlobalContext.Game?.ActiveScene );
	}

	/// <summary>Waits for drawing, finishes the device frame start and replays staged main-thread work.</summary>
	internal static void JoinRenderThread()
	{
		if ( Default is not BorealisVulkanRenderBackend backend ) return;
		if ( backend.FrameAhead ) backend.FollowFrame();

		// An earlier join may have deferred painting because a block was recording.
		backend.WriteStagedNow();
	}

	/// <summary>Whether the render thread is drawing a frame handed to it: what the frame's end disposes of waits for it.</summary>
	internal static bool DrawingOnRenderThread => Default is BorealisVulkanRenderBackend { Drawing: true };

	Action renderDraw;
	ulong drawFrame;
	Sandbox.Rendering.ManagedFrameCounters drawCounters;
	volatile bool drawing;
	readonly System.Threading.ManualResetEventSlim drawn = new( true, 64 );

	/// <summary>Whether the render thread is drawing a frame handed over (<see cref="HandOverRenderFrame"/>).</summary>
	internal bool Drawing => drawing;

	/// <summary>For the tests: the device's recording state as if the render thread were drawing a frame, or done with it.</summary>
	internal void DrawingForTests( bool on )
	{
		if ( on ) drawn.Reset();
		drawing = on;
		if ( !on ) drawn.Set();
	}

	/// <summary>Frames the render thread drew, and main-thread uses of the device that waited for one, for the tests and stats.</summary>
	internal long FramesDrawnOnThread { get; private set; }

	/// <inheritdoc cref="FramesDrawnOnThread"/>
	internal long MainWaits { get; private set; }

	static readonly Sandbox.Diagnostics.PerformanceStats.Timings RenderThreadDrawTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis render thread draw" );
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings MainWaitTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis main waits for the render thread" );

	/// <summary>
	/// The render thread owns the recording state until drawing finishes. Main-thread device operations outside a block wait
	/// here.
	/// </summary>
	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining )]
	void FromMain()
	{
		if ( ThreadSafe.IsRenderThread ) return;
		if ( drawing ) WaitForDrawing();
		if ( staged.Count > 0 && ThreadSafe.IsMainThread ) WriteStaged();
	}

	// Replay main-thread writes and painting in call order after drawing finishes.
	struct StagedWrite
	{
		public GpuBuffer Buffer;
		public Texture Texture;
		public Action Work;
		public Color? Clear;
		public byte[] InitialPixels;
		public Color? InitialColor;
		public int Offset, Size, At, X, Y, Z, Width, Height, Depth;
	}

	readonly List<StagedWrite> staged = new();
	byte[] stagedBytes = [];
	int stagedUsed;
	bool writingStaged;

	/// <summary>Number of main-thread buffer writes staged during rendering.</summary>
	internal long BufferWritesStaged { get; private set; }

	/// <summary>Number of main-thread texture updates and clears staged during rendering.</summary>
	internal long TextureUpdatesStaged { get; private set; }

	/// <summary>Number of main-thread paint operations staged during rendering.</summary>
	internal long UpdateWorkDeferred { get; private set; }

	/// <summary>Whether the main thread is using the device while the render thread draws a frame (never on the render thread).</summary>
	bool Overlapping => drawing && ThreadSafe.IsMainThread && !ThreadSafe.IsRenderThread;

	int Stage( ReadOnlySpan<byte> bytes )
	{
		if ( stagedUsed + bytes.Length > stagedBytes.Length ) Array.Resize( ref stagedBytes, Math.Max( stagedBytes.Length * 2, Math.Max( 64 << 10, stagedUsed + bytes.Length ) ) );
		bytes.CopyTo( stagedBytes.AsSpan( stagedUsed ) );
		var at = stagedUsed;
		stagedUsed += bytes.Length;
		return at;
	}

	void StageBufferData( GpuBuffer buffer, ReadOnlySpan<byte> bytes, int offset )
	{
		staged.Add( new StagedWrite { Buffer = buffer, Offset = offset, Size = bytes.Length, At = Stage( bytes ) } );
		BufferWritesStaged++;
	}

	void StageTextureUpdate( Texture texture, ReadOnlySpan<byte> data, int x, int y, int z, int width, int height, int depth )
	{
		// With what it was made from, which the engine forgets once this returns (Texture.UpdateInternal): UpdateKept
		staged.Add( new StagedWrite { Texture = texture, InitialPixels = texture.InitialPixels, InitialColor = texture.InitialColor, Size = data.Length, At = Stage( data ), X = x, Y = y, Z = z, Width = width, Height = height, Depth = depth } );
		TextureUpdatesStaged++;
	}

	void StageTextureClear( Texture texture, Color color )
	{
		staged.Add( new StagedWrite { Texture = texture, Clear = color } );
		TextureUpdatesStaged++;
	}

	/// <inheritdoc/>
	internal override void FinishDrawing()
	{
		if ( Overlapping ) FromMain();
	}

	/// <inheritdoc/>
	internal override bool DefersUpdateWork => Overlapping;

	/// <inheritdoc/>
	internal override void DeferUpdateWork( Action work )
	{
		staged.Add( new StagedWrite { Work = work } );
		UpdateWorkDeferred++;
	}

	/// <summary>Replays staged work at the join or before recording the frame output.</summary>
	internal void WriteStagedNow()
	{
		if ( staged.Count > 0 && !drawing && ThreadSafe.IsMainThread && !ThreadSafe.IsRenderThread ) WriteStaged();
	}

	// Painting opens its own block. If a block is active or pending, defer the paint and all later writes to preserve their
	// order.
	void WriteStaged()
	{
		if ( writingStaged ) return;
		writingStaged = true;
		var done = 0;
		try
		{
			for ( ; done < staged.Count; done++ )
			{
				var write = staged[done];
				if ( write.Work is { } work )
				{
					if ( list is not null || lendNext is not null || Graphics.IsActive ) break;
					try
					{
						work();
					}
					catch ( Exception e )
					{
						Log.Error( e );
					}

					continue;
				}

				var bytes = stagedBytes.AsSpan( write.At, write.Size );
				if ( write.Buffer is { } buffer )
				{
					if ( buffer.IsValid ) WriteBufferData( buffer, bytes, write.Offset );
				}
				else if ( write.Clear is { } clear )
				{
					if ( write.Texture is { IsValid: true } cleared && !Cleared( cleared, clear ) ) Release( cleared );
				}
				else if ( write.Texture is { IsValid: true } texture && !UpdateKept( texture, bytes, write.InitialPixels, write.InitialColor, write.X, write.Y, write.Z, write.Width, write.Height, write.Depth ) )
				{
					Release( texture );
				}
			}
		}
		finally
		{
			if ( done >= staged.Count )
			{
				staged.Clear();
				stagedUsed = 0;
			}
			else staged.RemoveRange( 0, done );

			writingStaged = false;
		}
	}

	void WaitForDrawing()
	{
		MainWaits++;
		var waitStart = ThreadSafe.IsMainThread ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
		// The render thread's draw may acquire the window's image itself (not ahead): that part is presentation waiting
		var joining = FramePacingWait.Join( frameThread?.SwapChainWait );
		try
		{
			using ( Sandbox.Rendering.RenderSync.RenderWait() )
			using ( MainWaitTiming.Scope() )
				BorealisVulkanFrameThread.WaitWithoutSyncContext( drawn, LongWait, "render", ref warnedLongWait );
		}
		finally
		{
			joining.End();
		}
		if ( waitStart != 0 )
			BorealisVulkanFrameLatency.Joined( Application.FrameCount, System.Diagnostics.Stopwatch.GetElapsedTime( waitStart ).TotalMilliseconds );
	}

	static readonly TimeSpan LongWait = TimeSpan.FromSeconds( 5 );
	bool warnedLongWait;

	// The present thread may still be using the swap chain when the frame thread calls AcquireAhead.
	void StartAhead()
	{
		var cpuAtStart = ThreadCpuTime.NowMs();
		var frame = renderDraw is not null ? drawFrame : 0;
		try
		{
			StartAheadTimed();
		}
		finally
		{
			Sandbox.Diagnostics.FrameAllocations.RenderFrameDone( frame );
			// CPU time excludes waits for the GPU and swap chain.
			RenderThreadCpuTiming.AddMillisecondsFromAnyThread( ThreadCpuTime.NowMs() - cpuAtStart );
		}
	}

	static readonly Sandbox.Diagnostics.PerformanceStats.Timings RenderThreadCpuTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis render thread CPU" );

	void StartAheadTimed()
	{
		if ( renderDraw is { } draw )
		{
			renderDraw = null;
			BorealisVulkanFrameThread.Doing = "drawing the frame";
			Application.DrawingFrame( drawFrame );
			try
			{
				using ( RenderThreadDrawTiming.Scope() )
				using ( Borealis.Zones.RenderThreadFrame.Start() )
					draw();
				FramesDrawnOnThread++;
			}
			finally
			{
				Sandbox.Rendering.ManagedSceneRendering.CompleteHandedOver( drawCounters );
				Application.DrawingFrame( 0 );
				drawing = false;
				Sandbox.Rendering.RenderSync.RenderThreadDrawing = false;
				drawn.Set();
			}
		}

		BorealisVulkanFrameThread.Doing = "starting the device frame";
		services.BeginDeviceFrame();
		BorealisVulkanFrameThread.Doing = "acquiring the window's image";
		aheadWindow?.AcquireAhead();
		StartKeepPresenting();
	}

	BorealisVulkanFrameThread NewFrameThread( bool renderThread ) => new( startAhead ??= StartAhead, renderThread: renderThread, idle: KeepPresenting ? KeepPresentingIdle : null );

	/// <summary>
	/// Joins the frame thread before running resource cleanup, frame services and timing readbacks on the caller.
	/// </summary>
	void JoinFrameThread()
	{
		if ( frameThread is not { Pending: true } thread || ThreadSafe.IsRenderThread ) return;
		using var timing = FrameStartTiming.Scope();
		StopKeepPresenting();

		// Keep the window available to the frame thread until it finishes the acquire.
		var window = aheadWindow;
		Exception failed = null;
		try
		{
			var joinStart = System.Diagnostics.Stopwatch.GetTimestamp();
			thread.Join();
			BorealisVulkanFrameLatency.Joined( Application.FrameCount, System.Diagnostics.Stopwatch.GetElapsedTime( joinStart ).TotalMilliseconds );
		}
		catch ( Borealis.Vulkan.GpuException e ) when ( e.IsDeviceLost )
		{
			// Said and handled as at the frame's own start; the window acquires again, which throws
			window?.ForgetAhead();
			BorealisVulkanDeviceLost.Check( gpu );
			throw;
		}
		catch ( Exception e )
		{
			// Report the draw, frame start or acquire failure after frame cleanup.
			failed = e;
			FramesFailedOnThread++;
		}
		finally
		{
			aheadWindow = null;
			FinishJoinedFrame();
		}

		if ( failed is not null && BorealisVulkanErrors.ShouldLog( failed ) ) Log.Warning( failed, $"The render thread's frame threw: {failed.Message}" );
	}

	/// <summary>Frames handed to the render thread whose work threw, for the tests and stats.</summary>
	internal long FramesFailedOnThread { get; private set; }

	// Finish any device frame the render thread switched to. If drawing failed before the switch, FollowFrame starts it on
	// the main thread.
	void FinishJoinedFrame()
	{
		var started = gpu.FrameNumber >= aheadDeviceFrame;
		if ( started ) frame = aheadFrame;

		if ( staged.Count > 0 ) WriteStaged();
		EngineLoop.RenderThreadFrameDone();
		ReleaseDeferred();
		FreeModelGeometry();
		FreeCollectedBackings();
		TakeReplacedShaders();
		if ( !started || gpu.IsLost ) return;

		services.BeginFrameServices();
		PublishCopies();
		TimeFrame();
		if ( frame % PipelineCacheSaveFrames == 0 ) FlushPipelineCache();
	}

	/// <summary>
	/// Whether the frame thread, done drawing the frame handed to it, is still starting the next device frame, with nothing
	/// recording here: switching to it (<see cref="WaitForAheadSwitch"/>), or moving resources as it starts it (relocations,
	/// texture replacements: <see cref="Borealis.Vulkan.Device.Moving"/>), which waits for the GPU to finish what it was sent
	/// with the device's gate closed. Uploads begun now wait for that: following players on dxrp, the game's write of a few
	/// sprites waited 2 to 5 ms at the gate about once a second.
	/// </summary>
	bool SwitchingFrame => !drawing && list is null && FrameAhead && (gpu.FrameNumber < aheadDeviceFrame || (gpu.Moving && uploads is null));

	/// <summary>
	/// Waits only for the slot switch so new upload lists belong to the next frame. Joins if the frame thread finishes or
	/// fails.
	/// </summary>
	void WaitForAheadSwitch()
	{
		var spin = new System.Threading.SpinWait();
		while ( gpu.FrameNumber < aheadDeviceFrame && FrameAhead && !gpu.IsLost )
		{
			if ( frameThread.Done ) break;
			spin.SpinOnce();
		}

		if ( gpu.FrameNumber < aheadDeviceFrame ) FollowFrame();
	}

	/// <summary>Join the frame thread and stop it: the window or the backend is going away.</summary>
	internal void StopFrameThread()
	{
		if ( frameThread is null ) return;
		try
		{
			JoinFrameThread();
		}
		finally
		{
			frameThread.Dispose();
			frameThread = null;
			drawing = false;
			Sandbox.Rendering.RenderSync.RenderThreadDrawing = false;
			drawn.Set();
			EngineLoop.RenderThreadFrameDone();
			ReleaseDeferred();
		}
	}
}
