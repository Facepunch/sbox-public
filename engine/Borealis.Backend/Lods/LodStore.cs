using Borealis.Backend.Meshlets;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Models;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Range = Borealis.Backend.Meshlets.MeshletStore.Range;
using Source = Borealis.Backend.Meshlets.MeshletStore.Source;
using V3 = System.Numerics.Vector3;

namespace Borealis.Backend.Lods;

/// <summary>
/// Builds LOD chains on workers and publishes them when a colour pass needs the range. Each level gets a draw record so
/// culling can select its meshlets independently.
/// </summary>
internal sealed class LodStore : IDisposable
{
	/// <summary>Coarser levels a range can have.</summary>
	public const int MaxLevels = 6;

	/// <summary>
	/// <see cref="DrawRecord.Flags"/> bit of a cluster LOD level's draw record: its meshlet run's records are followed by as
	/// many <see cref="MeshletLodRecord"/>s, which its meshlet culls cut by.
	/// </summary>
	public const uint ClusterLevelFlag = 4;

	/// <summary>Byte stride of a draw's LOD record. Level errors are fractions of the fragment bounds' half diagonal.</summary>
	public const int RecordBytes = LodRecord.Size;

	/// <summary>Bytes before the levels kept per view: counters of level changes (changes, reversals, coarser, finer).</summary>
	public const int StateHeaderBytes = 64;

	/// <summary>Views that keep a level per fragment, with hysteresis; the rest pick theirs afresh each frame.</summary>
	public const int StateSlices = 8;

	/// <summary>Bytes of a view's levels: a byte per aggregate visibility fragment (level, last direction, changed before).</summary>
	public const int StateSliceBytes = GpuDrivenTables.FrameVisibilityFragmentBase;

	const uint CacheMagic = 0x53444F4C, CacheVersion = 13;
	const int CounterRing = 4;

	readonly Device gpu;
	readonly GpuDrivenTables tables;

	public LodConfig Config { get; }

	/// <summary>Where level ranges' meshlets are asked for, or null.</summary>
	public MeshletStore Meshlets { get; set; }

	/// <summary>The device's upload budget, which counts the staging its workers hold (<see cref="UploadBudget.Hold"/>); none in tests.</summary>
	public UploadBudget Uploads { get; init; }

	// An entry's staging buffer goes: uploaded from (once the GPU is done with it), or dropped
	void FreeStaging( Entry entry )
	{
		if ( entry.Staging.IsValid ) gpu.Destroy( entry.Staging );
		Uploads?.Release( entry.StagingBytes, 0 );
		entry.StagingBytes = 0;
		entry.Staging = default;
	}

	/// <summary>Bytes a frame uploads at most (level indices); the rest waits for the next frame.</summary>
	public long FrameUploadBytes { get; set; } = 16 << 20;

	/// <summary>Whether a loading screen hides the frames (<see cref="BackendDevice.Loading"/>): a frame uploads <see cref="LoadingUploadBytes"/>.</summary>
	public bool Loading { get; set; }

	/// <summary>Bytes a frame behind a loading screen uploads at most.</summary>
	public long LoadingUploadBytes { get; set; } = 128 << 20;

	/// <summary>Bytes this frame may upload, by itself: its share of a device's <see cref="Backend.UploadBudget"/>.</summary>
	internal long UploadBudget => Loading ? Math.Max( LoadingUploadBytes, FrameUploadBytes ) : FrameUploadBytes;

	enum Phase { Building, Built, Published, None }

	sealed class Entry
	{
		public Range Range;
		public Source Source;
		public Phase State;
		public LodChain Chain;
		public bool Color;
		public Label Label;
		public (uint First, uint Count)[] Placed;

		/// <summary>Where its cluster LOD level's indices went (count: its full-detail clusters'); count 0 without one.</summary>
		public (uint First, uint Count) ClusterPlaced;
		public readonly List<uint> Draws = new();

		/// <summary>
		/// Its levels in the range's index size one after another (at <see cref="LevelsAt"/>), written on the build worker
		/// (<see cref="Stage"/>) for the upload to copy.
		/// </summary>
		public BufferHandle Staging;
		public long StagingBytes;
		public long[] LevelsAt;

		/// <summary>Cooked levels' own index buffers, with their meshlets, for the levels' meshlet requests; null when made here.</summary>
		public Borealis.Source2.Models.MeshIndexBuffer[] LevelBuffers;

		/// <summary>Its levels were cooked into the model, not made here (tests: <see cref="LevelDrawsForTest"/>).</summary>
		public bool Cooked;
	}

	/// <summary>Stage built colour-pass indices on the worker so the frame thread only records copies.</summary>
	public bool StageOnWorkers { get; init; } = true;

	/// <summary>Whether ranges with cooked levels take them rather than making them (on; <c>-no-cooked-meshlets</c> makes every range's).</summary>
	public bool UseCooked { get; init; } = true;

	/// <summary>
	/// The pools its builds' scratch arrays come from: its device's (<see cref="BackendDevice.Scratch"/>), by default
	/// <see cref="ScratchPools.Shared"/>.
	/// </summary>
	public ScratchPools Scratch { get; init; } = ScratchPools.Shared;

	/// <summary>On the build worker: a chain's levels in the range's index size, in a staging buffer, and their bytes for meshlets.</summary>
	void Stage( Entry entry )
	{
		var wide = entry.Source.Format == IndexFormat.UInt32;
		var levels = entry.Chain.Levels;
		var at = new long[levels.Length];
		long size = 0;
		for ( int k = 0; k < levels.Length; k++ )
		{
			at[k] = size;
			size += (levels[k].Length * (wide ? 4L : 2L) + 3) & ~3L;
		}

		// Without room for its staging (UploadBudget.TryHold), its levels are uploaded from the chain
		var bytes = Math.Max( size, 4 );
		if ( Uploads is not null && !Uploads.TryHold( bytes, 0 ) ) return;
		BufferHandle staging;
		try
		{
			staging = gpu.CreateBuffer( new BufferInfo { Size = bytes, Usage = BufferUsage.CopySource, Memory = MemoryLocation.Upload, Name = "Borealis LOD staging" } );
		}
		catch
		{
			Uploads?.Release( bytes, 0 );
			throw;
		}

		entry.StagingBytes = bytes;
		var mapped = gpu.Map( staging );
		for ( int k = 0; k < levels.Length; k++ )
		{
			var level = levels[k];
			if ( wide ) MemoryMarshal.AsBytes( level.AsSpan() ).CopyTo( mapped[(int)at[k]..] );
			else
			{
				var narrow = MemoryMarshal.Cast<byte, ushort>( mapped.Slice( (int)at[k], level.Length * 2 ) );
				for ( int i = 0; i < level.Length; i++ ) narrow[i] = (ushort)level[i];
			}
		}

		entry.LevelsAt = at;
		entry.Staging = staging;
	}

