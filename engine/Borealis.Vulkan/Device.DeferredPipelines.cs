using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Vulkan;

/// <summary>The part manifest's lines read, parts queued from it, lines dropped and parts recorded (<see cref="Device.PartManifest"/>).</summary>
public readonly record struct PartManifestStats( int Loaded, int Queued, int Dropped, int Recorded );

/// <summary>
/// Pipelines made on the builder threads (<see cref="Device.DeferredPipelines"/>): made, pending and failed, how long one took
/// from being asked for on average and at most, the draws that waited for one and the milliseconds and frames they waited,
/// and the draws skipped because theirs failed.
/// </summary>
public readonly record struct DeferredPipelineStats( int Made, int Pending, int Failed, double AverageMs, double MaxMs, long Waits, double WaitMs, double MaxWaitMs, long FramesWithWaits, long SkippedDraws );

/// <summary>Builds deferred graphics pipelines and prepares pipeline parts on worker threads.</summary>
public sealed unsafe partial class Device
{
	// Pipelines draws asked for, then recorded parts, then guesses.
	readonly List<(PipelineHandle Handle, GraphicsPipelineInfo Info, ulong Layout, long Requested)> buildQueue = new();
	readonly PriorityQueue<(GraphicsPipelineInfo Info, PipelineParts Parts, string Line), int> prepareQueue = new();
	readonly PriorityQueue<(GraphicsPipelineInfo Info, PipelineParts Parts, string Line), int> speculativeQueue = new();

	// A spare builder can compile a deferred pipeline's fragment part in parallel.
	readonly Queue<(GraphicsPipelineInfo Info, PipelineParts Parts, string Line)> urgentQueue = new();

	// Explicit dispatches can run on a recording thread if no builder has started them. Manifest replay stays in prepareQueue.
	readonly Queue<(GraphicsPipelineInfo Info, PipelineParts Parts, string Line)> computeWarmupQueue = new();

	// Fallbacks can also use the builders reserved from ahead work.
	readonly Queue<(GraphicsPipelineInfo Info, PipelineParts Parts, string Line)> fallbackQueue = new();
	int buildingFallback;
	bool fallbackTurn;
	int requestedPartsInFlight;

	/// <summary>Whether a deferred pipeline's fragment part is made on a builder of its own (<c>BOREALIS_SPLIT_PARTS=0</c> turns it off, to compare).</summary>
	static readonly bool splitParts = Environment.GetEnvironmentVariable( "BOREALIS_SPLIT_PARTS" ) != "0";
	Thread[] builders;
	int building;

	// Of those building, deferred pipelines (not parts made ahead or for one): what DeferredPipelines counts as pending
	int buildingDeferred;
	bool stopBuilding;
	int deferredMade, deferredFailed;
	long deferredTicks, deferredMaxTicks;
	long waits, waitTicks, waitMaxTicks, framesWithWaits, skippedDraws;
	long lastWaitFrame = -1;

	/// <summary>
	/// Pipelines made on the builder threads (<see cref="GraphicsPipelineInfo.MadeOnBuilders"/>): how many, still pending and
	/// failed, how long they took on average and at most, the draws that waited for one (<see cref="WaitForPipeline"/>) and how
	/// long, and draws skipped because their pipeline failed.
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

