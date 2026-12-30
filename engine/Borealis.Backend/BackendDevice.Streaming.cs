using Borealis.Source2.Materials;
using Borealis.Source2.Models;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Backend;

/// <summary>
/// Reads model files, materials and textures on workers. The caller creates GPU resources within the frame's
/// <see cref="LoadBudgetMs"/> budget.
/// </summary>
public sealed partial class BackendDevice
{
	readonly ConcurrentDictionary<string, Task<ModelFile>> modelReads = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, (MaterialFile File, long ReadAt)> readMaterials = new( StringComparer.OrdinalIgnoreCase );

	// A texture read ahead and any image and upload buffer made for it on the worker, under loadedTextures' lock.
	readonly Dictionary<string, (TextureFile File, Borealis.Vulkan.TextureHandle Image, Borealis.Vulkan.BufferHandle Staged, long ReadAt)> readTextures = new( StringComparer.OrdinalIgnoreCase );

	long readAheadBytes;

	/// <summary>Bytes of the mips of textures read ahead that nothing has made yet, for stats.</summary>
	internal long ReadAheadBytes => Volatile.Read( ref readAheadBytes );

	/// <summary>The most <see cref="ReadAheadBytes"/> at once so far, for stats.</summary>
	internal long PeakReadAheadBytes { get; private set; }

	/// <summary>
	/// Readers wait when retained file buffers and pooled arrays reach this many bytes of capacity. Zero disables the wait.
	/// </summary>
	public static long ReadAheadMaxBytes { get; set; } = 128L << 20;

	/// <summary>How long a texture's read waits for <see cref="ReadAheadMaxBytes"/> to have room at most, then reads anyway.</summary>
	public static int ReadAheadWaitMs { get; set; } = 250;

	// On a worker: what's read ahead is made by the frame's thread, so its reads may outrun it; wait a while for room, not
	// for ever, as what fills it may be waiting for a model this read is part of
	void WaitForReadAheadRoom()
	{
		var max = ReadAheadMaxBytes;
		if ( max <= 0 || ReadAheadBytes < max ) return;
		var start = Stopwatch.GetTimestamp();
		while ( ReadAheadBytes >= max && !workItems.IsClosed && Stopwatch.GetElapsedTime( start ).TotalMilliseconds < ReadAheadWaitMs ) Thread.Sleep( 1 );
	}

	// A texture read ahead joins readTextures (sign 1) or leaves it (-1), under loadedTextures' lock: its pooled mips (the image
	// and staging its worker made are held in the upload budget from before they're made until they're used or destroyed)
	void CountAhead( in (TextureFile File, Borealis.Vulkan.TextureHandle Image, Borealis.Vulkan.BufferHandle Staged, long ReadAt) ahead, int sign )
	{
		if ( ahead.File is not { } file ) return;
		var bytes = readAheadBytes + sign * file.HeldBytes;
		Volatile.Write( ref readAheadBytes, bytes );
		if ( bytes > PeakReadAheadBytes ) PeakReadAheadBytes = bytes;
	}

	/// <summary>
	/// Read-ahead data is kept through the build backlog, but not indefinitely if nothing loads its exact path: this many
	/// seconds. For tests.
	/// </summary>
	internal static double ReadAheadSeconds { get; set; } = 30;

	void FreeIdleReadAhead()
	{
		var due = Stopwatch.GetTimestamp() - (long)(ReadAheadSeconds * Stopwatch.Frequency);
		// ConcurrentDictionary allocates an enumerator even when empty.
		if ( !readMaterials.IsEmpty )
		{
			foreach ( var entry in readMaterials )
			{
				if ( entry.Value.ReadAt <= due ) readMaterials.TryRemove( entry );
			}
		}

		lock ( loadedTextures )
		{
			foreach ( var (path, ahead) in readTextures )
			{
				if ( ahead.ReadAt > due ) continue;
				readTextures.Remove( path );
				CountAhead( ahead, -1 );
				ReleaseAhead( ahead );
			}
		}

		FreeUnmadeModelReads( due );
	}

	// Model reads no model was made from, by when they were first seen so, and the paths of the models made (reused)
	readonly Dictionary<string, long> unmadeReads = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> madePaths = new( StringComparer.OrdinalIgnoreCase );
	int madeCapacity;

	// Model reads begun and models made or freed, counted; the count the last look at the reads saw, and whether a read was
	// still going then. A look with nothing new to see is skipped: it walked every made model and every read each frame
	int modelReadChanges, modelReadsSeen = -1;
	bool modelReadsOpen;

	/// <summary>
	/// On the frame thread, discard unused model reads after <see cref="ReadAheadSeconds"/>. The next request reads the
	/// model again.
	/// </summary>
	void FreeUnmadeModelReads( long due )
	{
		if ( modelReads.IsEmpty && unmadeReads.Count == 0 ) return;

		var changes = Volatile.Read( ref modelReadChanges );
		if ( unmadeReads.Count == 0 && !modelReadsOpen && changes == modelReadsSeen ) return;
		(modelReadsSeen, modelReadsOpen) = (changes, false);

		madePaths.Clear();
		foreach ( var key in streamedModels.Keys ) madePaths.Add( key.Path );

		var now = Stopwatch.GetTimestamp();
		foreach ( var (path, read) in modelReads )
		{
			if ( !read.IsCompleted )
			{
				modelReadsOpen = true;
				continue;
			}

			if ( madePaths.Contains( path ) ) continue;
			if ( !unmadeReads.TryGetValue( path, out var since ) ) unmadeReads[path] = now;
			else if ( since <= due ) modelReads.TryRemove( new KeyValuePair<string, Task<ModelFile>>( path, read ) );
		}

		// Forget those made since, or gone
		foreach ( var path in unmadeReads.Keys )
		{
			if ( madePaths.Contains( path ) || !modelReads.ContainsKey( path ) ) unmadeReads.Remove( path );
		}
	}

	/// <summary>
	/// Minimum size in bytes for a whole texture read ahead to have its image allocated on the worker. Zero disables
	/// allocation ahead.
	/// </summary>
	public static long ImageAheadBytes { get; set; } = 1 << 20;

	/// <summary>Minimum total size across all mips for a worker to stage an image allocated ahead. Zero disables staging ahead.</summary>
	public static long StageAheadBytes { get; set; } = 4 << 20;
	readonly Dictionary<(string Path, ulong Groups), RenderMesh> streamedModels = new();
	int readsPending;
	ulong loadFrame, budgetFrame;
	long budgetEnd;