	// A LOD record of no levels, written over a forgotten range's draws' (read only)
	readonly uint[] noLevels = new uint[RecordBytes / 4];

	/// <summary>
	/// Forget ranges before their page slot is reused. Retry while a build or upload is pending, and clear stale draw
	/// records before writing replacements.
	/// </summary>
	public bool TryForgetPage( int slot )
	{
		lock ( gate )
		{
			foreach ( var (range, entry) in entries )
			{
				if ( range.PageSlot == slot && (entry.State is Phase.Building || entry.State is Phase.Built && entry.Color) ) return false;
			}

			for ( int i = ready.Count - 1; i >= 0; i-- )
			{
				var entry = ready[i];
				if ( entry.Range.PageSlot != slot ) continue;
				FreeStaging( entry );
				ready.RemoveAt( i );
			}

			foreach ( var range in entries.Keys.Where( r => r.PageSlot == slot ).ToList() )
			{
				if ( !entries.Remove( range, out var entry ) || entry.State != Phase.Published ) continue;
				foreach ( var draw in entry.Draws ) records.Enqueue( (draw, noLevels) );
				mayShrink = true;
			}

			foreach ( var range in waitingDraws.Keys.Where( r => r.PageSlot == slot ).ToList() ) waitingDraws.Remove( range );
			levelRanges.RemoveWhere( r => r.PageSlot == slot );
			return true;
		}
	}

	readonly object gate = new();
	readonly Dictionary<Range, Entry> entries = new();
	readonly Dictionary<Range, List<uint>> waitingDraws = new();
	readonly HashSet<Range> levelRanges = new();
	readonly ConcurrentQueue<Entry> built = new();
	readonly List<Entry> ready = new();
	readonly ConcurrentQueue<(uint Draw, uint[] Record)> records = new();

	// Limit concurrent builds without tying up thread pool threads while they wait.
	readonly TaskScheduler workers;
	readonly Action<object> build;

	// Draw records whose slots go back for reuse (ClearDraws): their LOD records are cleared in the next upload
	readonly List<List<uint>> drawClears = new();

	BufferHandle table;
	int tableSlot = -1;
	long tableRecords;
	// Tables it grew out of, with the frame they were retired in: freed once that frame's lists have been submitted
	readonly List<(BufferHandle Buffer, long Frame)> retired = new();
	volatile bool cleared;

	// Workers hold the device through their final staging access, including after a shutdown timeout.
	readonly WorkerLifetime lifetime;

	// Set as Dispose takes the last built ranges (under the gate): a build that ends after frees its staging itself
	bool drained;

	readonly BufferHandle state;
	readonly WeakReference<object>[] sliceOwners = new WeakReference<object>[StateSlices];
	readonly bool[] sliceReady = new bool[StateSlices];
	readonly List<int> sliceClears = new();
	readonly BufferHandle[] counterRing = new BufferHandle[CounterRing];
	long frame;

	/// <summary>Ranges asked for, built, published (with levels placed), dropped (no room for any) and with no level worth making; levels placed and their triangles; the published ranges' own triangles; build time on the workers; ranges read from the cache; levels left out for want of room.</summary>
	public long Requested, Built, Published, Dropped, Simplest, Levels, LevelTriangles, BaseTriangles, BuildTicks, CacheHits, NoRoom;

	/// <summary>Ranges whose levels were cooked into their model, taken as they are.</summary>
	public long CookedHits;

	/// <summary>Ranges of index buffers with cooked meshlets whose levels were made all the same: none cooked, another config, or a range not cooked.</summary>
	public long CookedMisses;

	public LodStore( Device gpu, GpuDrivenTables tables, LodConfig config, int threads, string cacheFolder = null )
	{
		this.gpu = gpu;
		this.tables = tables;
		Config = config;
		CacheFolder = cacheFolder;
		workers = new ConcurrentExclusiveSchedulerPair( TaskScheduler.Default, Math.Max( threads, 1 ) ).ConcurrentScheduler;
		lifetime = new WorkerLifetime( gpu, "LOD build" );
		build = entry =>
		{
			var started = lifetime.Start();
			try
			{
				if ( started ) BuildOn( (Entry)entry );
			}
			finally
			{
				lifetime.End( started );
			}
		};
		GrowTable( null, 1 << 12 );
		state = gpu.CreateBuffer( new BufferInfo { Size = StateHeaderBytes + (long)StateSlices * StateSliceBytes, Usage = BufferUsage.Storage | BufferUsage.CopyDestination | BufferUsage.CopySource, Name = "Borealis LOD levels" } );
	}

	/// <summary>Folder for chains cached by configuration and geometry. A null folder disables the disk cache.</summary>
	public string CacheFolder { get; }

	/// <summary>The LOD table's bindless slot and how many draw records it covers, for the culls; set at a frame's start.</summary>
	public (int Slot, uint Records) Table => cleared ? (Volatile.Read( ref tableSlot ), (uint)Volatile.Read( ref tableRecords )) : (-1, 0u);

	/// <summary>The levels views keep, which the culls bind (<c>BorealisCullLevels</c>).</summary>
	public BufferHandle State => state;

	/// <summary>Slices views hold.</summary>
	public int SlicesTaken
	{
		get
		{
			lock ( sliceOwners ) return sliceOwners.Count( o => o is not null && o.TryGetTarget( out _ ) );
		}
	}

	/// <summary>
	/// Return the view's state slice, or -1 until it is ready. Clear new and reused slices at frame start so every call in
	/// a frame uses the same level-selection state.
	/// </summary>
	public int SliceFor( object view )
	{
		lock ( sliceOwners )
		{
			var free = -1;
			for ( int i = 0; i < StateSlices; i++ )
			{
				if ( sliceOwners[i] is { } owner && owner.TryGetTarget( out var held ) )
				{
					if ( ReferenceEquals( held, view ) ) return sliceReady[i] ? i : -1;
				}
				else if ( free < 0 ) free = i;
			}

			if ( free < 0 ) return -1;
			sliceOwners[free] = new WeakReference<object>( view );
			sliceReady[free] = false;
			sliceClears.Add( free );
			return -1;
		}
	}

	/// <summary>The vertex layouts of the ranges built, and how many of each: which texture coordinates were weighed.</summary>
	public readonly ConcurrentDictionary<string, int> FieldsSeen = new();

	// Consecutive ranges on a worker often share a vertex layout.
	[ThreadStatic] static Borealis.Source2.Models.VertexField[] lastFields;
	[ThreadStatic] static string lastLayoutName;

