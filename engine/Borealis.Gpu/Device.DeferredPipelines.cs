using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Gpu;

/// <summary>The part manifest's lines read, parts queued from it, lines dropped and parts recorded (<see cref="Device.PartManifest"/>).</summary>
public readonly record struct PartManifestStats( int Loaded, int Queued, int Dropped, int Recorded );

/// <summary>Pipelines made on workers while their draws were skipped (<see cref="Device.DeferredPipelines"/>).</summary>
public readonly record struct DeferredPipelineStats( int Made, int Pending, int Failed, double AverageMs, double MaxMs, double AverageFrames, long SkippedDraws, long FramesWithSkips );

/// <summary>Builds deferred graphics pipelines and prepares pipeline parts on worker threads.</summary>
public sealed unsafe partial class Device
{
	// Prioritize skipped draws, then recorded parts, then guesses.
	readonly List<(PipelineHandle Handle, GraphicsPipelineInfo Info, ulong Layout, ulong Frame, long Requested)> buildQueue = new();
	readonly PriorityQueue<(GraphicsPipelineInfo Info, PipelineParts Parts, string Line), int> prepareQueue = new();
	readonly PriorityQueue<(GraphicsPipelineInfo Info, PipelineParts Parts, string Line), int> speculativeQueue = new();

	// A spare builder can compile a deferred pipeline's fragment part in parallel.
	readonly Queue<(GraphicsPipelineInfo Info, PipelineParts Parts, string Line)> urgentQueue = new();

	// Pipelines made ahead of any draw (CreateGraphicsPipelineAhead): after everything else, the lowest order first
	readonly PriorityQueue<(PipelineHandle Handle, GraphicsPipelineInfo Info, ulong Layout), int> aheadQueue = new();
	int aheadMade;

	/// <summary>Whether a skipped pipeline's fragment part is made on a builder of its own (<c>BOREALIS_SPLIT_PARTS=0</c> turns it off, to compare).</summary>
	static readonly bool splitParts = Environment.GetEnvironmentVariable( "BOREALIS_SPLIT_PARTS" ) != "0";
	Thread[] builders;
	int building;

	// Of those building, deferred pipelines (not parts made ahead or for one): what DeferredPipelines counts as pending
	int buildingDeferred;
	bool stopBuilding;
	int deferredMade, deferredFailed;
	long deferredTicks, deferredMaxTicks, deferredFrames;
	long skippedDraws, framesWithSkips;
	long lastSkipFrame = -1;

	/// <summary>
	/// Pipelines made on workers because a draw asked for one before its parts were made
	/// (<see cref="GraphicsPipelineInfo.SkipUntilReady"/>): how many, still pending and failed, how long and how many frames
	/// they took on average and at most, draws skipped meanwhile and the frames that skipped any.
	/// </summary>
	public DeferredPipelineStats DeferredPipelines
	{
		get
		{
			// Both under the lock: a pipeline stops counting as building as it's counted as made, never seen as both
			int pending, made;
			lock ( buildQueue )
			{
				pending = buildQueue.Count + buildingDeferred;
				made = deferredMade;
			}

			var ms = Interlocked.Read( ref deferredTicks ) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			return new DeferredPipelineStats( made, pending, Volatile.Read( ref deferredFailed ), made > 0 ? ms / made : 0,
				Interlocked.Read( ref deferredMaxTicks ) * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
				made > 0 ? Interlocked.Read( ref deferredFrames ) / (double)made : 0,
				Interlocked.Read( ref skippedDraws ), Interlocked.Read( ref framesWithSkips ) );
		}
	}

	/// <summary>
	/// Build pipelines marked <see cref="GraphicsPipelineInfo.SkipUntilReady"/> on workers and skip their draws until ready.
	/// Enabled unless <c>-no-skip-draws</c> or <c>BOREALIS_SKIP_DRAWS=0</c> is set.
	/// </summary>
	public bool SkipDrawsUntilReady { get; set; } = !Environment.GetCommandLineArgs().Contains( "-no-skip-draws", StringComparer.OrdinalIgnoreCase )
		&& Environment.GetEnvironmentVariable( "BOREALIS_SKIP_DRAWS" ) != "0";

	/// <summary>Whether a pipeline can draw: false while workers make it (<see cref="GraphicsPipelineInfo.SkipUntilReady"/>).</summary>
	public bool IsReady( PipelineHandle pipeline ) => Volatile.Read( ref Get( pipeline ).Pipeline ) != 0;

	/// <summary>A command list skipped a draw with <paramref name="pipeline"/>, which isn't made yet.</summary>
	internal void CountSkippedDraw( PipelineHandle pipeline )
	{
		Interlocked.Increment( ref skippedDraws );
		var frame = (long)FrameNumber;
		if ( Pipelines.IsAlive( pipeline.Index, pipeline.Generation ) ) Volatile.Write( ref Pipelines.Get( pipeline.Index, pipeline.Generation ).LastSkipped, frame + 1 );
		if ( Interlocked.Exchange( ref lastSkipFrame, frame ) != frame ) Interlocked.Increment( ref framesWithSkips );
		if ( Volatile.Read( ref namedSkips ) == 0 ) return;
		lock ( skippedByPipeline )
		{
			if ( skippedByPipeline.TryGetValue( pipeline, out var skipped ) )
				skippedByPipeline[pipeline] = (skipped.Draws + 1, skipped.Draws == 0 ? frame : skipped.FirstFrame);
		}
	}