	/// <summary>
	/// Whether whoever asks for models here (the game window's mirror) loads them with <see cref="LoadModelAsync"/> rather
	/// than <see cref="LoadModel"/>.
	/// </summary>
	public bool AsyncModels { get; set; }

	/// <summary>
	/// Whether material textures stream (<see cref="TextureStreamer"/>): made from their tails, with the mips their draws
	/// ask for read and swapped in later, within video memory's room. Set before loading anything.
	/// </summary>
	public bool StreamTextures { get; set; }

	/// <summary>
	/// While set, streamed textures are made with every mip rather than from their tails, for a render that can't wait for
	/// them. They still stream: mips nothing asks for go back later.
	/// </summary>
	internal bool LoadTexturesWhole { get; set; }

	/// <summary>A budget in bytes for streamed textures, or 0 for as much as video memory has room for.</summary>
	public long TextureBudgetBytes
	{
		get => Streamer.BudgetBytes;
		set => Streamer.BudgetBytes = value;
	}

	/// <summary>
	/// The largest side a streamed texture's mips may have, or 0 for any: the texture quality's
	/// <c>r_texture_stream_max_resolution</c>. Textures that hold finer mips give them back. Cube maps don't stream: they
	/// load no finer than it is then, and keep what they loaded.
	/// </summary>
	public int TextureMaxSide
	{
		get => Streamer.MaxSide;
		set => Streamer.MaxSide = value;
	}

	TextureStreamer streamer;

	/// <summary>Textures of this device disposed so far (<see cref="BackendTexture.Dispose"/>, any thread): the streamer looks for disposed ones when it moves.</summary>
	internal int TexturesDisposed;

	// Made once whichever thread asks first: the engine's texture loads keep their images with it from workers too
	internal TextureStreamer Streamer => Volatile.Read( ref streamer ) ?? MakeStreamer();

	TextureStreamer MakeStreamer()
	{
		Interlocked.CompareExchange( ref streamer, new TextureStreamer( this ) { Loading = loading, CopyResidentMips = !HasSwitch( "-borealisvulkan-nomipcopy" ) }, null );
		return streamer;
	}

	internal override bool StreamsTextures => StreamTextures;

	internal override void AddTextureSizes( ITextureSizeSource source )
	{
		if ( StreamTextures ) Streamer.AddSource( source );
	}

	internal override void RemoveTextureSizes( ITextureSizeSource source ) => streamer?.RemoveSource( source );

	/// <summary>
	/// Whether streamed textures still want mips they don't hold and have room for, or have builds in flight. What
	/// measures or compares frames waits until it's false, as for <see cref="LoadingModels"/>.
	/// </summary>
	public bool StreamingTextures => streamer is { } s && s.Waiting > 0;

	/// <summary>Streaming counts and memory totals for the window's statistics.</summary>
	public string DescribeStreaming() => streamer is not { } s ? null
		: $"streamed textures {s.Count}, {s.ResidentBytes >> 20} MiB resident, {s.WantedBytes >> 20} MiB wanted, {s.BuildsInFlight} building, {s.GivenBack} given back";

	/// <summary>Current and requested residency in bytes, plus builds in flight. Null before the streamer exists.</summary>
	public (long Resident, long Wanted, int Building)? StreamingStats => streamer is { } s ? (s.ResidentBytes, s.WantedBytes, s.BuildsInFlight) : null;

	/// <summary>
	/// An ask for <paramref name="size"/> texels of one texture (the engine's <c>Texture.MarkUsed</c>), as a draw of its
	/// material asks; nothing for a texture that doesn't stream. Any thread.
	/// </summary>
	internal void AskTexture( GpuTexture texture, int size )
	{
		if ( streamer is not { } s || texture is not BackendTexture { Stream: { } stream } ) return;
		stream.Asks.Ask( s, size );
	}

	/// <summary>A draw's texture size (<c>TextureSizes</c>) for its material's streamed textures, from any recording thread.</summary>
	internal void AskTextures( GpuMaterial material, int size )
	{
		if ( streamer is not { } s ) return;
		switch ( material )
		{
			case BackendMaterial m: m.Asks.Ask( s, size ); break;
			case SurfaceMaterial m: m.Asks.Ask( s, size ); break;
		}
	}

	/// <summary>
	/// Main thread time each frame may spend making models whose files have been read (<see cref="LoadModelAsync"/>), at
	/// least: while frames are slower (a map loading), up to <see cref="LoadBudgetShare"/> of the last one.
	/// </summary>
	public double LoadBudgetMs { get; set; } = 6;

	/// <summary>
	/// Fraction of the previous frame available for model creation, bounded by <see cref="LoadBudgetMs"/> and
	/// <see cref="LoadBudgetMaxMs"/>. The upload budget scales with it.
	/// </summary>
	public double LoadBudgetShare { get; set; } = 0.25;

	/// <summary>Maximum frame time in milliseconds for model creation.</summary>
	public double LoadBudgetMaxMs { get; set; } = 32;

	long lastFrameStart, lastFrameTicks;

	/// <summary>
	/// Bytes of buffers and textures each frame may upload for what <see cref="LoadModelAsync"/> and
	/// <see cref="LoadTextureAsync"/> make, so the GPU isn't held up copying a whole map in one frame.
	/// </summary>
	public long LoadUploadBytes { get; set; } = 32 << 20;

	/// <summary>
	/// Use the loading-screen budgets for model creation, uploads and texture streaming. Starting a load opens new geometry
	/// pages, queues common pipelines and defers optimized pipeline links.
	/// </summary>
	public bool Loading
	{
		get => loading;
		set
		{
			// The host can clear Loading at frame start and set it again later that frame. Debounce that transition so it does not
			// restart the load.
			if ( value && !loading && (loadingEndedFrame is not { } ended || loadFrame > ended + 1) )
			{
				gpuDrivenTables?.StartNewPages();
				QueueLoadPipelines();
			}

			if ( !value && loading ) loadingEndedFrame = loadFrame;
			loading = value;
			if ( streamer is { } textures ) textures.Loading = value;
			Gpu.HoldRelocation = value;
			Gpu.BuildersYield = !value;
			Gpu.HoldOptimisedLinks = value;
			Borealis.Slang.Native.SlangWorkers.Yield = !value;
		}
	}

	bool loading;