	static string LayoutName( Borealis.Source2.Models.VertexField[] fields )
	{
		if ( !ReferenceEquals( fields, lastFields ) )
		{
			lastLayoutName = string.Join( " ", fields.Select( f => f.ToString() ) );
			lastFields = fields;
		}

		return lastLayoutName;
	}

	/// <summary>Built ranges no GPU-driven colour pass has drawn, so not published, and their triangles.</summary>
	public (int Ranges, long Triangles) WaitingForColor
	{
		get
		{
			lock ( gate ) return (ready.Count( e => !e.Color ), ready.Where( e => !e.Color ).Sum( e => (long)e.Range.IndexCount / 3 ));
		}
	}

	/// <summary>Ranges still being built, or built and waiting for their upload (not those no colour pass has drawn).</summary>
	public int Pending
	{
		get
		{
			lock ( gate ) return entries.Values.Count( e => e.State is Phase.Building || e.State is Phase.Built && e.Color );
		}
	}

	/// <summary>
	/// What a range draws and where, for reports (<c>borealislab -lod-ranges</c>): its material and its fragment's world
	/// bounds. Kept only while <see cref="Labelled"/>.
	/// </summary>
	public readonly record struct Label( string Material, V3 Center, V3 Extents );

	/// <summary>Whether requests keep their <see cref="Label"/>, for <see cref="Ranges"/>. Set before the first draws.</summary>
	public bool Labelled { get; set; }

	/// <summary>Every range asked for: its label, triangles, whether it simplified no further, and its levels' triangles and errors once built.</summary>
	public List<(Label Label, int Triangles, bool Simplest, int[] Levels, float[] Errors)> Ranges()
	{
		lock ( gate )
		{
			var ranges = new List<(Label, int, bool, int[], float[])>( entries.Count );
			foreach ( var (range, entry) in entries )
			{
				// A published range keeps only its levels' errors and where their indices went
				var chain = entry.Chain;
				var levels = entry.Placed is { } placed ? placed.Select( p => (int)(p.Count / 3) ).ToArray() : chain?.Levels.Select( l => l.Length / 3 ).ToArray() ?? [];
				ranges.Add( (entry.Label, (int)(range.IndexCount / 3), entry.State == Phase.None, levels, chain?.Errors ?? []) );
			}

			return ranges;
		}
	}

	int publishVersion;

	/// <summary>Counts ranges settled (published, or with no levels): what waits for some asks again once it moves.</summary>
	public int PublishVersion => Volatile.Read( ref publishVersion );

	/// <summary>
	/// Return placed levels and errors once the range is settled, including an empty result when it has no levels. Returns
	/// false for pending ranges.
	/// </summary>
	public bool TryGetLevels( in Range range, out (uint First, uint Count)[] placed, out float[] errors )
	{
		placed = [];
		errors = [];
		lock ( gate )
		{
			if ( !entries.TryGetValue( range, out var entry ) ) return range.IndexCount / 3 < Config.MinRangeTriangles;
			if ( entry.State is Phase.Building or Phase.Built ) return false;
			if ( entry.State == Phase.Published )
			{
				placed = entry.Placed;
				errors = entry.Chain.Errors;
			}

			return true;
		}
	}

	/// <summary>
	/// Build levels once per range. Publish only when the colour pass uses those levels too, since its equal-depth test
	/// must match the prepass.
	/// </summary>
	public void Request( in Range range, Source source, bool color, Label label = default )
	{
		if ( range.IndexCount / 3 < Config.MinRangeTriangles ) return;
		lock ( gate )
		{
			if ( entries.TryGetValue( range, out var known ) )
			{
				known.Color |= color;
				return;
			}

			var entry = new Entry { Range = range, Source = source, State = Phase.Building, Color = color, Label = Labelled ? label : default };
			entries[range] = entry;
			if ( waitingDraws.Remove( range, out var draws ) ) entry.Draws.AddRange( draws );
			Requested++;
			Task.Factory.StartNew( build, entry, lifetime.Cancellation, TaskCreationOptions.DenyChildAttach, workers );
		}
	}

	/// <summary>
	/// Pooled vertex attributes for simplification, starting at the lowest referenced vertex. Only the first
	/// <see cref="VertexCount"/> elements of each rented array are valid.
	/// </summary>
	internal readonly struct Attributes : IDisposable
	{
		public readonly V3[] Positions, Normals;
		public readonly List<System.Numerics.Vector2[]> Sets;
		public readonly List<System.Numerics.Vector4[]> Colors;
		public readonly int VertexCount, Offset;
		readonly ScratchPools scratch;

		public Attributes( MeshVertexBuffer vertices, Borealis.Source2.Models.VertexField position, int vertexBase, uint min, int vertexCount, ScratchPools scratch )
		{
			this.scratch = scratch;
			VertexCount = vertexCount;
			Offset = vertexBase + (int)min;
			Sets = new( 4 );
			Colors = new( 4 );
			Normals = null;
			Positions = scratch.Rent<V3>( vertexCount );
			var reader = vertices.GetReader();
			for ( int v = 0; v < vertexCount; v++ )
			{
				var p = reader.Read( position, Offset + v );
				Positions[v] = new V3( p.X, p.Y, p.Z );
			}

			foreach ( var field in vertices.Fields )
			{
				if ( Sets.Count == 4 || !string.Equals( field.Semantic, "TEXCOORD", StringComparison.OrdinalIgnoreCase ) || field.PerInstance ) continue;
				if ( field.Format is not (ColorFormat.R32G32_FLOAT or ColorFormat.R16G16_FLOAT or ColorFormat.R32G32B32_FLOAT or ColorFormat.R32G32B32A32_FLOAT or ColorFormat.R16G16B16A16_FLOAT or ColorFormat.R16G16_UNORM or ColorFormat.R16G16_SNORM) ) continue;
				var set = scratch.Rent<System.Numerics.Vector2>( vertexCount );
				Sets.Add( set );
				for ( int v = 0; v < vertexCount; v++ ) set[v] = Coordinate( reader, field, Offset + v );
			}

			foreach ( var field in vertices.Fields )
			{
				if ( Colors.Count == 4 || field.PerInstance || field.Format != ColorFormat.R8G8B8A8_UNORM ) continue;
				if ( !string.Equals( field.Semantic, "TEXCOORD", StringComparison.OrdinalIgnoreCase ) && !string.Equals( field.Semantic, "COLOR", StringComparison.OrdinalIgnoreCase ) ) continue;
				var set = scratch.Rent<System.Numerics.Vector4>( vertexCount );
				Colors.Add( set );
				for ( int v = 0; v < vertexCount; v++ )
				{
					var c = reader.Read( field, Offset + v );
					set[v] = new System.Numerics.Vector4( c.X, c.Y, c.Z, c.W );
				}
			}

			if ( vertices.Find( "NORMAL" ) is { } normalField && normalField.Format is ColorFormat.R10G10B10A2_UNORM or ColorFormat.R32G32B32_FLOAT or ColorFormat.R32G32B32A32_FLOAT )
			{
				Normals = scratch.Rent<V3>( vertexCount );
				for ( int v = 0; v < vertexCount; v++ ) Normals[v] = Normal( reader, normalField, Offset + v );
			}
		}

		/// <summary>The range's levels from these, or null when it has none.</summary>
		public LodChain Make( ReadOnlySpan<uint> indices, int vertexBase, LodConfig config )
		{
			var (positions, normals, offset) = (Positions, Normals, Offset);
			var readers = Sets.Select( set => (Func<int, System.Numerics.Vector2>)(v => set[v - offset]) ).ToArray();
			var colorReaders = Colors.Select( set => (Func<int, System.Numerics.Vector4>)(v => set[v - offset]) ).ToArray();
			return LodBuilder.Build( indices, v => positions[v - offset], vertexBase, config, readers, normals is null ? null : v => normals[v - offset], colorReaders, scratch );
		}

		/// <summary>The range's cluster LOD level from these, or null when it can't have one.</summary>
		public ClusterLevel MakeClusters( ReadOnlySpan<uint> indices, int vertexBase, LodConfig config, MeshletConfig meshlets )
		{
			var (positions, normals, offset) = (Positions, Normals, Offset);
			var readers = Sets.Select( set => (Func<int, System.Numerics.Vector2>)(v => set[v - offset]) ).ToArray();
			var colorReaders = Colors.Select( set => (Func<int, System.Numerics.Vector4>)(v => set[v - offset]) ).ToArray();
			return LodBuilder.BuildClusters( indices, v => positions[v - offset], vertexBase, config, meshlets, readers, normals is null ? null : v => normals[v - offset], colorReaders, scratch );
		}

		public void Dispose()
		{
			if ( Positions is not null ) scratch.Return( Positions );
			if ( Normals is not null ) scratch.Return( Normals );
			foreach ( var set in Sets ?? [] ) scratch.Return( set );
			foreach ( var set in Colors ?? [] ) scratch.Return( set );
		}
	}