			static double Ms( long ticks ) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			var ms = Ms( Interlocked.Read( ref deferredTicks ) );
			return new DeferredPipelineStats( made, pending, Volatile.Read( ref deferredFailed ), made > 0 ? ms / made : 0, Ms( Interlocked.Read( ref deferredMaxTicks ) ),
				Interlocked.Read( ref waits ), Ms( Interlocked.Read( ref waitTicks ) ), Ms( Interlocked.Read( ref waitMaxTicks ) ), Interlocked.Read( ref framesWithWaits ),
				Interlocked.Read( ref skippedDraws ) );
		}
	}

	/// <summary>
	/// Make pipelines marked <see cref="GraphicsPipelineInfo.MadeOnBuilders"/> on the builder threads, so the pipelines a frame
	/// asks for are made in parallel and a draw with a fallback draws with it meanwhile; a draw that binds one before it's made
	/// skips unless <see cref="CommandList.WaitForPipelines"/> is set (which waits via <see cref="WaitForPipeline"/>). Off with
	/// <c>-no-pipeline-builders</c> or <c>BOREALIS_PIPELINE_BUILDERS=0</c>: each is made where it's asked for.
	/// </summary>
	public bool PipelinesOnBuilders { get; set; } = !Environment.GetCommandLineArgs().Contains( "-no-pipeline-builders", StringComparer.OrdinalIgnoreCase )
		&& Environment.GetEnvironmentVariable( "BOREALIS_PIPELINE_BUILDERS" ) != "0";

	/// <summary>Whether a pipeline can draw: false while the builders make it (<see cref="GraphicsPipelineInfo.MadeOnBuilders"/>).</summary>
	public bool IsReady( PipelineHandle pipeline ) => Volatile.Read( ref Get( pipeline ).Pipeline ) != 0;

	/// <summary>
	/// Wait until a pipeline the builders make (<see cref="GraphicsPipelineInfo.MadeOnBuilders"/>) is made: one no builder has
	/// started is made on this thread, as one made where asked is; one a builder is making is waited for. False when it failed
	/// (reported once, by name) or was destroyed: its draws are skipped.
	/// </summary>
	public bool WaitForPipeline( PipelineHandle pipeline )
	{
		if ( IsReady( pipeline ) ) return true;

		var started = System.Diagnostics.Stopwatch.GetTimestamp();
		(PipelineHandle Handle, GraphicsPipelineInfo Info, ulong Layout, long Requested) job = default;
		var mine = false;
		lock ( buildQueue )
		{
			var at = buildQueue.FindIndex( j => j.Handle == pipeline );
			if ( at >= 0 )
			{
				job = buildQueue[at];
				buildQueue.RemoveAt( at );
				mine = true;
				buildingDeferred++;
				building++;
			}
		}

		if ( mine )
		{
			var made = false;
			try
			{
				made = MakeDeferred( job.Handle, job.Info, job.Layout, job.Requested );
			}
			catch ( Exception e ) when ( e is GpuException or InvalidOperationException or ArgumentException )
			{
				PipelineFailed( job.Handle, job.Info, e );
			}
			finally
			{
				lock ( buildQueue )
				{
					building--;
					buildingDeferred--;
					if ( made ) deferredMade++;
					Monitor.PulseAll( buildQueue );
				}
			}
		}
		else
		{
			// A builder has it: builders pulse the queue as they finish each piece of work
			lock ( buildQueue )
			{
				while ( !IsReady( pipeline ) && Pipelines.IsAlive( pipeline.Index, pipeline.Generation ) && !Pipelines.Get( pipeline.Index, pipeline.Generation ).Failed && !stopBuilding ) Monitor.Wait( buildQueue, 100 );
			}
		}

		var took = System.Diagnostics.Stopwatch.GetTimestamp() - started;
		Interlocked.Increment( ref waits );
		Interlocked.Add( ref waitTicks, took );
		long max;
		while ( took > (max = Interlocked.Read( ref waitMaxTicks )) && Interlocked.CompareExchange( ref waitMaxTicks, took, max ) != max )
		{
		}

		var frame = (long)FrameNumber;
		if ( Interlocked.Exchange( ref lastWaitFrame, frame ) != frame ) Interlocked.Increment( ref framesWithWaits );
		return Pipelines.IsAlive( pipeline.Index, pipeline.Generation ) && IsReady( pipeline );
	}

	// A pipeline the builders (or a draw waiting for it) failed to make: marked so waits for it end, reported once, by name
	void PipelineFailed( PipelineHandle handle, in GraphicsPipelineInfo info, Exception e )
	{
		lock ( partLock )
		{
			if ( !Pipelines.IsAlive( handle.Index, handle.Generation ) ) return;
			Pipelines.Get( handle.Index, handle.Generation ).Failed = true;
		}

		Interlocked.Increment( ref deferredFailed );
		message?.Invoke( new DeviceMessage( MessageSeverity.Error, "Borealis.Vulkan.PipelineFailed", $"{info.Name}: {e.Message}; its draws are skipped" ) );
	}

	/// <summary>A command list skipped a draw with <paramref name="pipeline"/>, which failed to make.</summary>
	internal void CountSkippedDraw( PipelineHandle pipeline ) => Interlocked.Increment( ref skippedDraws );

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

	/// <summary>
	/// Whether a pipeline with this pixel shader is never fast-linked: it discards, on a driver that links those optimised
	/// (<see cref="LinksDiscardsOptimised"/>). One made to write its coverage instead (<c>SpirvReflection.CoverageForKills</c>) is.
	/// </summary>
	public bool NeverFastLinks( ShaderHandle pixel ) => pixel.IsValid && Shaders.Get( pixel.Index, pixel.Generation ).Discards;
	/// <summary>
	/// Whether a pipeline is fast-linked from its parts once they're made (<see cref="LinksAtOnce"/>): not a mesh pipeline,
	/// nor one an optimised link makes whole.
	/// </summary>
	public bool FastLinks( in GraphicsPipelineInfo info ) => UsesLibraries( info ) && !info.MeshShader.IsValid && !LinksOptimisedAtOnce( info );

	/// <summary>Whether the pre-rasterisation and fragment shader parts a pipeline links are made, so linking it is quick.</summary>
	bool ShaderPartsReady( in GraphicsPipelineInfo info, ulong layout )
	{
		var preRasterization = PreRasterizationKey( info, layout, out _, out _ );
		var fragment = FragmentKey( info, layout, out _ );
		lock ( partLock )
		{
			return preRasterizationParts.TryGetValue( preRasterization, out var vertex ) && vertex.Ready && vertex.Failed is null
				&& fragmentParts.TryGetValue( fragment, out var pixel ) && pixel.Ready && pixel.Failed is null;
		}
	}

	/// <summary>Whether the pipeline can link immediately from its cached pre-rasterisation and fragment shader parts.</summary>
	public bool LinksAtOnce( in GraphicsPipelineInfo info )
	{
		if ( !FastLinks( info ) ) return false;
		return ShaderPartsReady( info, PipelineLayout( info.Sets, graphics: true ) );
	}

	/// <summary>
	/// Queue the shader parts of a fallback pipeline (a generic one, whose stages read their specialization values from
	/// constants), so it links at once (<see cref="LinksAtOnce"/>) when a draw first asks for it. Predictions run ahead
	/// of replay. Only a draw's request uses reserved builders and counts towards <see cref="FallbackPartsPending"/>. Nothing for a
	/// pipeline that can't fast-link: a mesh pipeline, or one an optimised link makes whole (<see cref="LinksOptimisedAtOnce"/>).
	/// </summary>
	public void QueueFallbackParts( in GraphicsPipelineInfo info, bool predicted = false )
	{
		if ( !FastLinks( info ) ) return;
		const PipelineParts parts = PipelineParts.PreRasterization | PipelineParts.FragmentShader;
		if ( predicted )
		{
			QueuePipelineParts( info, parts, order: int.MinValue );
			return;
		}

		lock ( buildQueue )
		{
			if ( stopBuilding ) return;
			fallbackQueue.Enqueue( (info, parts, null) );
			StartBuilders();
			Monitor.Pulse( buildQueue );
		}
	}

	/// <summary>Requested fallback parts queued or being made, excluding predictions.</summary>
	public int FallbackPartsPending
	{
		get
		{
			lock ( buildQueue ) return fallbackQueue.Count + buildingFallback + Volatile.Read( ref requestedPartsInFlight );
		}
	}

	/// <summary>A handle whose pipeline the builder threads make; a draw with it before then waits for it.</summary>
	PipelineHandle Defer( in GraphicsPipelineInfo info, ulong layout )
	{
		var (index, generation) = Pipelines.Add( new PipelineRecord
		{
			Layout = layout,
			BindPoint = Bindings.Vk.BindPointGraphics,
			RenderState = RenderStateBits.Pack( info ),
			Pending = true,
			Name = info.Name,
		} );

		var handle = new PipelineHandle( index, generation );
		lock ( buildQueue )
		{
			// A spare builder can compile the fragment part in parallel unless the pipeline will be built whole.
			if ( splitParts && UsesLibraries( info ) && info.FragmentShader.IsValid && !MakesWholeAtOnce( info, layout ) ) urgentQueue.Enqueue( (info, PipelineParts.FragmentShader, null) );
			buildQueue.Add( (handle, info, layout, System.Diagnostics.Stopwatch.GetTimestamp()) );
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

		QueueRecordedUnshaded();
		if ( !options.DeferRecordedShaders ) PrewarmRecordedShaders();
	}

	void QueueRecordedUnshaded()
	{
		foreach ( var entry in partManifest.Take( 0 ) ?? [] ) QueueRecorded( entry, default );
	}

	/// <summary>Make the parts recorded for <paramref name="game"/>, once per device, and record what's drawn from now on as its own.</summary>
	public void PrewarmRecordedShaders( string game = null )
	{
		if ( disposed ) return;
		LoadGamePipelineCache();
		if ( partManifest is null ) return;
		if ( partManifest.Game != game )
		{
			partManifest.Game = game;
			RecordingGame++;
			QueueRecordedUnshaded();
		}

		// Shader parts from the SPIR-V kept beside the manifest, in the order the last run first needed them, so a first
		// frame's parts don't wait for its program to compile or its variant to be made: the program's own module finds them
		// by SPIR-V. On a worker, so making the device doesn't wait for the files
		spirvLoad = Task.WhenAll( spirvLoad ?? Task.CompletedTask, Task.Run( () => LoadRecordedSpirv( game ) ) );
	}

	internal int RecordingGame { get; private set; }

	internal void RecordUse( ref PipelineRecord record )
	{
		record.RecordedGame = RecordingGame;
		partManifest.Use( record.ManifestLine );
		if ( record.Parts is not { } parts ) return;
		partManifest.Use( parts.VertexInput?.ManifestLine );
		partManifest.Use( parts.PreRasterization.ManifestLine );
		partManifest.Use( parts.Fragment.ManifestLine );
		partManifest.Use( parts.Output.ManifestLine );
	}

	// SPIR-V of shaders the manifest has parts of, by hash (spirv/<hash>.spv beside it), and the modules made from it
	string spirvFolder;
	Task spirvLoad;
	Action<UInt128> queueingRecordedParts;
	readonly HashSet<UInt128> spirvKept = new();

	string SpirvPath( UInt128 hash ) => System.IO.Path.Combine( spirvFolder, $"{hash:x32}.spv" );

	void LoadRecordedSpirv( string game )
	{
		foreach ( var (index, generation, record) in Shaders.AllWithHandles() ) QueueRecordedParts( new ShaderHandle( index, generation ), record.Hash );

		foreach ( var hash in partManifest.ShadersByRank() )
		{
			if ( disposed || partManifest.Game != game ) return;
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
				CacheUnusable( "spirv_cache", e is GpuException { Call: { } call } ? call : "SpirvHash", e is GpuException { Result: not 0 } g ? VkName( ((Bindings.VkResult)g.Result).ToString() ) : "damaged spirv" );
				TryDelete( SpirvPath( hash ) );
			}
		}
	}

	/// <summary>Persist each module's SPIR-V once for manifest replay.</summary>
	void KeepSpirv( UInt128 hash, ReadOnlySpan<byte> spirv, byte[] immutable )
	{
		if ( partManifest is null ) return;
		lock ( spirvKept )
		{
			if ( !spirvKept.Add( hash ) ) return;
		}

		var path = SpirvPath( hash );
		if ( System.IO.File.Exists( path ) ) return;
		var bytes = immutable ?? spirv.ToArray();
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
			computeWarmupQueue.Enqueue( (recorded, PipelinePartManifest.Compute, line) );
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
			while ( urgentQueue.Count + buildQueue.Count + computeWarmupQueue.Count + fallbackQueue.Count + prepareQueue.Count + speculativeQueue.Count + building > 0 )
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

	/// <summary>Called as a builder takes a pipeline draws asked for (<see cref="TakeDeferred"/>), under the queues' lock. For tests.</summary>
	internal Action<PipelineHandle> DeferredTaken { get; set; }

	/// <summary>Called as a builder takes work, under the queues' lock: true for a pipeline a draw asked for, false for a part. For tests.</summary>
	internal Action<bool, string> BuilderTook { get; set; }
	internal Action<PipelineParts> BeforePartBuild { get; set; }
	internal bool FallbackQueueIdle
	{
		get { lock ( buildQueue ) return fallbackQueue.Count + buildingFallback == 0; }
	}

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
			builders[i] = new Thread( Build ) { IsBackground = true, Priority = BuilderPriority, Name = $"Borealis.Vulkan pipeline builder {i}" };
			builders[i].Start();
		}
	}

	readonly Dictionary<int, (string Name, long Started)> activeBuilds = new();
	long buildsFinished;

	/// <summary>Queue depths and the longest running builder job for slow load reports.</summary>
	public string DescribePipelineWork()
	{
		lock ( buildQueue )
		{
			var oldest = activeBuilds.Count == 0 ? default : activeBuilds.Values.MinBy( job => job.Started );
			var age = activeBuilds.Count == 0 ? "none" : $"{oldest.Name ?? "unnamed"} ({Environment.TickCount64 - oldest.Started} ms)";
			return $"draws={buildQueue.Count + buildingDeferred}, split={urgentQueue.Count}, compute={computeQueuedPending.Count}, " +
				$"fallback={FallbackPartsPending}, queued ahead={prepareQueue.Count}, speculative={speculativeQueue.Count}, " +
				$"active={building}, finished={buildsFinished}, oldest={age}";
		}
	}

	bool CanBuild() => !holdBuilders && (buildQueue.Count != 0 || urgentQueue.Count != 0 || fallbackQueue.Count != 0 ||
		buildingAhead < AheadLimit && (computeWarmupQueue.Count != 0 || prepareQueue.Count != 0 || speculativeQueue.Count != 0));

	void Build()
	{
		var worker = Environment.CurrentManagedThreadId;
		while ( true )
		{
			(PipelineHandle Handle, GraphicsPipelineInfo Info, ulong Layout, long Requested) job = default;
			(GraphicsPipelineInfo Info, PipelineParts Parts, string Line) prepare = default;
			bool isJob, ahead, fallback, guess = false;
			lock ( buildQueue )
			{
				// Parts made ahead never take the last builders: a draw's pipeline asked for meanwhile starts at once
				while ( !stopBuilding && !CanBuild() ) Monitor.Wait( buildQueue );
				if ( stopBuilding ) return;

				// Draws and their split parts first. Keep the reserved builders available to draws and fallbacks.
				isJob = TakeDeferred( out job );
				if ( isJob ) DeferredTaken?.Invoke( job.Handle );
				var urgent = !isJob && urgentQueue.TryDequeue( out prepare );
				// Start the first dispatch promptly, then alternate while both queues have work.
				var compute = !isJob && !urgent && !fallbackTurn && buildingAhead < AheadLimit && computeWarmupQueue.TryDequeue( out prepare );
				fallback = !isJob && !urgent && !compute && fallbackQueue.TryDequeue( out prepare );
				if ( compute || fallback ) fallbackTurn = compute && fallbackQueue.Count > 0;
				ahead = !urgent && !isJob && !fallback;
				if ( ahead && !compute && !prepareQueue.TryDequeue( out prepare, out _ ) )
				{
					prepare = speculativeQueue.Dequeue();
					guess = true;
				}

				var name = isJob ? job.Info.Name : prepare.Info.Name;
				activeBuilds[worker] = (name, Environment.TickCount64);
				BuilderTook?.Invoke( isJob, name );
				building++;
				if ( isJob ) buildingDeferred++;
				if ( ahead ) buildingAhead++;
				if ( fallback ) buildingFallback++;
			}

			var madeDeferred = false;
			try
			{
				if ( isJob ) madeDeferred = MakeDeferred( job.Handle, job.Info, job.Layout, job.Requested );
				else if ( prepare.Parts == PipelinePartManifest.Compute ) MakeComputeAhead( prepare.Info, prepare.Line );
				else if ( prepare.Parts == WholeAhead ) MakeWholeAhead( prepare.Info );
				else PrepareParts( prepare.Info, prepare.Parts, guess, fallback );
			}
			catch ( Exception e ) when ( e is GpuException or InvalidOperationException or ArgumentException )
			{
				// A part made ahead that fails is made again, and reported, by the pipeline that needs it (and a manifest's line
				// for it dropped; not when its shader went meanwhile); a pipeline that fails is marked so draws waiting for it stop,
				// and reported once (each is made once)
				if ( isJob ) PipelineFailed( job.Handle, job.Info, e );
				else if ( e is GpuException && prepare.Line is { } line ) partManifest?.Drop( line );
			}
			finally
			{
				lock ( buildQueue )
				{
					activeBuilds.Remove( worker );
					buildsFinished++;
					building--;
					if ( !isJob && prepare.Parts == PipelinePartManifest.Compute && prepare.Line is { } made ) computeQueuedPending.Remove( made );
					if ( isJob )
					{
						buildingDeferred--;
						if ( madeDeferred ) deferredMade++;
					}

					if ( ahead ) buildingAhead--;
					if ( fallback ) buildingFallback--;

					Monitor.PulseAll( buildQueue );
				}
			}
		}
	}

	/// <summary>The pipeline draws asked for first. Caller holds the build queue lock.</summary>
	bool TakeDeferred( out (PipelineHandle Handle, GraphicsPipelineInfo Info, ulong Layout, long Requested) job )
	{
		if ( buildQueue.Count == 0 )
		{
			job = default;
			return false;
		}

		job = buildQueue[0];
		buildQueue.RemoveAt( 0 );
		return true;
	}

	// One a draw asked for (DeferredPipelines): true when it's made, which the caller counts as it stops counting it as building
	bool MakeDeferred( PipelineHandle handle, in GraphicsPipelineInfo info, ulong layout, long requested )
	{
		if ( !Pipelines.IsAlive( handle.Index, handle.Generation ) )
			return false;

		// Its owner destroyed a shader before the pipeline: it can never be made (said once, by name, in PipelineFailed)
		foreach ( var shader in (ReadOnlySpan<ShaderHandle>)[info.VertexShader, info.FragmentShader, info.MeshShader, info.TaskShader] )
		{
			if ( shader.IsValid && !Shaders.IsAlive( shader.Index, shader.Generation ) ) throw new InvalidOperationException( $"its shader module {shader.Index} was destroyed before the pipeline was made; destroy a pipeline before its shaders" );
		}

		var (pipeline, parts, optimised) = BuildGraphicsPipeline( info, layout, timeLink: false, out _ );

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

		var took = System.Diagnostics.Stopwatch.GetTimestamp() - requested;
		Interlocked.Add( ref deferredTicks, took );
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
			computeWarmupQueue.Clear();
			buildQueue.Clear();
			fallbackQueue.Clear();
			fallbackTurn = false;
			prepareQueue.Clear();
			speculativeQueue.Clear();
			computeQueuedPending.Clear();
			building = 0;
			buildingAhead = 0;
			buildingFallback = 0;
			Monitor.PulseAll( buildQueue );
		}
	}
}