	// The frame (loadFrame) the last load ended in, if one has
	ulong? loadingEndedFrame;

	/// <summary>Main thread time a frame behind a loading screen may spend making models (<see cref="Loading"/>).</summary>
	public double LoadingBudgetMs { get; set; } = 100;

	/// <summary>Bytes a frame behind a loading screen may upload for what's made (<see cref="Loading"/>).</summary>
	public long LoadingUploadBytes { get; set; } = 256 << 20;

	/// <summary>Models still being read on workers for <see cref="LoadModelAsync"/>.</summary>
	public int ModelReadsPending => Volatile.Read( ref readsPending );

	/// <summary>
	/// Whether models are still loading: being read, or asked for in the last two frames and not made yet. What measures or
	/// compares frames waits until it's false.
	/// </summary>
	public bool LoadingModels => ModelReadsPending > 0 || pendingFrame + 2 > loadFrame;

	/// <summary>
	/// Whether shader stages, deferred draw pipelines or load-time pipelines are still being prepared. The loading screen
	/// waits for this work.
	/// </summary>
	public bool CompilingShaders => CompilingStages || Gpu.DeferredPipelines.Pending > 0;

	/// <summary>
	/// <see cref="CompilingShaders"/> but for the pipelines the builders make: shader stages and surfaces being compiled, the
	/// compute pipelines a load queued ahead (<see cref="QueueLoadPipelines"/>) and the parts of its materials' fallbacks.
	/// </summary>
	public bool CompilingStages => Passes.Compiling > 0 || (surfaces?.Compiling ?? 0) > 0 || LoadPipelinesPending;

	/// <summary>Stages requested by draws, surface compiles and fallback parts, excluding optional pipeline warmup.</summary>
	public bool CompilingSceneStages => Passes.CountCompiling( includeReplay: false ) > 0 || (surfaces?.Compiling ?? 0) > 0 || Gpu.FallbackPartsPending > 0;

	/// <summary>Snapshot for diagnosing a slow content wait.</summary>
	public string DescribeShaderWork() => $"passes={Passes.CountCompiling( includeReplay: false )}/{Passes.Compiling}, surfaces={surfaces?.Compiling ?? 0}, " +
		$"queuing load={loadPipelines is { IsCompleted: false }}, {Gpu.DescribePipelineWork()}";

	/// <summary>The time between the last two frames' starts, for the load budget.</summary>
	void TimeFrame()
	{
		var now = Stopwatch.GetTimestamp();
		lastFrameTicks = lastFrameStart == 0 ? 0 : now - lastFrameStart;
		lastFrameStart = now;
	}

	ulong pendingFrame;

	/// <summary>
	/// Where content reads run (models, their materials and textures, streamed mips): the thread pool, at most a core's worth
	/// at once. Started one task each, a map's thousands of reads grew the pool to hundreds of threads that slowed each other
	/// and the main thread.
	/// </summary>
	internal static TaskScheduler Reads { get; } = new ConcurrentExclusiveSchedulerPair( TaskScheduler.Default, Math.Max( Environment.ProcessorCount - 2, 2 ) ).ConcurrentScheduler;

	/// <summary>Run a content read on <see cref="Reads"/>.</summary>
	internal static Task<T> Read<T>( Func<T> read ) => Task.Factory.StartNew( read, CancellationToken.None, TaskCreationOptions.DenyChildAttach, Reads );

	/// <summary>Run a content read on <see cref="Reads"/>, with its state passed rather than captured.</summary>
	internal static Task<T> Read<T>( Func<object, T> read, object state ) => Task.Factory.StartNew( read, state, CancellationToken.None, TaskCreationOptions.DenyChildAttach, Reads );

	/// <summary>
	/// Load the requested mesh groups with the default material group. A null result with <paramref name="pending"/> set
	/// means retry after the read or frame budget allows. Call on one thread at a time.
	/// </summary>
	/// <remarks>Unpinned models require a <see cref="HoldModel"/> while in use and a matching <see cref="ReleaseModel"/>. Pinning is permanent for the cached model.</remarks>
	public RenderMesh LoadModelAsync( string path, ulong meshGroups, out bool pending, bool pin = true )
	{
		pending = false;
		if ( string.IsNullOrEmpty( path ) ) return null;
		if ( streamedModels.TryGetValue( (path, meshGroups), out var made ) )
		{
			if ( pin && made is not null ) PinModel( made );
			return made;
		}

		// A model whose file wasn't there is looked for again once the content changes or its wait is over
		if ( missingModels.Count > 0 && missingModels.TryGetValue( path, out var missing ) && missing.Content == Content.Version && Stopwatch.GetTimestamp() < missing.RetryAt )
			return null;

		var read = ReadModel( path );
		if ( !read.IsCompleted )
		{
			pending = true;
			pendingFrame = loadFrame;
			return null;
		}

		if ( !read.IsCompletedSuccessfully || read.Result is not { } file )
		{
			Missing( path, read );
			return null;
		}

		if ( missingModels.Count > 0 ) missingModels.Remove( path );

		if ( !WithinBudget() )
		{
			pending = true;
			pendingFrame = loadFrame;
			return null;
		}

		// Its buffers and textures written with the frame's next submission, not each waited for
		// What it uploads is the models' share's (every write here is deferred, so counted as they are)
		var deferred = Gpu.DeferredUploadBytes;
		using ( Zones.ModelMake.Start() )
		using ( Gpu.DeferUploads() )
			made = BackendModel.Create( this, file, meshGroups );
		Uploads.Charge( UploadUse.Models, Gpu.DeferredUploadBytes - deferred );
		streamedModels[(path, meshGroups)] = made;

		// Grow the scratch set during loading to avoid resizing it in the first sweep after loading.
		if ( streamedModels.Count > madeCapacity ) madeCapacity = madePaths.EnsureCapacity( streamedModels.Count * 2 );
		Interlocked.Increment( ref modelReadChanges );
		if ( made is not null )
		{
			lock ( modelLives ) modelLives[made] = new ModelLife { Key = (path, meshGroups), Mesh = made, Model = made.Geometry as BackendModel, Pinned = pin };
		}

		return made;
	}

	// Last invalidated revision per source resource.
	readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, System.Runtime.CompilerServices.StrongBox<int>> forgottenAt = new();