	/// <summary>Build a LOD cut for the BorealisLab meshlet cooker. An empty result means the range did not simplify.</summary>
	public static Borealis.Source2.Models.LevelCut Cut( LodConfig config ) => ( indices, vertices, position, vertexBase ) =>
	{
		uint min = uint.MaxValue, max = 0;
		foreach ( var index in indices )
		{
			min = Math.Min( min, index );
			max = Math.Max( max, index );
		}

		using var attributes = new Attributes( vertices, position, vertexBase, min, indices.Length == 0 ? 0 : (int)(max - min + 1), ScratchPools.Shared );
		return attributes.Make( indices, vertexBase, config ) is { } chain ? (chain.Levels, chain.Errors) : ([], []);
	};

	/// <summary>The config's identity as cooked levels carry it.</summary>
	public static CookedLodConfig Cooked( LodConfig config ) => new( config.MaxLevels, config.Ratio, config.KeepRatio, config.MinTriangles, config.MinRangeTriangles, config.NormalWeight, config.ColorWeight );

	/// <summary>A range's cooked levels (<see cref="CookedMeshlets.FindLevels"/>), when they were made with this store's config; null to make them.</summary>
	CookedLevels Cooked( Source s, int count )
	{
		// Cooked levels are never permissive
		if ( !UseCooked || Config.Permissive || s.Indices.Meshlets is not { } cooked ) return null;
		var levels = cooked.Lods == Cooked( Config ) ? cooked.FindLevels( s.IndexBase, count, s.Vertices, s.VertexBase ) : null;
		if ( levels is null ) Interlocked.Increment( ref CookedMisses );
		return levels;
	}

	void BuildOn( Entry entry )
	{
		try
		{
			using var zone = Zones.LodBuild.Start();
			var started = Stopwatch.GetTimestamp();
			var s = entry.Source;
			var count = (int)entry.Range.IndexCount;
			LodChain chain;

			// Cooked into the model with this config: its levels taken as they are, each with its meshlets, nothing read
			if ( Cooked( s, count ) is { } cooked )
			{
				if ( cooked.Errors.Count == 0 ) chain = null;
				else
				{
					var levels = new uint[cooked.Buffers.Count][];
					for ( int k = 0; k < levels.Length; k++ ) levels[k] = MemoryMarshal.Cast<byte, uint>( cooked.Buffers[k].Data ).ToArray();
					chain = new LodChain { Levels = levels, Errors = [.. cooked.Errors] };
					entry.LevelBuffers = [.. cooked.Buffers];
					entry.Cooked = true;
				}

				Interlocked.Increment( ref CookedHits );
			}
			else
			{
				// The range's indices and its vertices' attributes (Attributes), in pooled scratch: with the config, the cache's key
				var indexArray = Scratch.Rent<uint>( count );
				try
				{
					var indices = indexArray.AsSpan( 0, count );
					var reader = s.Indices.GetReader();
					uint min = uint.MaxValue, max = 0;
					for ( int k = 0; k < count; k++ )
					{
						var index = reader[s.IndexBase + k];
						indices[k] = index;
						min = Math.Min( min, index );
						max = Math.Max( max, index );
					}

					using var attributes = new Attributes( s.Vertices, s.Position, s.VertexBase, min, count == 0 ? 0 : (int)(max - min + 1), Scratch );
					FieldsSeen.AddOrUpdate( LayoutName( s.Vertices.Fields ), 1, static ( _, n ) => n + 1 );
					var key = CacheFolder is null ? null : Key( indices, attributes.Positions.AsSpan( 0, attributes.VertexCount ), attributes.Sets, attributes.Normals, attributes.Colors, attributes.VertexCount );
					var empty = false;
					var cached = key is null ? null : ReadCached( key, out empty );
					if ( cached is not null || empty )
					{
						chain = cached;
						Interlocked.Increment( ref CacheHits );
					}
					else
					{
						// Discrete levels, and a cluster level beside them where the range can have one and meshlets are culled
						chain = attributes.Make( indices, s.VertexBase, Config );
						if ( chain is not null && Config.Clusters && Meshlets is { } store && attributes.MakeClusters( indices, s.VertexBase, Config, store.Config ) is { } clusters )
							chain = LodChain.With( chain, clusters );
						if ( key is not null ) WriteCached( key, chain );
					}
				}
				finally
				{
					Scratch.Return( indexArray );
				}
			}

			Interlocked.Add( ref BuildTicks, Stopwatch.GetTimestamp() - started );
			entry.Chain = chain;

			// Staged only for a range a colour pass draws, which uploads soon; others wait without holding upload memory
			if ( StageOnWorkers && chain is { Levels.Length: > 0 } && Volatile.Read( ref entry.Color ) ) Stage( entry );
		}
		catch ( Exception e )
		{
			Console.Error.WriteLine( $"LODs: building a range failed: {e.Message}" );
			entry.Chain = null;
		}
		finally
		{
			Finish( entry );
		}
	}