	// Pipelines whose skipped draws are said by name once made (NameSkippedDraws): draws skipped and the frame of the first
	readonly Dictionary<PipelineHandle, (int Draws, long FirstFrame)> skippedByPipeline = new();
	int namedSkips;

	/// <summary>
	/// Report skipped draws and frames under <c>Borealis.Gpu.DrawsSkipped</c> when this pipeline becomes ready. Has no
	/// effect on ready pipelines.
	/// </summary>
	public void NameSkippedDraws( PipelineHandle pipeline )
	{
		if ( IsReady( pipeline ) ) return;
		lock ( skippedByPipeline )
		{
			if ( !skippedByPipeline.TryAdd( pipeline, (0, 0) ) ) return;
			if ( IsReady( pipeline ) ) skippedByPipeline.Remove( pipeline );
			namedSkips = skippedByPipeline.Count;
		}
	}

	void SaySkipped( PipelineHandle handle, string name, double ms, double made )
	{
		(int Draws, long FirstFrame) skipped;
		lock ( skippedByPipeline )
		{
			if ( !skippedByPipeline.Remove( handle, out skipped ) ) return;
			namedSkips = skippedByPipeline.Count;
		}

		if ( skipped.Draws == 0 ) return;
		message?.Invoke( new DeviceMessage( MessageSeverity.Info, "Borealis.Gpu.DrawsSkipped",
			$"{name}: {skipped.Draws} draws skipped over {(long)FrameNumber - skipped.FirstFrame + 1} frames while a worker made its pipeline (queued {ms - made:F0} ms, made in {made:F0} ms) ({ms:F0} ms)" ) );
	}

	/// <summary>
	/// Say that <paramref name="draws"/> draws of <paramref name="name"/> were skipped over <paramref name="frames"/> frames while
	/// something other than its pipeline was made (<paramref name="what"/>: its shader variant), as <see cref="NameSkippedDraws"/>
	/// says for a pipeline (<c>Borealis.Gpu.DrawsSkipped</c>).
	/// </summary>
	public void SayDrawsSkipped( string name, string what, int draws, long frames, double ms )
	{
		if ( draws == 0 ) return;
		message?.Invoke( new DeviceMessage( MessageSeverity.Info, "Borealis.Gpu.DrawsSkipped", $"{name}: {draws} draws skipped over {frames} frames while a worker made its {what} ({ms:F0} ms)" ) );
	}

	/// <summary>
	/// Say, once per shader and reason, that <paramref name="name"/>'s draws are drawn with its stand-in while its
	/// <paramref name="what"/> (its variant, or its pipeline) is made, rather than skipped (<c>Borealis.Gpu.StandIn</c>).
	/// </summary>
	public void SayStandIn( string name, string what ) =>
		message?.Invoke( new DeviceMessage( MessageSeverity.Info, "Borealis.Gpu.StandIn", $"{name}: drawn with its stand-in while its {what} is made, from frame {FrameNumber}" ) );

	/// <summary>Say that a stand-in's pipeline (<see cref="LinksAtOnce"/>) took <paramref name="ms"/> to link where it was drawn (<c>Borealis.Gpu.StandIn</c>).</summary>
	public void SayStandInLinked( string name, double ms ) =>
		message?.Invoke( new DeviceMessage( MessageSeverity.Info, "Borealis.Gpu.StandIn", $"{name}: linked in {ms:F1} ms where it was drawn" ) );

	/// <summary>Whether the parts a pipeline links are all made, so linking it is quick.</summary>
	bool PartsReady( in GraphicsPipelineInfo info, ulong layout )
	{
		var preRasterization = PreRasterizationKey( info, layout, out _, out _ );
		var fragment = FragmentKey( info, layout, out _ );
		var vertexInput = info.MeshShader.IsValid ? null : VertexInputKey( info );
		var output = OutputKey( info );
		lock ( partLock )
		{
			return Made( preRasterizationParts, preRasterization ) && Made( fragmentParts, fragment ) && (vertexInput is null || Made( vertexInputParts, vertexInput )) && Made( outputParts, output );
		}

		static bool Made( Dictionary<PartKey, PipelinePart> cache, PartKey key ) => cache.TryGetValue( key, out var part ) && part.Ready && part.Failed is null;
	}

	/// <summary>Whether the pipeline can link immediately from its cached pre-rasterisation and fragment shader parts.</summary>
	public bool LinksAtOnce( in GraphicsPipelineInfo info )
	{
		if ( !UsesLibraries( info ) || info.MeshShader.IsValid || LinksOptimisedAtOnce( info ) ) return false;
		var layout = PipelineLayout( info.Sets, graphics: true );
		var preRasterization = PreRasterizationKey( info, layout, out _, out _ );
		var fragment = FragmentKey( info, layout, out _ );
		lock ( partLock )
		{
			return preRasterizationParts.TryGetValue( preRasterization, out var vertex ) && vertex.Ready && vertex.Failed is null
				&& fragmentParts.TryGetValue( fragment, out var pixel ) && pixel.Ready && pixel.Failed is null;
		}
	}