	/// <summary>Invalidate <paramref name="sourcePath"/> once per source revision so all callers see the reloaded model.</summary>
	internal RenderMesh LoadModelAsyncAt( string path, ulong meshGroups, out bool pending, bool pin, object source, int revision, string sourcePath )
	{
		if ( source is not null && revision != 0 )
		{
			var seen = forgottenAt.GetValue( source, static _ => new() );
			if ( seen.Value != revision )
			{
				seen.Value = revision;
				InvalidateModel( sourcePath ?? path );
			}
		}

		return LoadModelAsync( path, meshGroups, out pending, pin );
	}

	/// <summary>Initial retry delay in seconds for a missing model. Each further miss doubles the delay up to <see cref="MissingModelMostSeconds"/>.</summary>
	internal static double MissingModelSeconds { get; set; } = 1;

	/// <summary>The longest wait between reads of a model whose file still isn't there (<see cref="MissingModelSeconds"/>).</summary>
	internal static double MissingModelMostSeconds { get; set; } = 60;

	// Models whose files weren't there when read, by path: the content's version then, when to read again, and the wait after
	readonly Dictionary<string, ((int, long) Content, long RetryAt, double Wait, long Miss)> missingModels = new( StringComparer.OrdinalIgnoreCase );

	// Misses noted so far: each one's number (MissOf)
	long misses;

	/// <summary>
	/// Note a model read that found no file. Its read goes, so the next ask after the wait (or a content change) reads again:
	/// kept, it stayed missing until something reloaded it.
	/// </summary>
	void Missing( string path, Task<ModelFile> read )
	{
		modelReads.TryRemove( new KeyValuePair<string, Task<ModelFile>>( path, read ) );
		var wait = missingModels.TryGetValue( path, out var before ) ? Math.Min( before.Wait * 2, MissingModelMostSeconds ) : MissingModelSeconds;

		// Compare against the content revision at read start to catch mounts during the read.
		var content = read.AsyncState is System.Runtime.CompilerServices.StrongBox<(int, long)> began ? began.Value : Content.Version;
		missingModels[path] = (content, Stopwatch.GetTimestamp() + (long)(wait * Stopwatch.Frequency), wait, ++misses);
	}

	/// <summary>Identifier of the current miss, or zero. Callers use it to detect when another request ends the miss.</summary>
	internal long MissOf( string path ) => missingModels.Count > 0 && !string.IsNullOrEmpty( path ) && missingModels.TryGetValue( path, out var missing ) ? missing.Miss : 0;

	/// <summary>Whether a nonzero miss has ended or is due for retry.</summary>
	internal bool MissOver( string path, long miss ) => miss != 0 && (MissOf( path ) != miss || MissingModelDue( path ));

	/// <summary>Whether a model's file wasn't there when last read (<see cref="LoadModelAsync"/> said so without pending).</summary>
	internal bool ModelMissing( string path ) => missingModels.Count > 0 && !string.IsNullOrEmpty( path ) && missingModels.ContainsKey( path );

	/// <summary>Check on the frame thread whether content changes or the retry delay permit another read.</summary>
	internal bool MissingModelDue( string path )
		=> missingModels.Count > 0 && !string.IsNullOrEmpty( path ) && missingModels.TryGetValue( path, out var missing ) && (missing.Content != Content.Version || Stopwatch.GetTimestamp() >= missing.RetryAt);


	/// <summary>
	/// Remove the cached read and all mesh-group variants for this path. Existing holders can keep drawing, and the release
	/// grace period starts when the last hold ends.
	/// </summary>
	internal void InvalidateModel( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return;
		modelReads.TryRemove( path, out _ );
		unmadeReads.Remove( path );
		missingModels.Remove( path );
		Interlocked.Increment( ref modelReadChanges );

		invalidated.Clear();
		foreach ( var (key, _) in streamedModels )
		{
			if ( string.Equals( key.Path, path, StringComparison.OrdinalIgnoreCase ) ) invalidated.Add( key );
		}

		if ( invalidated.Count == 0 ) return;
		lock ( modelLives )
		{
			foreach ( var key in invalidated )
			{
				if ( !streamedModels.Remove( key, out var mesh ) || mesh is null || !modelLives.TryGetValue( mesh, out var life ) ) continue;
				life.Key = default;
				life.Pinned = false;
				if ( life.Holders == 0 ) QueueUnheld( life );
			}
		}

		invalidated.Clear();
	}

	readonly List<(string Path, ulong Groups)> invalidated = new();

	//
	// Model lifetimes: a model loaded for worlds' mirrors is held by each (HoldModel) and freed a while after the last lets
	// go (ReleaseModel), its vertices and indices given back to the GPU-driven pages
	//

	sealed class ModelLife
	{
		public (string Path, ulong Groups) Key;

		public RenderMesh Mesh;

		/// <summary>Its geometry, whose last use (<see cref="BackendModel.LastUsedFrame"/>) says whether anything still draws it.</summary>
		public BackendModel Model;
		public int Holders;
		public bool Pinned;
		public long ReleasedAt;

		/// <summary>The device frame the last holder let it go in.</summary>
		public long ReleasedFrame;

		/// <summary>Whether it has been reported as drawn after its last holder let it go.</summary>
		public bool Reported;

		/// <summary>Whether it's in the unheld models, once however often it was held and let go again.</summary>
		public bool Queued;
	}

	readonly Dictionary<RenderMesh, ModelLife> modelLives = new( ReferenceEqualityComparer.Instance );
	readonly List<ModelLife> unheldModels = new();
	readonly List<RenderMesh> freeing = new();
	HashSet<string> freedPaths;
	List<string> warnings;

	/// <summary>Seconds a model nothing holds is kept, so the same map loaded again soon finds it.</summary>
	public static double ModelGraceSeconds { get; set; } = 10;

	/// <summary>Models freed after nothing held them, for soaks and tests.</summary>
	public int ModelsFreed { get; private set; }

	/// <summary>A world draws <paramref name="mesh"/> (loaded unpinned by <see cref="LoadModelAsync"/>).</summary>
	public void HoldModel( RenderMesh mesh )
	{
		if ( mesh is null ) return;
		lock ( modelLives )
		{
			if ( modelLives.TryGetValue( mesh, out var life ) ) life.Holders++;
		}
	}

	/// <summary>A world that held <paramref name="mesh"/> no longer draws it: the last one lets it go after <see cref="ModelGraceSeconds"/>.</summary>
	public void ReleaseModel( RenderMesh mesh )
	{
		if ( mesh is null ) return;
		lock ( modelLives )
		{
			if ( !modelLives.TryGetValue( mesh, out var life ) || life.Holders == 0 ) return;
			if ( --life.Holders > 0 || life.Pinned ) return;
			QueueUnheld( life );
		}
	}