	/// <summary>The builds' shutdown lifetime, for tests.</summary>
	internal WorkerLifetime Workers => lifetime;

	/// <summary>Hand the chain to the frame thread or free its staging while the worker still holds the device lease.</summary>
	void Finish( Entry entry )
	{
		lock ( gate )
		{
			if ( !drained )
			{
				built.Enqueue( entry );
				return;
			}
		}

		if ( entry.Staging.IsValid ) Interlocked.Increment( ref StagingFreedLate );
		FreeStaging( entry );
	}

	/// <summary>Staging buffers builds that ended after <see cref="Dispose"/> freed themselves, for tests.</summary>
	internal int StagingFreedLate;

	/// <summary>Attach the range's levels to a draw when published. Draws for the levels themselves have no LOD record.</summary>
	public void RegisterDraw( uint draw, in Range range )
	{
		Entry entry;
		lock ( gate )
		{
			if ( levelRanges.Contains( range ) ) return;
			if ( !entries.TryGetValue( range, out entry ) )
			{
				if ( !waitingDraws.TryGetValue( range, out var waiting ) ) waitingDraws[range] = waiting = new();
				waiting.Add( draw );
				return;
			}

			if ( entry.State == Phase.None ) return;
			entry.Draws.Add( draw );
			if ( entry.State != Phase.Published ) return;
		}

		records.Enqueue( (draw, MakeRecord( draw, entry )) );
	}

	/// <summary>Stop generating LOD records for retired draws, without changing records for in-flight frames.</summary>
	/// <summary>Tests: keep the draw record of every level made into a LOD record (<see cref="LevelDrawsForTest"/>).</summary>
	internal bool RecordLevelDrawsForTest;

	/// <summary>Tests: the levels' draw records, and whether their levels were cooked.</summary>
	internal readonly List<(uint Draw, bool Cooked)> LevelDrawsForTest = new();

	internal void ForgetDraws( HashSet<uint> draws )
	{
		lock ( gate )
		{
			Predicate<uint> retired = draws.Contains;
			foreach ( var entry in entries.Values ) entry.Draws.RemoveAll( retired );
			foreach ( var waiting in waitingDraws.Values ) waiting.RemoveAll( retired );
		}
	}

	/// <summary>Clear retired draw slots in this frame's upload, before recording can read them under their new draw.</summary>
	internal void ClearDraws( List<uint> draws ) => drawClears.Add( draws );

	/// <summary>A draw record's LOD record: a draw record per level, with the base's geometry, materials and flags.</summary>
	uint[] MakeRecord( uint draw, Entry entry )
	{
		var (geometry, vertex, pixel, flags, baseVertex) = tables.DrawFields( draw );
		var record = new uint[RecordBytes / 4];
		ref var lod = ref MemoryMarshal.AsRef<LodRecord>( MemoryMarshal.AsBytes( record.AsSpan() ) );
		var placed = entry.Placed;
		lod.Levels = (uint)placed.Length;
		var errors = lod.Errors;
		var levels = lod.Level;
		for ( int k = 0; k < placed.Length; k++ )
		{
			errors[k] = entry.Chain.Errors[k];
			levels[k] = new LodLevel { FirstIndex = placed[k].First, IndexCount = placed[k].Count, Draw = tables.Draw( geometry, vertex, pixel, flags, placed[k].First, placed[k].Count, baseVertex, entry.Range.PageSlot ) };
			if ( RecordLevelDrawsForTest ) lock ( LevelDrawsForTest ) LevelDrawsForTest.Add( (levels[k].Draw, entry.Cooked) );
		}

		// The cluster level's draw, flagged for the meshlet culls to cut
		var clusters = entry.ClusterPlaced;
		if ( clusters.Count > 0 ) lod.ClusterDraw = tables.Draw( geometry, vertex, pixel, flags | ClusterLevelFlag, clusters.First, clusters.Count, baseVertex, entry.Range.PageSlot ) + 1;

		return record;
	}

	/// <summary>
	/// Budget for whole LOD chains and publish the levels that fit in each index page before the frame's draws.
	/// </summary>
	public void BeginFrame( UploadBudget uploads = null )
	{
		frame++;
		ReadCounters();
		for ( int i = retired.Count - 1; i >= 0; i-- )
		{
			if ( frame - retired[i].Frame < (long)GpuDrivenTables.RetiredFrames ) continue;
			gpu.Destroy( retired[i].Buffer );
			retired.RemoveAt( i );
		}

		List<Entry> publish = null;
		long budget = 0;
		var most = uploads?.Room( UploadUse.Lods ) ?? UploadBudget;
		lock ( gate )
		{
			while ( built.TryDequeue( out var entry ) )
			{
				Built++;
				if ( entry.Chain is null )
				{
					Simplest++;
					entry.State = Phase.None;
					entry.Source = null;
					publishVersion++;
					continue;
				}

				entry.State = Phase.Built;
				ready.Add( entry );
			}

			// Keep chains indivisible. An oversized chain can use an otherwise empty frame.
			int kept = 0, scanned = 0;
			for ( ; scanned < ready.Count && budget < most; scanned++ )
			{
				var entry = ready[scanned];
				if ( !entry.Color )
				{
					if ( kept != scanned ) ready[kept] = entry;
					kept++;
					continue;
				}

				long chain = 0;
				foreach ( var level in entry.Chain.Levels ) chain += level.Length * 4L;
				if ( uploads is not null ? !uploads.Admits( UploadUse.Lods, budget, chain ) : budget > 0 && budget + chain > most ) break;
				(publish ??= new()).Add( entry );
				budget += chain;
			}

			if ( scanned > kept ) ready.RemoveRange( kept, scanned - kept );
		}

		uploads?.Charge( UploadUse.Lods, budget );
		int[] clears;
		lock ( sliceOwners )
		{
			clears = sliceClears.ToArray();
			sliceClears.Clear();
		}

		var shrinkTo = ShrinkTo();
		if ( publish is null && records.IsEmpty && cleared && !CountChanges && clears.Length == 0 && shrinkTo == 0 && drawClears.Count == 0 ) return;

		using var zone = Zones.LodUpload.Start();
		var list = gpu.BeginCommandList( QueueType.Graphics, "LOD uploads" );
		list.Barrier( PipelineStage.AllCommands, MemoryAccess.IndexRead | MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite | MemoryAccess.TransferRead );
		if ( !cleared )
		{
			list.FillBuffer( table, 0 );
			list.FillBuffer( state, 0 );
			list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite | MemoryAccess.TransferRead );
			cleared = true;
		}