	/// <summary>
	/// Queue a pipeline at the lowest builder priority, with lower <paramref name="order"/> values first.
	/// Draws skip it until <see cref="IsReady"/> returns true. Excluded from <see cref="DeferredPipelines"/> and may
	/// remain unbuilt at shutdown.
	/// </summary>
	public PipelineHandle CreateGraphicsPipelineAhead( in GraphicsPipelineInfo info, int order = 0 )
	{
		var layout = PipelineLayout( info.Sets, graphics: true );
		var (index, generation) = Pipelines.Add( new PipelineRecord
		{
			Layout = layout,
			BindPoint = Vulkan.Vk.BindPointGraphics,
			RenderState = RenderStateBits.Pack( info ),
			Pending = true,
		} );

		var handle = new PipelineHandle( index, generation );
		lock ( buildQueue )
		{
			if ( stopBuilding ) return handle;
			aheadQueue.Enqueue( (handle, info, layout), order );
			StartBuilders();
			Monitor.Pulse( buildQueue );
		}

		return handle;
	}

	/// <summary>
	/// Pipelines <see cref="CreateGraphicsPipelineAhead"/> made, those still queued or being made, and the builders'
	/// milliseconds making them.
	/// </summary>
	public (int Made, int Pending, double Ms) PipelinesAhead
	{
		get
		{
			lock ( buildQueue ) return (aheadMade, aheadQueue.Count + buildingAheadPipelines, Interlocked.Read( ref aheadTicks ) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
		}
	}

	long aheadTicks;

	int buildingAheadPipelines;

	/// <summary>Ahead builds can start only when no skipped draw needs a builder. Caller holds the build queue lock.</summary>
	bool AheadPipelineReady => aheadQueue.Count > 0 && buildQueue.Count == 0 && buildingDeferred == 0 && !holdAhead;

	/// <summary>
	/// Keep pipelines made ahead (<see cref="CreateGraphicsPipelineAhead"/>) from starting, while a load reads its content:
	/// they're for later, and take processors from it. Set every frame; the lock only when it changes.
	/// </summary>
	public bool HoldPipelinesAhead
	{
		get => Volatile.Read( ref holdAhead );
		set
		{
			if ( Volatile.Read( ref holdAhead ) == value ) return;
			lock ( buildQueue )
			{
				holdAhead = value;
				Monitor.PulseAll( buildQueue );
			}
		}
	}

	bool holdAhead;

	/// <summary>Wait until every pipeline asked for ahead so far is made, or the timeout passes; false if it passed. For tests.</summary>
	public bool WaitForPipelinesAhead( TimeSpan timeout )
	{
		var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
		lock ( buildQueue )
		{
			while ( aheadQueue.Count + buildingAheadPipelines > 0 && !stopBuilding )
			{
				var left = deadline - Environment.TickCount64;
				if ( left <= 0 ) return false;
				Monitor.Wait( buildQueue, (int)Math.Min( left, int.MaxValue ) );
			}
		}

		return true;
	}

	/// <summary>A handle whose pipeline the builder threads make; draws with it are skipped until then.</summary>
	PipelineHandle Defer( in GraphicsPipelineInfo info, ulong layout )
	{
		var (index, generation) = Pipelines.Add( new PipelineRecord
		{
			Layout = layout,
			BindPoint = Vulkan.Vk.BindPointGraphics,
			RenderState = RenderStateBits.Pack( info ),
			Pending = true,
			Name = info.Name,
		} );

		var handle = new PipelineHandle( index, generation );
		lock ( buildQueue )
		{
			// A spare builder can compile the fragment part in parallel unless the pipeline will be built whole.
			if ( splitParts && UsesLibraries( info ) && info.FragmentShader.IsValid && !MakesWholeAtOnce( info, layout ) ) urgentQueue.Enqueue( (info, PipelineParts.FragmentShader, null) );
			buildQueue.Add( (handle, info, layout, FrameNumber, System.Diagnostics.Stopwatch.GetTimestamp()) );
			StartBuilders();
			Monitor.Pulse( buildQueue );
		}

		return handle;
	}

	/// <summary>
	/// Queue parts on builder threads when pipeline libraries are enabled. Pipelines needed by draws take priority,
	/// followed by manifest entries and then speculative parts in ascending <paramref name="order"/>.
	/// </summary>
	public void QueuePipelineParts( in GraphicsPipelineInfo info, PipelineParts parts = PipelineParts.All, bool speculative = false, int order = int.MaxValue ) => Queue( info, parts, null, speculative, order );

	// The manifest's parts by rank: the order the last run first linked them
	void Queue( in GraphicsPipelineInfo info, PipelineParts parts, string line, bool speculative, int rank )
	{
		if ( !UsesLibraries( info ) ) return;

		// Optimised links recompile their parts, so speculative compilation would duplicate work.
		if ( speculative && LinksOptimisedAtOnce( info ) )
		{
			Interlocked.Increment( ref guessesSkipped );
			return;
		}

		lock ( buildQueue )
		{
			if ( stopBuilding ) return;
			if ( speculative ) speculativeQueue.Enqueue( (info, parts, line), rank );
			else prepareQueue.Enqueue( (info, parts, line), rank );
			StartBuilders();
			Monitor.Pulse( buildQueue );
		}
	}

	//
	// The part manifest (PipelinePartManifest): parts linked in earlier runs, made on the builder threads as soon as they can be
	//

	PipelinePartManifest partManifest;

	// Binding layouts made for the manifest's parts, by what their slots are, kept until the device goes
	readonly Dictionary<string, BindingLayoutHandle> manifestLayouts = new();

	/// <summary>
	/// The part manifest (<c>pipeline-parts.txt</c> beside the pipeline cache): lines read from it, parts queued from it,
	/// lines dropped (their part failed) and parts recorded this run. Zero without pipeline libraries or a cache folder.
	/// </summary>
	public PartManifestStats PartManifest
	{
		get
		{
			var m = partManifest;
			return m is null ? default : new PartManifestStats( m.Loaded, m.Queued, m.Dropped, m.Recorded );
		}
	}

	/// <summary>Whether the device keeps a part manifest (<see cref="DeviceOptions.PipelinePartManifest"/>, with pipeline libraries and a cache folder).</summary>
	public bool PartManifestEnabled => partManifest is not null;

	/// <summary>
	/// Whether the part manifest has parts made from this shader's SPIR-V from an earlier run: they are queued as its module
	/// is made, so guessing its parts ahead is only extra work. Parts linked this run don't count: a first run guesses on.
	/// </summary>
	public bool PartsRecorded( ShaderHandle shader ) => partManifest is { } m && shader.IsValid && m.Has( ShaderHash( shader ) );

	void LoadPartManifest( DeviceOptions options )
	{
		if ( !pipelineLibraries || !options.PipelinePartManifest || options.PipelineCacheFolder is not { } folder ) return;
		partManifest = new PipelinePartManifest( System.IO.Path.Combine( folder, "pipeline-parts.txt" ) );
		if ( partManifest.Problem is { } problem ) CacheUnusable( "pipeline_part_manifest", "PipelinePartManifest", problem );
		spirvFolder = System.IO.Path.Combine( folder, "spirv" );
		queueingRecordedParts = options.QueueingRecordedParts;

		// Vertex input and fragment output parts can be built before any shader modules exist.
		foreach ( var entry in partManifest.TakeUnshaded() ) QueueRecorded( entry, default );

		// Shader parts from the SPIR-V kept beside the manifest, in the order the last run first needed them, so a first
		// frame's parts don't wait for its program to compile or its variant to be made: the program's own module finds them
		// by SPIR-V. On a worker, so making the device doesn't wait for the files
		var shaders = partManifest.ShadersByRank();
		if ( shaders.Count > 0 ) spirvLoad = Task.Run( () => LoadRecordedSpirv( shaders ) );
	}

	// SPIR-V of shaders the manifest has parts of, by hash (spirv/<hash>.spv beside it), and the modules made from it
	string spirvFolder;
	Task spirvLoad;
	Action<UInt128> queueingRecordedParts;
	readonly HashSet<UInt128> spirvKept = new();

	string SpirvPath( UInt128 hash ) => System.IO.Path.Combine( spirvFolder, $"{hash:x32}.spv" );

	void LoadRecordedSpirv( List<UInt128> shaders )
	{
		foreach ( var hash in shaders )
		{
			if ( disposed ) return;
			lock ( partLock )
			{
				// The program's own module came first
				if ( modulesAlive.ContainsKey( hash ) ) continue;
			}

			byte[] spirv;
			try
			{
				spirv = System.IO.File.ReadAllBytes( SpirvPath( hash ) );
			}
			catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
			{
				continue;
			}

			try
			{
				// A damaged file isn't the SPIR-V it's named by: dropped
				if ( spirv.Length < 20 || spirv.Length % 4 != 0 || SpirvHash( spirv ) != hash ) throw new ArgumentException( "damaged" );
				CreateShader( spirv, $"part manifest {(ulong)(hash >> 64):x16}" );
			}
			catch ( Exception e ) when ( e is ArgumentException or GpuException )
			{
				// Said once: the rest of the kept SPIR-V is still read, and what's dropped is made again as it's drawn
				CacheUnusable( "spirv_cache", e is GpuException { Call: { } call } ? call : "SpirvHash", e is GpuException { Result: not 0 } g ? VkName( ((Vulkan.VkResult)g.Result).ToString() ) : "damaged spirv" );
				TryDelete( SpirvPath( hash ) );
			}
		}
	}

	/// <summary>Persist each module's SPIR-V once for manifest replay.</summary>
	void KeepSpirv( UInt128 hash, ReadOnlySpan<byte> spirv )
	{
		if ( partManifest is null ) return;
		lock ( spirvKept )
		{
			if ( !spirvKept.Add( hash ) ) return;
		}

		var path = SpirvPath( hash );
		if ( System.IO.File.Exists( path ) ) return;
		var bytes = spirv.ToArray();
		lock ( moduleDestroys )
		{
			moduleDestroys.Add( Task.Run( () =>
			{
				var temporary = $"{path}.{Environment.ProcessId}.tmp";
				try
				{
					System.IO.Directory.CreateDirectory( spirvFolder );
					System.IO.File.WriteAllBytes( temporary, bytes );
					System.IO.File.Move( temporary, path, overwrite: true );
				}
				catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
				{
					TryDelete( temporary );
				}
			} ) );
		}
	}

	/// <summary>At shutdown: SPIR-V files no manifest line names any more go.</summary>
	void PruneSpirv()
	{
		if ( partManifest is null || !System.IO.Directory.Exists( spirvFolder ) ) return;
		var named = partManifest.Shaders();
		try
		{
			foreach ( var file in System.IO.Directory.EnumerateFiles( spirvFolder, "*.spv" ) )
			{
				var name = System.IO.Path.GetFileNameWithoutExtension( file );
				if ( !UInt128.TryParse( name, System.Globalization.NumberStyles.AllowHexSpecifier, null, out var hash ) || !named.Contains( hash ) ) TryDelete( file );
			}
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
		{
			// Tried again next time
		}
	}

	static void TryDelete( string path )
	{
		try
		{
			System.IO.File.Delete( path );
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
		{
			// Left for the next prune
		}
	}

	/// <summary>The manifest's parts made from a shader with this SPIR-V, queued for the builder threads with this module.</summary>
	void QueueRecordedParts( ShaderHandle shader, UInt128 hash )
	{
		if ( partManifest is null ) return;
		queueingRecordedParts?.Invoke( hash );
		if ( partManifest.Take( hash ) is not { } entries ) return;
		foreach ( var entry in entries ) QueueRecorded( entry, shader );
	}

	void QueueRecorded( PipelinePartManifest.Entry entry, ShaderHandle shader )
	{
		if ( !PipelinePartManifest.Read( entry.Line, out var kind, out _, out var info, out var slots ) )
		{
			partManifest.Drop( entry.Line );
			return;
		}

		if ( kind is PipelineParts.PreRasterization or PipelinePartManifest.Compute ) info.VertexShader = shader;
		if ( kind == PipelineParts.FragmentShader ) info.FragmentShader = shader;
		if ( slots is not null ) info.Sets = ManifestSets( slots );
		info.Name = $"part manifest ({kind})";
		Queue( info, kind, entry.Line, speculative: false, entry.Rank );
	}

	//
	// Compute pipelines from the manifest: made whole on a builder, kept by their line until CreateComputePipeline asks
	//

	sealed class ComputeAhead
	{
		public ulong Pipeline;
		public bool Ready;
	}

	readonly Dictionary<string, ComputeAhead> computeAhead = new();

	// Lines CreateComputePipeline has had this run, made there or taken from a builder: a builder that hadn't started one
	// leaves it, and QueueComputePipeline doesn't queue it again
	readonly HashSet<string> computeMadeHere = new();

	// Lines QueueComputePipeline queued (each once a run), and those of them no builder has finished yet (under the build
	// queue's lock)
	readonly HashSet<string> computeQueued = new();
	readonly HashSet<string> computeQueuedPending = new();

	/// <summary>
	/// Return true if the compute pipeline was queued for background compilation.
	/// A matching <see cref="CreateComputePipeline"/> can compile a queued job itself or wait for a builder that has started it.
	/// </summary>
	public bool QueueComputePipeline( in ComputePipelineInfo info )
	{
		var line = ComputeLine( info );
		if ( line is null ) return false;
		lock ( computeAhead )
		{
			if ( computeMadeHere.Contains( line ) || computeAhead.ContainsKey( line ) || !computeQueued.Add( line ) ) return false;
		}

		var recorded = new GraphicsPipelineInfo { VertexShader = info.Shader, VertexEntry = info.Entry, VertexConstants = info.Constants, Sets = info.Sets, Name = info.Name };
		lock ( buildQueue )
		{
			if ( stopBuilding ) return false;
			computeQueuedPending.Add( line );
			prepareQueue.Enqueue( (recorded, PipelinePartManifest.Compute, line), int.MinValue );
			StartBuilders();
			Monitor.Pulse( buildQueue );
		}

		return true;
	}

	/// <summary>
	/// Queue the compute pipeline if needed. Returns false while a dispatch should wait for the builder and true when it
	/// can proceed.
	/// </summary>
	public bool ComputePipelineReady( in ComputePipelineInfo info )
	{
		var line = ComputeLine( info );
		if ( line is null ) return true;
		lock ( computeAhead )
		{
			if ( computeMadeHere.Contains( line ) ) return true;
			if ( computeAhead.TryGetValue( line, out var ahead ) ) return ahead.Ready;
		}

		QueueComputePipeline( info );
		lock ( buildQueue ) return !computeQueuedPending.Contains( line );
	}

	// A whole graphics pipeline made ahead (WarmGraphicsPipeline), on the prepare queue as parts are
	const PipelineParts WholeAhead = (PipelineParts)0x200;

	/// <summary>
	/// Precompile pipeline parts or warm the cache with a whole pipeline after pending draws have been served.
	/// Disabled while shader statistics are collected.
	/// </summary>
	public void WarmGraphicsPipeline( in GraphicsPipelineInfo info )
	{
		if ( UsesLibraries( info ) )
		{
			QueuePipelineParts( info, PipelineParts.All, speculative: false, order: int.MinValue );
			return;
		}

		if ( shaderStatistics ) return;
		lock ( buildQueue )
		{
			if ( stopBuilding ) return;
			prepareQueue.Enqueue( (info, WholeAhead, null), int.MinValue );
			StartBuilders();
			Monitor.Pulse( buildQueue );
		}
	}

	void MakeWholeAhead( in GraphicsPipelineInfo info )
	{
		var layout = PipelineLayout( info.Sets, graphics: true );
		ulong pipeline;
		using ( Zone( ZonePipeline ) ) pipeline = MakeGraphics( info, PipelineParts.All, library: false, layout, null, 0, 0 );
		Vk.vkDestroyPipeline( Vk.Device, pipeline, null );
	}

	/// <summary>Compute pipelines <see cref="QueueComputePipeline"/> queued that no builder has finished making yet.</summary>
	public int ComputePipelinesQueued
	{
		get
		{
			lock ( buildQueue ) return computeQueuedPending.Count;
		}
	}

	/// <summary>
	/// Manifest entries key compute pipelines by shader hash. Without a manifest, the module handle is a process-local key.
	/// Return null when the pipeline cannot be prepared ahead.
	/// </summary>
	string ComputeLine( in ComputePipelineInfo info )
	{
		if ( shaderStatistics || !info.Shader.IsValid ) return null;
		try
		{
			var shader = partManifest is null ? new UInt128( info.Shader.Generation, info.Shader.Index ) : ShaderHash( info.Shader );
			return PipelinePartManifest.WriteCompute( info, shader, SlotsOf( info.Sets ) );
		}
		catch ( ArgumentException )
		{
			return null;
		}
	}

	/// <summary>The pipeline a builder made ahead for this line (waiting if it's being made), or 0 to make it here.</summary>
	ulong TakeComputeAhead( string line )
	{
		lock ( computeAhead )
		{
			if ( !computeAhead.TryGetValue( line, out var ahead ) )
			{
				computeMadeHere.Add( line );
				return 0;
			}

			while ( !ahead.Ready )
			{
				WaitingForComputeAheadForTests?.Invoke( line );
				Monitor.Wait( computeAhead );
			}

			if ( !computeAhead.Remove( line ) ) return 0;
			computeMadeHere.Add( line );
			return ahead.Pipeline;
		}
	}

	/// <summary>Called with the line, under the lock, each time a caller is about to wait for a builder to finish its pipeline.</summary>
	internal Action<string> WaitingForComputeAheadForTests { get; set; }

	void MakeComputeAhead( in GraphicsPipelineInfo recorded, string line )
	{
		var ahead = new ComputeAhead();
		lock ( computeAhead )
		{
			if ( computeMadeHere.Contains( line ) || !computeAhead.TryAdd( line, ahead ) ) return;
		}

		var info = new ComputePipelineInfo { Shader = recorded.VertexShader, Entry = recorded.VertexEntry, Constants = recorded.VertexConstants, Sets = recorded.Sets, Name = recorded.Name };
		ulong pipeline = 0;
		var started = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			using ( Zone( ZonePipeline ) ) pipeline = MakeCompute( info, PipelineLayout( info.Sets, graphics: false ) );
			Interlocked.Add( ref computeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started );
			Interlocked.Increment( ref computeMade );
		}
		finally
		{
			// A failure leaves 0: the pipeline is made where asked, which reports it
			lock ( computeAhead )
			{
				ahead.Pipeline = pipeline;
				ahead.Ready = true;
				Monitor.PulseAll( computeAhead );
			}
		}
	}

	/// <summary>At shutdown: compute pipelines made ahead that nothing asked for.</summary>
	void DestroyComputeAhead()
	{
		lock ( computeAhead )
		{
			foreach ( var ahead in computeAhead.Values )
			{
				if ( ahead.Pipeline != 0 ) Vk.vkDestroyPipeline( Vk.Device, ahead.Pipeline, null );
			}

			computeAhead.Clear();
		}
	}

	BindingLayoutHandle[] ManifestSets( BindingSlot[][] slots )
	{
		var sets = new BindingLayoutHandle[slots.Length];
		lock ( manifestLayouts )
		{
			for ( int s = 0; s < slots.Length; s++ )
			{
				if ( slots[s].Length == 0 ) continue;
				var key = string.Join( ';', slots[s] );
				if ( !manifestLayouts.TryGetValue( key, out sets[s] ) ) manifestLayouts[key] = sets[s] = CreateBindingLayout( slots[s] );
			}
		}

		return sets;
	}

	/// <summary>
	/// Wait until the modules made from the part manifest's kept SPIR-V have queued their parts and nothing is queued or
	/// being made on the builder threads, or the timeout passes. For tests and measuring.
	/// </summary>
	public bool WaitForPendingPipelines( TimeSpan timeout )
	{
		var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;

		// The loader queues a module's parts after making it, on its own thread: a module made meanwhile with the same SPIR-V
		// finds it made and queues nothing, so until the loader is done the queues can be empty with parts still to come
		if ( spirvLoad is { } load )
		{
			try
			{
				if ( !load.Wait( (int)Math.Clamp( deadline - Environment.TickCount64, 0, int.MaxValue ) ) ) return false;
			}
			catch ( AggregateException )
			{
				// Reported where the loader's work is used
			}
		}

		lock ( buildQueue )
		{
			while ( urgentQueue.Count + buildQueue.Count + prepareQueue.Count + speculativeQueue.Count + building > 0 )
			{
				var left = deadline - Environment.TickCount64;
				if ( left <= 0 ) return false;
				Monitor.Wait( buildQueue, (int)Math.Min( left, int.MaxValue ) );
			}
		}

		return true;
	}

	bool holdBuilders;

	/// <summary>Whether the builder threads take nothing from their queues, for tests that queue work and then watch the order it's taken in.</summary>
	internal bool HoldBuilders
	{
		get => holdBuilders;
		set
		{
			lock ( buildQueue )
			{
				holdBuilders = value;
				Monitor.PulseAll( buildQueue );
			}
		}
	}

	/// <summary>Called as a builder takes a pipeline draws skip (<see cref="TakeDeferred"/>), under the queues' lock. For tests.</summary>
	internal Action<PipelineHandle> DeferredTaken { get; set; }

	/// <summary>Called as a builder takes work, under the queues' lock: true for a pipeline a draw skips, false for a part. For tests.</summary>
	internal Action<bool> BuilderTook { get; set; }

	// Builders making parts ahead (the manifest's, guesses), and how many are kept for what draws wait for
	int buildingAhead;
	const int ReservedBuilders = 2;

	// BOREALIS_BUILDER_PRIORITY=below or normal holds the builders at that priority whatever BuildersYield says, to compare
	static readonly ThreadPriority? builderPriority = Environment.GetEnvironmentVariable( "BOREALIS_BUILDER_PRIORITY" ) switch
	{
		"below" => ThreadPriority.BelowNormal,
		"normal" => ThreadPriority.Normal,
		_ => null,
	};

	bool buildersYield;

	/// <summary>
	/// Lower builder priority during gameplay so frame and physics workers can run. Normal priority during loading lets
	/// builders finish pipelines needed for the first frame.
	/// </summary>
	public bool BuildersYield
	{
		get => Volatile.Read( ref buildersYield );
		set
		{
			// Set every frame: the lock only when it changes
			if ( Volatile.Read( ref buildersYield ) == value ) return;
			lock ( buildQueue )
			{
				if ( buildersYield == value ) return;
				buildersYield = value;
				if ( builders is null || stopBuilding ) return;
				foreach ( var builder in builders ) builder.Priority = BuilderPriority;
				Monitor.PulseAll( buildQueue );
			}
		}
	}

	ThreadPriority BuilderPriority => builderPriority ?? (buildersYield ? ThreadPriority.BelowNormal : ThreadPriority.Normal);

	/// <summary>
	/// Reserve builders for draws. When thread priority control is unavailable, limit ahead builds by processor count
	/// while yielding.
	/// </summary>
	int AheadLimit => buildersYield && builderPriority is null && !OperatingSystem.IsWindows()
		? Math.Max( Math.Min( Environment.ProcessorCount / 4, builders.Length - ReservedBuilders ), 1 )
		: Math.Max( builders.Length - ReservedBuilders, 1 );

	/// <summary>The builder threads' priorities (none until the first is needed), for tests.</summary>
	internal ThreadPriority[] BuilderPriorities
	{
		get
		{
			lock ( buildQueue ) return builders is null ? [] : Array.ConvertAll( builders, b => b.Priority );
		}
	}

	/// <summary>Start the builder threads now rather than when they're first given work, for tests.</summary>
	internal void StartBuildersNow()
	{
		lock ( buildQueue ) StartBuilders();
	}

	// Under the build queue's lock
	void StartBuilders()
	{
		if ( builders is not null ) return;
		// All but two logical processors, at normal priority or below it while frames are watched (BuildersYield)
		builders = new Thread[int.TryParse( Environment.GetEnvironmentVariable( "BOREALIS_BUILDERS" ), out var count ) && count > 0 ? count : Math.Clamp( Environment.ProcessorCount - 2, 2, 12 )];
		for ( int i = 0; i < builders.Length; i++ )
		{
			builders[i] = new Thread( Build ) { IsBackground = true, Priority = BuilderPriority, Name = $"Borealis.Gpu pipeline builder {i}" };
			builders[i].Start();
		}
	}

	void Build()
	{
		while ( true )
		{
			(PipelineHandle Handle, GraphicsPipelineInfo Info, ulong Layout, ulong Frame, long Requested) job = default;
			(GraphicsPipelineInfo Info, PipelineParts Parts, string Line) prepare = default;
			bool isJob, ahead, guess = false, aheadPipeline = false;
			lock ( buildQueue )
			{
				// Parts made ahead never take the last builders: a draw's pipeline asked for meanwhile starts at once
				while ( (holdBuilders || urgentQueue.Count == 0 && buildQueue.Count == 0 && (prepareQueue.Count == 0 && speculativeQueue.Count == 0 && !AheadPipelineReady || buildingAhead >= AheadLimit)) && !stopBuilding ) Monitor.Wait( buildQueue );
				if ( stopBuilding ) return;

				// Start a pipeline needed by a draw before assigning spare builders to its fragment part.
				isJob = TakeDeferred( out job );
				if ( isJob ) DeferredTaken?.Invoke( job.Handle );
				var urgent = !isJob && urgentQueue.TryDequeue( out prepare );
				BuilderTook?.Invoke( isJob );
				ahead = !urgent && !isJob;
				if ( ahead && !prepareQueue.TryDequeue( out prepare, out _ ) )
				{
					if ( speculativeQueue.TryDequeue( out prepare, out _ ) ) guess = true;
					else
					{
						// A pipeline made ahead: made as a skipped one is, without counting as one
						var (handle, info, layout) = aheadQueue.Dequeue();
						job = (handle, info, layout, 0, 0);
						aheadPipeline = true;
						buildingAheadPipelines++;
					}
				}

				building++;
				if ( isJob ) buildingDeferred++;
				if ( ahead ) buildingAhead++;
			}

			var madeDeferred = false;
			try
			{
				if ( isJob ) madeDeferred = MakeDeferred( job.Handle, job.Info, job.Layout, job.Frame, job.Requested );
				else if ( aheadPipeline ) MakeDeferred( job.Handle, job.Info, job.Layout, 0, 0, counted: false );
				else if ( prepare.Parts == PipelinePartManifest.Compute ) MakeComputeAhead( prepare.Info, prepare.Line );
				else if ( prepare.Parts == WholeAhead ) MakeWholeAhead( prepare.Info );
				else PrepareParts( prepare.Info, prepare.Parts, guess );
			}
			catch ( Exception e ) when ( e is GpuException or InvalidOperationException or ArgumentException )
			{
				// A part made ahead that fails is made again, and reported, by the pipeline that needs it (and a manifest's line
				// for it dropped; not when its shader went meanwhile); a pipeline that fails stays unready and its draws skipped,
				// so it's reported here, once (each is made once)
				// A pipeline destroyed during shutdown has no draws waiting for it.
				if ( (isJob || aheadPipeline) && Pipelines.IsAlive( job.Handle.Index, job.Handle.Generation ) )
				{
					if ( isJob ) Interlocked.Increment( ref deferredFailed );
					message?.Invoke( new DeviceMessage( MessageSeverity.Error, "Borealis.Gpu.PipelineFailed", $"{job.Info.Name}: {e.Message}; its draws are skipped" ) );
				}
				else if ( e is GpuException && prepare.Line is { } line ) partManifest?.Drop( line );
			}
			finally
			{
				lock ( buildQueue )
				{
					building--;
					if ( !isJob && prepare.Parts == PipelinePartManifest.Compute && prepare.Line is { } made ) computeQueuedPending.Remove( made );
					if ( isJob )
					{
						buildingDeferred--;
						if ( madeDeferred ) deferredMade++;
					}

					if ( ahead ) buildingAhead--;
					if ( aheadPipeline )
					{
						buildingAheadPipelines--;
						aheadMade++;
					}

					Monitor.PulseAll( buildQueue );
				}
			}
		}
	}

	/// <summary>
	/// Prefer pipelines skipped in the most recent frame, breaking ties by request order. Caller holds the build queue
	/// lock.
	/// </summary>
	bool TakeDeferred( out (PipelineHandle Handle, GraphicsPipelineInfo Info, ulong Layout, ulong Frame, long Requested) job )
	{
		if ( buildQueue.Count == 0 )
		{
			job = default;
			return false;
		}

		var best = 0;
		var bestSkipped = LastSkipped( buildQueue[0].Handle );
		for ( int i = 1; i < buildQueue.Count; i++ )
		{
			var skipped = LastSkipped( buildQueue[i].Handle );
			if ( skipped <= bestSkipped ) continue;
			best = i;
			bestSkipped = skipped;
		}

		job = buildQueue[best];
		buildQueue.RemoveAt( best );
		return true;

		// One destroyed meanwhile goes first: its builder only drops it
		long LastSkipped( PipelineHandle handle )
		{
			lock ( partLock ) return Pipelines.IsAlive( handle.Index, handle.Generation ) ? Volatile.Read( ref Pipelines.Get( handle.Index, handle.Generation ).LastSkipped ) : long.MaxValue;
		}
	}

	// Counted, one a draw skipped for (DeferredPipelines; true when it's made, which the caller counts as it stops counting it
	// as building); else one made ahead (CreateGraphicsPipelineAhead)
	bool MakeDeferred( PipelineHandle handle, in GraphicsPipelineInfo info, ulong layout, ulong frame, long requested, bool counted = true )
	{
		if ( !Pipelines.IsAlive( handle.Index, handle.Generation ) )
		{
			lock ( skippedByPipeline )
			{
				if ( skippedByPipeline.Remove( handle ) ) namedSkips = skippedByPipeline.Count;
			}

			return false;
		}

		// Its owner destroyed a shader before the pipeline: it can never be made (said once, by name, in PipelineFailed)
		foreach ( var shader in (ReadOnlySpan<ShaderHandle>)[info.VertexShader, info.FragmentShader, info.MeshShader, info.TaskShader] )
		{
			if ( shader.IsValid && !Shaders.IsAlive( shader.Index, shader.Generation ) ) throw new InvalidOperationException( $"its shader module {shader.Index} was destroyed before the pipeline was made; destroy a pipeline before its shaders" );
		}

		var (pipeline, parts, optimised) = BuildGraphicsPipeline( info, layout, timeLink: false, out var started );

		bool alive;
		lock ( partLock )
		{
			alive = Pipelines.IsAlive( handle.Index, handle.Generation );
			if ( alive )
			{
				ref var record = ref Pipelines.Get( handle.Index, handle.Generation );
				record.Parts = parts;
				record.Pending = false;
				record.Optimised = optimised;
				Volatile.Write( ref record.Pipeline, pipeline );
			}
			else
			{
				// The handle is gone, so no recorded list can reference this pipeline.
				Vk.vkDestroyPipeline( Vk.Device, pipeline, null );
				if ( parts is not null ) ReleaseParts( parts );
			}
		}

		if ( !counted )
		{
			Interlocked.Add( ref aheadTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started );
			if ( alive && parts is not null && !optimised ) QueueOptimise( handle, parts, layout );
			var aheadMs = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			SaySkipped( handle, info.Name, aheadMs, aheadMs );
			return false;
		}

		var took = System.Diagnostics.Stopwatch.GetTimestamp() - requested;
		SaySkipped( handle, info.Name, took * 1000.0 / System.Diagnostics.Stopwatch.Frequency, (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency );
		Interlocked.Add( ref deferredTicks, took );
		Interlocked.Add( ref deferredFrames, (long)(FrameNumber - frame) );
		long max;
		while ( took > (max = Interlocked.Read( ref deferredMaxTicks )) && Interlocked.CompareExchange( ref deferredMaxTicks, took, max ) != max )
		{
		}

		if ( alive && parts is not null && !optimised ) QueueOptimise( handle, parts, layout );
		return true;
	}

	/// <summary>Stop the builder threads, finishing what they're making; what's still queued isn't made.</summary>
	void StopBuilding()
	{
		Thread[] threads;
		lock ( buildQueue )
		{
			stopBuilding = true;
			threads = builders;
			Monitor.PulseAll( buildQueue );
		}

		foreach ( var thread in threads ?? [] ) thread.Join();
		lock ( buildQueue )
		{
			urgentQueue.Clear();
			buildQueue.Clear();
			prepareQueue.Clear();
			speculativeQueue.Clear();
			computeQueuedPending.Clear();
			building = 0;
			buildingAhead = 0;
			Monitor.PulseAll( buildQueue );
		}
	}
}