	void QueueUnheld( ModelLife life )
	{
		life.ReleasedAt = Stopwatch.GetTimestamp();
		life.ReleasedFrame = (long)Gpu.FrameNumber;
		if ( life.Queued ) return;
		life.Queued = true;
		unheldModels.Add( life );
	}

	/// <summary>
	/// Track a runtime model until the last world releases it and its grace period expires. The owner can recreate it if
	/// requested again.
	/// </summary>
	public void TrackModel( RenderMesh mesh )
	{
		if ( mesh is null ) return;
		lock ( modelLives ) modelLives.TryAdd( mesh, new ModelLife { Mesh = mesh, Model = mesh.Geometry as BackendModel } );
	}

	void PinModel( RenderMesh mesh )
	{
		lock ( modelLives )
		{
			if ( modelLives.TryGetValue( mesh, out var life ) ) life.Pinned = true;
		}
	}

	/// <summary>Models kept because something drew them after their last holder let go, for soaks and tests.</summary>
	public int ModelsDrawnUnheld { get; private set; }

	/// <summary>
	/// Free unheld models after their grace period and release empty geometry pages. A draw during the grace period extends
	/// it to protect the buffers.
	/// </summary>
	void FreeUnheldModels()
	{
		if ( unheldModels.Count > 0 )
		{
			var due = Stopwatch.GetTimestamp() - (long)(ModelGraceSeconds * Stopwatch.Frequency);
			lock ( modelLives )
			{
				for ( int i = unheldModels.Count - 1; i >= 0; i-- )
				{
					var life = unheldModels[i];
					if ( life.Holders > 0 || life.Pinned )
					{
						life.Queued = false;
						unheldModels.RemoveAt( i );
						continue;
					}

					if ( life.ReleasedAt > due ) continue;
					if ( life.Model is { } drawn && drawn.LastUsedFrame > life.ReleasedFrame )
					{
						life.ReleasedAt = Stopwatch.GetTimestamp();
						life.ReleasedFrame = (long)Gpu.FrameNumber;
						ModelsDrawnUnheld++;
						if ( !life.Reported ) (warnings ??= new()).Add( drawn.Name );
						life.Reported = true;
						continue;
					}

					life.Queued = false;
					unheldModels.RemoveAt( i );
					modelLives.Remove( life.Mesh );
					freeing.Add( life.Mesh );
					if ( life.Key.Path is not null )
					{
						streamedModels.Remove( life.Key );
						Interlocked.Increment( ref modelReadChanges );
						(freedPaths ??= new( StringComparer.OrdinalIgnoreCase )).Add( life.Key.Path );
					}
				}
			}

			// A freed model's file (its vertices and indices as read) goes too, unless another of its mesh group sets is still made
			if ( freedPaths is { Count: > 0 } )
			{
				foreach ( var key in streamedModels.Keys ) freedPaths.Remove( key.Path );
				foreach ( var path in freedPaths ) modelReads.TryRemove( path, out _ );
				freedPaths.Clear();
			}

			if ( warnings is not null )
			{
				foreach ( var name in warnings ) Warn?.Invoke( $"Borealis.Vulkan: {name} is still drawn after the last world holding it let it go; kept until nothing draws it" );
				warnings.Clear();
			}

			foreach ( var mesh in freeing )
			{
				(mesh.Geometry as BackendModel)?.Free();
				ModelsFreed++;
			}

			// What the models' textures shared memory blocks with is moved out of those left mostly empty
			if ( freeing.Count > 0 && streamer is { } textures ) textures.CompactSoon();
			freeing.Clear();
		}

		lock ( freedMaterials )
		{
			if ( Volatile.Read( ref releasedMaterials ) is { } releases )
			{
				while ( releases.TryDequeue( out var released ) ) freedMaterials.Add( released );
			}

			// Ones let go of that a draw kept from before drew again since (records and objects made for them again): kept while
			// such draws use them, so a record is reused rather than appended again every frame, and retired once they stop
			gpuDrivenTables?.TakeRemade( remadeNow );
			materialCache?.TakeRemade( remadeNow );
			foreach ( var material in remadeNow ) lingering.TryAdd( material, 0 );
			remadeNow.Clear();
			if ( lingering.Count > 0 )
			{
				foreach ( var (material, undrawn) in lingering )
				{
					if ( material.TakeDrawn() ) lingerCounts.Add( (material, 0) );
					else if ( undrawn + 1 > LingerFrames ) lingerDone.Add( material );
					else lingerCounts.Add( (material, undrawn + 1) );
				}

				foreach ( var (material, undrawn) in lingerCounts ) lingering[material] = undrawn;
				foreach ( var material in lingerDone )
				{
					lingering.Remove( material );
					freedMaterials.Add( material );
				}

				lingerCounts.Clear();
				lingerDone.Clear();
			}

			if ( freedMaterials.Count > 0 )
			{
				// A surface's fallback is what the engine's draws take for it: its records go with it
				foreach ( var material in freedMaterials )
				{
					if ( material is SurfaceMaterial { Fallback: { } fallback } ) freedFallbacks.Add( fallback );
				}

				freedMaterials.UnionWith( freedFallbacks );
				freedFallbacks.Clear();

				// Records first, then the objects, which are retired until the frames still on the GPU are done with them
				foreach ( var material in freedMaterials ) material.LetGo = true;
				gpuDrivenTables?.ForgetMaterials( freedMaterials );
				surfaces?.Records.Forget( freedMaterials );

				// Their material objects and sets go, in one pass over the material cache, which hold them and their textures
				// otherwise; one still drawn makes them again. A surface keeps its fallback: a draw kept from before draws with it
				materialCache?.Invalidate( freedMaterials );
				RetiredMaterials?.AddRange( freedMaterials );
				freedMaterials.Clear();
			}
		}

		gpuDrivenTables?.FreeEmptyPages();
		Borealis.Content.ContentBuffers.TrimIdle();
		Scratch.TrimIdle();
	}

	/// <summary>
	/// Read a procedural model's compiled bytes on a worker. The same reader can restore geometry after upload
	/// and must not hold the model alive; it returns null once the model is gone.
	/// </summary>
	public Task<ModelFile> ReadModelAsync( Func<byte[]> save )
		=> ReadModelAsync<object>( read => save() is { } bytes ? ModelFile.Read( bytes, read, save ) : null, null, null );