		if ( CountChanges ) CopyCounters( list );
		if ( shrinkTo > 0 ) ShrinkTable( list, shrinkTo );

		// Clear each slice once. A slice reassigned before this upload can appear twice, causing a write-after-write hazard.
		Array.Sort( clears );
		for ( int i = 0; i < clears.Length; i++ )
		{
			if ( i > 0 && clears[i] == clears[i - 1] ) continue;
			list.FillBuffer( state, 0, StateHeaderBytes + (long)clears[i] * StateSliceBytes, StateSliceBytes );
		}
		lock ( sliceOwners )
		{
			foreach ( var slice in clears ) sliceReady[slice] = true;
		}

		// Each chain's levels in its range's page, as many as there's room for, coarsest last
		List<(Range Range, Source Source)> meshletRequests = null;
		foreach ( var entry in publish ?? [] )
		{
			var s = entry.Source;
			var placed = new List<(uint, uint)>();
			for ( int k = 0; k < entry.Chain.Levels.Length; k++ )
			{
				var level = entry.Chain.Levels[k];
				var size = s.Format == IndexFormat.UInt32 ? 4 : 2;
				if ( !tables.TryAddLevelIndices( entry.Range.PageSlot, s.Format, level.Length * size, out var page, out var first ) )
				{
					Interlocked.Add( ref NoRoom, entry.Chain.Levels.Length - k );
					break;
				}

				if ( entry.Staging.IsValid ) list.CopyBuffer( entry.Staging, entry.LevelsAt[k], page, first * (long)size, level.Length * (long)size );
				else if ( s.Format == IndexFormat.UInt32 ) list.UpdateBuffer<uint>( page, level, first * 4L );
				else
				{
					var narrow = new ushort[level.Length];
					for ( int i = 0; i < narrow.Length; i++ ) narrow[i] = (ushort)level[i];
					list.UpdateBuffer<ushort>( page, narrow, first * 2L );
				}

				// A cluster level's draws cover its full-detail clusters only (ClusterLevel.SourceIndices); its meshlets reach the rest
				var clusters = k == entry.Chain.Discrete ? entry.Chain.Clusters : null;
				var drawn = clusters is not null ? (uint)clusters.SourceIndices : (uint)level.Length;
				if ( clusters is not null ) entry.ClusterPlaced = (first, drawn);
				else placed.Add( (first, drawn) );
				// The level's indices over the same vertices: the range's key but for where its indices are
				var levelRange = entry.Range with { FirstIndex = first, IndexCount = drawn };
				// Cooked levels' meshlet requests take their own buffers; built or cached ones read the level as it is
				var levelIndices = entry.LevelBuffers?[k] ?? MeshIndexBuffer.Wide( level );
				(meshletRequests ??= new()).Add( (levelRange, s with { Indices = levelIndices, IndexBase = 0, Prebuilt = clusters?.Set() }) );
				LevelTriangles += level.Length / 3;
			}

			// Freed once the GPU has run the copies
			FreeStaging( entry );
			entry.LevelBuffers = null;

			uint[] draws;
			lock ( gate )
			{
				entry.Placed = placed.ToArray();
				foreach ( var (first, count) in entry.Placed ) levelRanges.Add( entry.Range with { FirstIndex = first, IndexCount = count } );
				if ( entry.ClusterPlaced.Count > 0 ) levelRanges.Add( entry.Range with { FirstIndex = entry.ClusterPlaced.First, IndexCount = entry.ClusterPlaced.Count } );
				entry.State = entry.Placed.Length > 0 ? Phase.Published : Phase.None;
				draws = entry.State == Phase.Published ? entry.Draws.ToArray() : [];

				entry.Source = null;
				entry.Chain = new LodChain { Levels = [], Errors = entry.Chain.Errors[..entry.Chain.Discrete] };
				if ( entry.State == Phase.Published )
				{
					Published++;
					Levels += entry.Placed.Length;
					BaseTriangles += entry.Range.IndexCount / 3;
				}
				else Dropped++;
				publishVersion++;
			}

			// Outside the lock: making the levels' draw records registers them here
			foreach ( var draw in draws ) records.Enqueue( (draw, MakeRecord( draw, entry )) );
		}

		// Slots going back for reuse first: a record this upload writes may be for one's new draw record
		if ( drawClears.Count > 0 ) ClearRetiredDraws( list );

		// The LOD records, in a table grown to the highest draw record they're for
		if ( !records.IsEmpty )
		{
			var pending = new List<(uint Draw, uint[] Record)>();
			uint highest = 0;
			while ( records.TryDequeue( out var r ) )
			{
				// A cleared record past a table that shrank: its draw record went, and the table reads none there
				if ( r.Record == noLevels && r.Draw >= tableRecords ) continue;
				pending.Add( r );
				highest = Math.Max( highest, r.Draw );
			}

			if ( highest >= tableRecords ) GrowTable( list, highest + 1 );
			foreach ( var (draw, record) in pending ) list.UpdateBuffer<uint>( table, record, draw * (long)RecordBytes );
		}

		list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.IndexRead | MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
		gpu.Submit( list );