	/// <summary>
	/// Read a procedural model on a worker. The material predicate checks captured draw state without accessing native
	/// objects or creating materials on the worker.
	/// </summary>
	internal Task<ModelFile> ReadModelAsync<T>( Func<Func<string, byte[]>, ModelFile> read, T state, Func<T, int, int, bool> hasRuntimeMaterial )
	{
		Interlocked.Increment( ref readsPending );
		workItems.Queue();
		return Read( () =>
		{
			var admitted = false;
			try
			{
				if ( !(admitted = StartWorkItem( "read" )) ) return null;
				using var zone = Zones.ModelRead.Start();
				return read( Content.TryRead ) is { } file ? ReadModelAhead( file, state, hasRuntimeMaterial ) : null;
			}
			finally
			{
				Interlocked.Decrement( ref readsPending );
				workItems.End( admitted );
			}
		} );
	}

	/// <summary>
	/// A model <see cref="ReadModelAsync"/> read, made as <see cref="LoadModelAsync"/> makes one: null with
	/// <paramref name="pending"/> set while it's read or once this frame's budget is spent; ask again later. Null without
	/// pending when it couldn't be read. Call on one thread at a time.
	/// </summary>
	public RenderMesh MakeModel( Task<ModelFile> read, ulong meshGroups, bool drawFastPath, out bool pending, bool generateLevels = true )
		=> MakeModel( read, (meshGroups, drawFastPath, generateLevels), static ( device, file, options ) =>
			BackendModel.Create( device, file, options.meshGroups, drawFastPath: options.drawFastPath, generateLevels: options.generateLevels ), out pending );

	internal RenderMesh MakeModel<T>( Task<ModelFile> read, T state, Func<BackendDevice, ModelFile, T, RenderMesh> make, out bool pending )
	{
		pending = false;
		if ( !read.IsCompleted || !WithinBudget() )
		{
			pending = true;
			pendingFrame = loadFrame;
			return null;
		}

		if ( !read.IsCompletedSuccessfully || read.Result is not { } file ) return null;
		var deferred = Gpu.DeferredUploadBytes;
		try
		{
			using ( Zones.ModelMake.Start() )
			using ( Gpu.DeferUploads() )
				return make( this, file, state );
		}
		finally
		{
			Uploads.Charge( UploadUse.Models, Gpu.DeferredUploadBytes - deferred );
		}
	}

	/// <summary>
	/// Whether this frame's <see cref="LoadBudgetMs"/> and <see cref="LoadUploadBytes"/> have room left; they start with the
	/// first thing made in the frame.
	/// </summary>
	bool WithinBudget()
	{
		var now = Stopwatch.GetTimestamp();
		if ( budgetFrame != loadFrame )
		{
			budgetFrame = loadFrame;
			var scale = LoadScale();
			budgetEnd = now + (long)((loading ? LoadingBudgetMs : LoadBudgetMs * scale) * Stopwatch.Frequency / 1000);
			Uploads.SetShare( UploadUse.Models, loading ? LoadingUploadBytes : (long)(LoadUploadBytes * scale) );
		}

		return now <= budgetEnd && Uploads.HasRoom( UploadUse.Models );
	}

	// How much more than LoadBudgetMs (and LoadUploadBytes) the next frame may spend making models: the share of the last
	// frame's time, up to LoadBudgetMaxMs
	double LoadScale() => Math.Clamp( LoadBudgetShare * lastFrameTicks * 1000.0 / Stopwatch.Frequency / LoadBudgetMs, 1.0, Math.Max( LoadBudgetMaxMs / LoadBudgetMs, 1.0 ) );

	/// <summary>Per-frame upload budget shared by models, meshlets, generated LODs and streamed textures.</summary>
	public UploadBudget Uploads { get; }


	readonly ConcurrentDictionary<string, Task> textureReads = new( StringComparer.OrdinalIgnoreCase );

	// A map can have many long stacks of BC6H probe faces. The GPU may pad every slice to 64 KiB,
	// even a slice holding only a few KiB of blocks. Hold the decoded blocks until a draw needs them.
	readonly Dictionary<string, TextureFile> deferredProbes = new( StringComparer.OrdinalIgnoreCase );

	internal bool ProbeDeferred( string path )
	{
		lock ( loadedTextures ) return deferredProbes.ContainsKey( path );
	}

	/// <summary>
	/// Like LoadTextureAsync with a hold, but leave an unused probe on the CPU. On success the caller
	/// owns one hold, can use HeldTexture to upload it, and must ReleaseTexture even if never uploaded.
	/// Other formats and files already on the GPU use the ordinary path.
	/// </summary>
	internal bool HoldProbeAsync( string path, out bool pending )
	{
		pending = false;
		lock ( loadedTextures )
		{
			if ( loadedTextures.ContainsKey( path ) ) return false;
			if ( deferredProbes.ContainsKey( path ) )
			{
				textureLives[path].Holders++;
				return true;
			}
		}

		var read = textureReads.GetOrAdd( path, static ( path, device ) => device.StartTextureRead( path, makeImage: false ), this );
		if ( !read.IsCompleted )
		{
			pending = true;
			pendingFrame = loadFrame;
			return false;
		}

		lock ( loadedTextures )
		{
			if ( !readTextures.TryGetValue( path, out var ahead ) || ahead.Image.IsValid
				|| ahead.File is not { Dimension: Vulkan.TextureDimension.Texture3D, Format: Vulkan.Format.BC6HUfloat, Mips: 1, TopMip: 0 } ) return false;

			textureReads.TryRemove( path, out _ );
			readTextures.Remove( path );
			CountAhead( ahead, -1 );
			deferredProbes.Add( path, ahead.File );
			if ( !textureLives.TryGetValue( path, out var life ) ) textureLives[path] = life = new ContentLife();
			life.Holders++;
			return true;
		}
	}

	/// <summary>
	/// Read a texture on a worker and create it within the frame budget. Retry while <paramref name="pending"/> is set.
	/// Call on one thread at a time and pair <paramref name="hold"/> with <see cref="ReleaseTexture"/>.
	/// </summary>
	public GpuTexture LoadTextureAsync( string path, out bool pending, bool hold = false )
	{
		pending = false;
		if ( string.IsNullOrEmpty( path ) ) return null;
		lock ( loadedTextures )
		{
			if ( loadedTextures.ContainsKey( path ) || deferredProbes.ContainsKey( path ) ) return LoadOnce( path, streamed: false, hold );
		}

		var read = textureReads.GetOrAdd( path, static ( path, device ) => device.StartTextureRead( path ), this );
		if ( !read.IsCompleted || !WithinBudget() )
		{
			pending = true;
			pendingFrame = loadFrame;
			return null;
		}

		textureReads.TryRemove( path, out _ );
		var deferred = Gpu.DeferredUploadBytes;
		try
		{
			using ( Gpu.DeferUploads() )
				return LoadOnce( path, streamed: false, hold );
		}
		finally
		{
			Uploads.Charge( UploadUse.Models, Gpu.DeferredUploadBytes - deferred );
		}
	}

	Task StartTextureRead( string path, bool makeImage = true )
	{
		Interlocked.Increment( ref readsPending );
		workItems.Queue();
		return Read( () =>
		{
			var admitted = false;
			try
			{
				if ( !(admitted = StartWorkItem( "read" )) ) return false;
				ReadTextureAhead( path, makeImage: makeImage );
				return true;
			}
			finally
			{
				Interlocked.Decrement( ref readsPending );
				workItems.End( admitted );
			}
		} );
	}

	readonly ConcurrentDictionary<string, Task> materialReads = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Read a material and its textures on a worker. Return null with <paramref name="pending"/> set until ready, then
	/// return the held material.
	/// </summary>
	public GpuMaterial ModelMaterialAsync( string path, out bool pending )
	{
		pending = false;
		if ( string.IsNullOrEmpty( path ) ) return ModelMaterial( path );
		lock ( sharedMaterials )
		{
			if ( sharedMaterials.ContainsKey( path ) ) return ModelMaterial( path );
		}

		var read = materialReads.GetOrAdd( path, static ( path, device ) => device.StartMaterialRead( path ), this );
		if ( !read.IsCompleted || !WithinBudget() )
		{
			pending = true;
			pendingFrame = loadFrame;
			return null;
		}

		materialReads.TryRemove( path, out _ );
		// Texture uploads for materials count against the models' share.
		var deferred = Gpu.DeferredUploadBytes;
		try
		{
			using ( Gpu.DeferUploads() )
				return ModelMaterial( path );
		}
		finally
		{
			Uploads.Charge( UploadUse.Models, Gpu.DeferredUploadBytes - deferred );
		}
	}

	/// <summary>
	/// Return true if the material is ready to create without reading on the caller's thread. Otherwise start the read
	/// without taking a hold.
	/// </summary>
	public bool MaterialRead( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return true;
		lock ( sharedMaterials )
		{
			if ( sharedMaterials.ContainsKey( path ) ) return true;
		}

		var read = materialReads.GetOrAdd( path, static ( path, device ) => device.StartMaterialRead( path ), this );
		if ( !read.IsCompleted )
		{
			pendingFrame = loadFrame;
			return false;
		}

		materialReads.TryRemove( path, out _ );
		return true;
	}

	/// <summary>Whether no read of a material's files started by <see cref="MaterialRead"/> is still going.</summary>
	public bool MaterialReadDone( string path ) => !materialReads.TryGetValue( path, out var read ) || read.IsCompleted;

	Task StartMaterialRead( string path )
	{
		Interlocked.Increment( ref readsPending );
		workItems.Queue();
		return Read( () =>
		{
			var admitted = false;
			try
			{
				if ( !(admitted = StartWorkItem( "read" )) ) return false;
				ReadMaterialAhead( path );
				return true;
			}
			finally
			{
				Interlocked.Decrement( ref readsPending );
				workItems.End( admitted );
			}
		} );
	}

	/// <summary>Whether a texture has been read for <see cref="LoadTextureAsync"/> (or isn't being), so asking again can make it.</summary>
	public bool TextureRead( string path ) => !textureReads.TryGetValue( path, out var read ) || read.IsCompleted;

	/// <summary>Whether a model's files have been read for <see cref="LoadModelAsync"/>, so asking again can make it.</summary>
	public bool ModelRead( string path ) => modelReads.TryGetValue( path, out var read ) && read.IsCompleted;

	/// <summary>Whether an asynchronous model read is still in progress.</summary>
	internal bool ModelReading( string path ) => !string.IsNullOrEmpty( path ) && modelReads.TryGetValue( path, out var read ) && !read.IsCompleted;

	/// <summary>A model's file as <see cref="LoadModelAsync"/> reads it, on a worker, shared with it: null where there's none.</summary>
	public Task<ModelFile> ReadModel( string path ) => modelReads.GetOrAdd( path, static ( path, device ) => device.StartRead( path ), this );

	Task<ModelFile> StartRead( string path )
	{
		Interlocked.Increment( ref readsPending );
		Interlocked.Increment( ref modelReadChanges );
		workItems.Queue();
		// The content version as the read began, as the task's state: what Missing reads
		var content = new System.Runtime.CompilerServices.StrongBox<(int, long)>( Content.Version );
		return Read( _ =>
		{
			var admitted = false;
			try
			{
				if ( !(admitted = StartWorkItem( "read" )) ) return null;
				using var zone = Zones.ModelRead.Start();
				return ReadModelAhead( path );
			}
			finally
			{
				Interlocked.Decrement( ref readsPending );
				workItems.End( admitted );
			}
		}, content );
	}

	// On a worker: the model's file, and its materials' files and textures, read and decoded for the thread that makes them
	ModelFile ReadModelAhead( string path )
		=> ReadContent( path ) is { } data ? ReadModelAhead<object>( ModelFile.Read( data, Content.TryRead, () => ReadContent( path ) ), null, null ) : null;

	byte[] ReadContent( string path )
	{
		using var zone = Zones.ContentRead.Start();
		return Content.TryRead( path );
	}

	ModelFile ReadModelAhead<T>( ModelFile file, T state, Func<T, int, int, bool> hasRuntimeMaterial )
	{
		for ( int mesh = 0; mesh < file.Meshes.Count; mesh++ )
		{
			var draws = file.Meshes[mesh].DrawCalls;
			bool mayUseRuntimeMaterial = hasRuntimeMaterial is not null && file.DrawsAtLod( mesh, 0 );
			for ( int draw = 0; draw < draws.Count; draw++ )
			{
				var call = draws[draw];
				// Match BackendModel.Create: a live LOD 0 material replaces the file when the draw can't use the shadow fast path.
				if ( mayUseRuntimeMaterial && (call.Flags & MeshDrawFlags.ShadowFastPath) == 0 && hasRuntimeMaterial( state, mesh, draw ) ) continue;
				ReadMaterialAhead( file.MaterialFor( call.Material, 0 ) );
			}
		}

		return file;
	}