		// The levels' meshlets, built from their own indices once they're in their pages
		var store = Meshlets;
		if ( store is not null && meshletRequests is not null )
		{
			foreach ( var (range, source) in meshletRequests ) store.Request( range, source );
		}
	}

	// Set as ranges are forgotten, when the table may cover more draw records with levels than are left
	bool mayShrink;

	/// <summary>
	/// Return the smaller record capacity after ranges are forgotten, or zero to keep the table. Culling treats draw
	/// indices past the table end as having no levels.
	/// </summary>
	long ShrinkTo()
	{
		if ( !mayShrink ) return 0;
		mayShrink = false;
		long highest = 0;
		lock ( gate )
		{
			foreach ( var entry in entries.Values )
			{
				if ( entry.State != Phase.Published ) continue;
				foreach ( var draw in entry.Draws ) highest = Math.Max( highest, draw + 1L );
			}
		}

		var needed = Math.Max( 1L << 12, (long)System.Numerics.BitOperations.RoundUpToPowerOf2( (ulong)Math.Max( highest, 1 ) ) );
		return tableRecords >= needed * 4 ? needed : 0;
	}

	BufferHandle CreateTableBuffer( long records )
	{
		return gpu.CreateBuffer( new BufferInfo { Size = records * RecordBytes, Usage = BufferUsage.Storage | BufferUsage.CopyDestination | BufferUsage.CopySource, Memory = MemoryLocation.Device, Name = "Borealis LOD table" } );
	}

	/// <summary>
	/// Copy all live records into the smaller table. Publish the count before the slot so readers can use that count with
	/// either table.
	/// </summary>
	void ShrinkTable( CommandList list, long size )
	{
		var buffer = CreateTableBuffer( size );
		list.CopyBuffer( table, 0, buffer, 0, size * RecordBytes );
		list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite | MemoryAccess.TransferRead );
		retired.Add( (table, frame) );
		table = buffer;
		Volatile.Write( ref tableRecords, size );
		Volatile.Write( ref tableSlot, gpu.BindlessIndex( buffer ) );
		TableShrinks++;
	}

	/// <summary>Times the LOD table shrank (<see cref="ShrinkTo"/>), for tests and reports.</summary>
	public int TableShrinks { get; private set; }

	void ClearRetiredDraws( CommandList list )
	{
		// After this upload's earlier writes to the table (its ranges' cleared records)
		list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite );
		foreach ( var draws in drawClears )
		{
			draws.Sort();
			for ( int i = 0; i < draws.Count && draws[i] < tableRecords; )
			{
				var first = draws[i++];
				var end = first + 1;
				while ( i < draws.Count && draws[i] == end && end < tableRecords )
				{
					i++;
					end++;
				}

				list.FillBuffer( table, 0, first * (long)RecordBytes, (end - first) * (long)RecordBytes );
			}
		}

		drawClears.Clear();

		// Before the table grows (a copy of it) or this upload's records are written over the slots
		list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite | MemoryAccess.TransferRead );
	}

	/// <summary>A table covering at least <paramref name="needed"/> draw records: the old one copied in, the rest zero.</summary>
	void GrowTable( CommandList list, long needed )
	{
		var size = Math.Max( tableRecords * 2, 1 << 12 );
		while ( size < needed ) size *= 2;
		var buffer = CreateTableBuffer( size );
		if ( table.IsValid && list is not null )
		{
			list.CopyBuffer( table, 0, buffer, 0, tableRecords * RecordBytes );
			list.FillBuffer( buffer, 0, tableRecords * RecordBytes, (size - tableRecords) * RecordBytes );
			list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite | MemoryAccess.TransferRead );
			retired.Add( (table, frame) );
		}

		table = buffer;
		Volatile.Write( ref tableSlot, gpu.BindlessIndex( buffer ) );
		Volatile.Write( ref tableRecords, size );
	}

	/// <summary>Copy the culls' counters of level changes back each frame, for <see cref="Changes"/>.</summary>
	public bool CountChanges { get; set; }

	/// <summary>Delayed GPU counts of level changes, direction reversals, and moves to coarser or finer levels.</summary>
	public (long Changes, long Reversals, long Coarser, long Finer) Changes { get; private set; }

	void CopyCounters( CommandList list )
	{
		var slot = (int)(frame % CounterRing);
		if ( !counterRing[slot].IsValid ) counterRing[slot] = gpu.CreateBuffer( new BufferInfo { Size = 16, Usage = BufferUsage.CopyDestination, Memory = MemoryLocation.Readback, Name = "Borealis LOD counters" } );
		list.CopyBuffer( state, 0, counterRing[slot], 0, 16 );
	}

	void ReadCounters()
	{
		if ( !CountChanges ) return;

		// The copy made CounterRing frames ago, which the device has finished with
		var slot = (int)(frame % CounterRing);
		if ( !counterRing[slot].IsValid ) return;
		var words = MemoryMarshal.Cast<byte, uint>( gpu.Map( counterRing[slot] )[..16] );
		Changes = (words[0], words[1], words[2], words[3]);
	}

	//
	// The disk cache
	//

	/// <summary>A vertex's texture coordinate pair.</summary>
	static System.Numerics.Vector2 Coordinate( MeshVertexBuffer.Reader vertices, Borealis.Source2.Models.VertexField field, int vertex )
	{
		var uv = vertices.Read( field, vertex );
		return new System.Numerics.Vector2( uv.X, uv.Y );
	}

	/// <summary>A vertex's normal: floats, or a compressed tangent frame's octahedral normal (<c>_DecompressNormal</c>).</summary>
	static V3 Normal( MeshVertexBuffer.Reader vertices, Borealis.Source2.Models.VertexField field, int vertex )
	{
		if ( field.Format != ColorFormat.R10G10B10A2_UNORM )
		{
			var n = vertices.Read( field, vertex );
			return new V3( n.X, n.Y, n.Z );
		}

		var packed = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian( vertices.Field( field, vertex ) );
		var x = (packed & 1023) / 1023f * 2 - 1;
		var y = ((packed >> 10) & 1023) / 1023f * 2 - 1;
		var normal = new V3( x, y, 1 - MathF.Abs( x ) - MathF.Abs( y ) );
		var t = Math.Clamp( -normal.Z, 0, 1 );
		normal.X += normal.X >= 0 ? -t : t;
		normal.Y += normal.Y >= 0 ? -t : t;
		return normal.LengthSquared() > 0 ? V3.Normalize( normal ) : V3.UnitZ;
	}

	// Each set holds vertexCount values at its start (pooled arrays are longer)
	string Key( ReadOnlySpan<uint> indices, ReadOnlySpan<V3> positions, List<System.Numerics.Vector2[]> sets, V3[] normals, List<System.Numerics.Vector4[]> colors, int vertexCount )
	{
		using var hash = System.Security.Cryptography.IncrementalHash.CreateHash( System.Security.Cryptography.HashAlgorithmName.SHA256 );
		Span<int> head = [(int)CacheVersion, Config.MaxLevels, BitConverter.SingleToInt32Bits( Config.Ratio ), BitConverter.SingleToInt32Bits( Config.KeepRatio ), Config.MinTriangles, Config.MinRangeTriangles, BitConverter.SingleToInt32Bits( Config.NormalWeight ), BitConverter.SingleToInt32Bits( Config.ColorWeight ), Config.Permissive ? 1 : 0, Config.Clusters ? Meshlets?.Config.MaxVertices ?? 0 : -1, Config.Clusters ? Meshlets?.Config.MaxTriangles ?? 0 : -1, indices.Length, positions.Length];
		hash.AppendData( MemoryMarshal.AsBytes( head ) );
		hash.AppendData( MemoryMarshal.AsBytes( indices ) );
		hash.AppendData( MemoryMarshal.AsBytes( positions ) );
		foreach ( var set in sets ) hash.AppendData( MemoryMarshal.AsBytes( set.AsSpan( 0, vertexCount ) ) );
		if ( normals is not null ) hash.AppendData( MemoryMarshal.AsBytes( normals.AsSpan( 0, vertexCount ) ) );
		foreach ( var set in colors ) hash.AppendData( MemoryMarshal.AsBytes( set.AsSpan( 0, vertexCount ) ) );
		return Convert.ToHexString( hash.GetHashAndReset() );
	}

	/// <summary>Level count bit of a cached chain whose last level is a cluster level.</summary>
	const uint ClusterCacheFlag = 1u << 31;

	/// <summary>A cached chain; null with <paramref name="empty"/> set for a range cached as having none.</summary>
	LodChain ReadCached( string key, out bool empty )
	{
		empty = false;
		try
		{
			var path = PooledFile.CachePath( CacheFolder, key );
			if ( !System.IO.File.Exists( path ) ) return null;
			// Read into pooled scratch: only the chain's own arrays are new
			var buffer = PooledFile.Read( path, out var length, Scratch );
			try
			{
				var bytes = buffer.AsSpan( 0, length );
				if ( bytes.Length < 12 ) return null;
				var head = MemoryMarshal.Cast<byte, uint>( bytes.Slice( 0, 12 ) );
				// A chain with a cluster level (ClusterCacheFlag): its last, with its records after the levels' indices
				var clustered = (head[2] & ClusterCacheFlag) != 0;
				if ( head[0] != CacheMagic || head[1] != CacheVersion || (head[2] & ~ClusterCacheFlag) > MaxLevels + (clustered ? 1u : 0u) || clustered && (head[2] & ~ClusterCacheFlag) < 2 ) return null;
				var levels = (int)(head[2] & ~ClusterCacheFlag);
				if ( levels == 0 )
				{
					empty = bytes.Length == 12;
					return null;
				}

				var table = 12 + levels * 8;
				if ( bytes.Length < table ) return null;
				var counts = MemoryMarshal.Cast<byte, uint>( bytes.Slice( 12, levels * 4 ) );
				var errors = MemoryMarshal.Cast<byte, float>( bytes.Slice( 12 + levels * 4, levels * 4 ) ).ToArray();
				long total = 0;
				foreach ( var count in counts ) total += count;
				var tail = table + total * 4;
				if ( clustered ? bytes.Length < tail + 24 : bytes.Length != tail ) return null;

				var chain = new uint[levels][];
				var at = table;
				for ( int k = 0; k < levels; k++ )
				{
					chain[k] = MemoryMarshal.Cast<byte, uint>( bytes.Slice( at, (int)counts[k] * 4 ) ).ToArray();
					at += (int)counts[k] * 4;
				}

				if ( !clustered ) return new LodChain { Levels = chain, Errors = errors };
				var info = MemoryMarshal.Cast<byte, uint>( bytes.Slice( at, 24 ) );
				var (sourceTriangles, dagLevels, clusterCount, lodCount) = (info[0] | (long)info[1] << 32, (int)info[2], (int)info[3], (int)info[4]);
				if ( lodCount < clusterCount || bytes.Length != tail + 24 + clusterCount * (long)MeshletRecord.Size + lodCount * (long)MeshletLodRecord.Size || sourceTriangles * 3 > chain[^1].Length ) return null;
				at += 24;
				var records = MemoryMarshal.Cast<byte, MeshletRecord>( bytes.Slice( at, clusterCount * MeshletRecord.Size ) ).ToArray();
				var lod = MemoryMarshal.Cast<byte, MeshletLodRecord>( bytes.Slice( at + clusterCount * MeshletRecord.Size, lodCount * MeshletLodRecord.Size ) ).ToArray();
				var discrete = new LodChain { Levels = chain[..^1], Errors = errors[..^1] };
				return LodChain.With( discrete, new ClusterLevel { Indices = chain[^1], Records = records, Lod = lod, Levels = dagLevels, SourceTriangles = sourceTriangles } );
			}
			finally
			{
				PooledFile.Return( buffer, Scratch );
			}
		}
		catch ( System.IO.IOException )
		{
			return null;
		}
	}

	void WriteCached( string key, LodChain chain )
	{
		try
		{
			var path = PooledFile.CachePath( CacheFolder, key );
			System.IO.Directory.CreateDirectory( System.IO.Path.GetDirectoryName( path ) );
			var temp = path + "." + Environment.CurrentManagedThreadId + ".tmp";
			using ( var file = System.IO.File.Create( temp ) )
			{
				var levels = chain?.Levels.Length ?? 0;
				var clusters = chain?.Clusters;
				Span<uint> head = [CacheMagic, CacheVersion, (uint)levels | (clusters is not null ? ClusterCacheFlag : 0)];
				file.Write( MemoryMarshal.AsBytes( head ) );
				for ( int k = 0; k < levels; k++ ) file.Write( BitConverter.GetBytes( (uint)chain.Levels[k].Length ) );
				for ( int k = 0; k < levels; k++ ) file.Write( BitConverter.GetBytes( chain.Errors[k] ) );
				for ( int k = 0; k < levels; k++ ) file.Write( MemoryMarshal.AsBytes( chain.Levels[k].AsSpan() ) );
				if ( clusters is not null )
				{
					Span<uint> info = [(uint)clusters.SourceTriangles, (uint)(clusters.SourceTriangles >> 32), (uint)clusters.Levels, (uint)clusters.Records.Length, (uint)clusters.Lod.Length, 0];
					file.Write( MemoryMarshal.AsBytes( info ) );
					file.Write( MemoryMarshal.AsBytes( clusters.Records.AsSpan() ) );
					file.Write( MemoryMarshal.AsBytes( clusters.Lod.AsSpan() ) );
				}
			}

			System.IO.File.Move( temp, path, overwrite: true );
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
		{
			// A cache that can't be written builds again next time
		}
	}

	/// <summary>Device memory it holds: the LOD table and the levels views keep.</summary>
	public long Bytes => tableRecords * RecordBytes + StateHeaderBytes + (long)StateSlices * StateSliceBytes;

	public void Dispose()
	{
		// Workers that outlive the shutdown wait release their own staging while they still hold a device lease.
		lifetime.Close();
		lock ( gate )
		{
			drained = true;
			while ( built.TryDequeue( out var entry ) ) ready.Add( entry );
			foreach ( var entry in ready ) FreeStaging( entry );
		}

		if ( table.IsValid ) gpu.Destroy( table );
		foreach ( var (old, _) in retired ) gpu.Destroy( old );
		retired.Clear();
		if ( state.IsValid ) gpu.Destroy( state );
		foreach ( var buffer in counterRing )
		{
			if ( buffer.IsValid ) gpu.Destroy( buffer );
		}
	}
}