	void ReadMaterialAhead( string path )
	{
		if ( string.IsNullOrEmpty( path ) || readMaterials.ContainsKey( path ) ) return;
		lock ( sharedMaterials )
		{
			if ( sharedMaterials.ContainsKey( path ) ) return;
		}

		MaterialFile file;
		using ( Zones.MaterialRead.Start() )
		{
			if ( ReadContent( path ) is not { } data || ReadMaterial( data ) is not { } read ) return;
			file = read;
		}

		readMaterials.TryAdd( path, (file, Stopwatch.GetTimestamp()) );

		// Its shader too: the first load of one reads a large file, and a package's may recompile; and the render state its
		// stencil check reads (a pass module's preprocessed lines)
		if ( !string.IsNullOrEmpty( file.Shader ) )
		{
			using var zone = Zones.ShaderRead.Start();
			BackendMaterial.ReadStencilAhead( Shaders, Shaders.Load( file.Shader ), file );
		}

		foreach ( var (_, texture) in file.Textures ) ReadTextureAhead( texture, tail: StreamTextures );
	}

	void ReadTextureAhead( string path, bool tail = false, bool makeImage = true )
	{
		// Nothing more once the device is going (Dispose waits for the read this is part of)
		if ( workItems.IsClosed || string.IsNullOrEmpty( path ) ) return;
		lock ( loadedTextures )
		{
			if ( loadedTextures.ContainsKey( path ) || deferredProbes.ContainsKey( path ) || readTextures.ContainsKey( path ) ) return;
		}

		WaitForReadAheadRoom();
		using var zone = Zones.TextureRead.Start();
		(TextureFile File, Borealis.Vulkan.TextureHandle Image, Borealis.Vulkan.BufferHandle Staged, long ReadAt) ahead = default;
		try
		{
			// A streamed texture's tail, unless it doesn't stream; its mips pooled until Load has written them
			ahead.File = tail ? TextureStreamer.ReadMips( Content, path, TextureFile.Tail ) : null;
			if ( ahead.File is null || (ahead.File.TopMip > 0 && !TextureStreamer.Streams( ahead.File )) )
			{
				var unstreamed = ahead.File;
				ahead.File = null;
				ahead.File = TextureStreamer.ReadUnstreamed( Content, path, unstreamed, TextureMaxSide, decode: false );
			}

			if ( ahead.File is not { } texture ) return;
			var bytes = TextureStreamer.Bytes( texture, 0 );
			if ( makeImage && ImageAheadBytes > 0 && texture.TopMip == 0 && texture.Format != Borealis.Vulkan.Format.Unknown && bytes >= ImageAheadBytes )
			{
				// Each made only with room for it among what workers hold (UploadBudget.TryHold); without, made by the frame
				if ( Uploads.TryHold( 0, bytes ) )
				{
					ahead.Image = CreateAhead( texture, path );
					Uploads.Hold( 0, (ahead.Image.IsValid ? Gpu.MemorySizeOf( ahead.Image ) : 0) - bytes );
				}

				if ( ahead.Image.IsValid && StageAheadBytes > 0 && bytes >= StageAheadBytes && texture.Dimension != Borealis.Vulkan.TextureDimension.Texture3D && Uploads.TryHold( texture.StagedBytes, 0 ) )
				{
					try
					{
						ahead.Staged = Stage( texture );
					}
					finally
					{
						Uploads.Hold( (ahead.Staged.IsValid ? Gpu.SizeOf( ahead.Staged ) : 0) - texture.StagedBytes, 0 );
					}
				}

				// The frame thread uploads from the staging buffer, so it no longer needs the pooled mip arrays.
				if ( ahead.Staged.IsValid ) texture.Release();
			}

			// Without staging, the frame upload needs decoded mips.
			texture.Decode();

			lock ( loadedTextures )
			{
				ahead.ReadAt = Stopwatch.GetTimestamp();
				if ( !loadedTextures.ContainsKey( path ) && !deferredProbes.ContainsKey( path ) && readTextures.TryAdd( path, ahead ) )
				{
					CountAhead( ahead, 1 );
					ahead = default;
				}
			}
		}
		catch ( InvalidDataException )
		{
			// Read again where it's made, which reports it
		}
		finally
		{
			ReleaseAhead( ahead );
		}
	}

	Borealis.Vulkan.TextureHandle CreateAhead( TextureFile texture, string path )
	{
		try
		{
			return texture.CreateEmpty( Gpu, path );
		}
		catch ( Borealis.Vulkan.GpuException )
		{
			return default;
		}
	}

	/// <summary>An upload buffer holding <paramref name="texture"/>'s mips (<see cref="StageAheadBytes"/>), or none when there's no memory for one.</summary>
	Borealis.Vulkan.BufferHandle Stage( TextureFile texture )
	{
		Borealis.Vulkan.BufferHandle staged = default;
		try
		{
			staged = Gpu.CreateBuffer( new Borealis.Vulkan.BufferInfo { Size = texture.StagedBytes, Usage = Borealis.Vulkan.BufferUsage.CopySource, Memory = Borealis.Vulkan.MemoryLocation.Upload, Name = "Staged texture" } );
			texture.Stage( Gpu, staged );
			return staged;
		}
		catch ( Exception e )
		{
			if ( staged.IsValid ) Gpu.Destroy( staged );
			if ( e is not Borealis.Vulkan.GpuException ) throw;
			// Written where it's made instead
			return default;
		}
	}

	void ReleaseAhead( (TextureFile File, Borealis.Vulkan.TextureHandle Image, Borealis.Vulkan.BufferHandle Staged, long ReadAt) ahead )
	{
		if ( ahead.Image.IsValid )
		{
			Uploads.Release( 0, Gpu.MemorySizeOf( ahead.Image ) );
			Gpu.Destroy( ahead.Image );
		}

		if ( ahead.Staged.IsValid )
		{
			Uploads.Release( Gpu.SizeOf( ahead.Staged ), 0 );
			Gpu.Destroy( ahead.Staged );
		}

		ahead.File?.Release();
	}
}
