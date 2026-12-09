using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.Runtime.InteropServices;
using GpuContext = Borealis.Gpu.GpuContext;

namespace Sandbox;

/// <summary>
/// Queues eligible game model draws in a borrowed frame command list. Draws the remaining batches through the graphics
/// context.
/// </summary>
internal sealed partial class BorealisVulkanRenderBackend
{
	/// <summary>The frame context, attachments and layer state a queued game draw must match.</summary>
	internal readonly record struct GameDrawSink( BackendContext Context, Borealis.StageTarget Target, StringToken Mode, bool DepthOnly, int DepthBias, float SlopeScaledDepthBias );

	internal GameDrawSink? GameDraws { get; set; }

	/// <summary>
	/// Use GPU-driven rendering for eligible game draws by default.
	/// </summary>
	internal static bool GameDrawsGpuDriven = true;

	/// <summary>Game draws drawn GPU-driven, left CPU-driven by the device, and the calls they went in, since these were zeroed (tests, diagnostics).</summary>
	internal int GameDrawsQueued, GameDrawsLeft, GameDrawFlushes;

	/// <summary>Tests: the device leaves every queued batch, so each draws its CPU-driven way after the call.</summary>
	internal static bool LeaveGameDrawsForTest;

	// A block modified after setup has game attributes the GPU-driven path cannot see.
	int blockSetupVersion = int.MinValue;

	/// <summary>Records the block attribute version before game code can change it.</summary>
	internal void MarkBlockSetup()
	{
		blockSetupVersion = blockAttributes?.Managed?.Version ?? int.MinValue;
		if ( queuedCount > 0 ) return;
		TrimBlockSets();
		blockValueSetsUsed = frozenBlocksUsed = 0;
	}

	// The most of each pool a block used over the frames since the last trim; past that, sets go every 120 frames, and with
	// what they hold (a map's textures and buffers) when the frame state goes (ReleaseGameDrawSets)
	int blockValueSetsPeak, frozenBlocksPeak;
	ulong blockSetsTrimmed;

	void TrimBlockSets()
	{
		blockValueSetsPeak = Math.Max( blockValueSetsPeak, blockValueSetsUsed );
		frozenBlocksPeak = Math.Max( frozenBlocksPeak, frozenBlocksUsed );
		var frame = gpu.FrameNumber;
		if ( frame < blockSetsTrimmed + 120 ) return;
		blockSetsTrimmed = frame;
		if ( blockValueSets.Count > blockValueSetsPeak ) blockValueSets.RemoveRange( blockValueSetsPeak, blockValueSets.Count - blockValueSetsPeak );
		if ( frozenBlocks.Count > frozenBlocksPeak ) frozenBlocks.RemoveRange( frozenBlocksPeak, frozenBlocks.Count - frozenBlocksPeak );
		blockValueSetsPeak = frozenBlocksPeak = 0;
	}

	/// <summary>The block-value and frozen-block sets kept (tests).</summary>
	internal int BlockSetsKept => blockValueSets.Count + frozenBlocks.Count;

	// The block as it was before game code first set it again after queuing a draw that read values set on it, one copy each
	// time: what such a draw's CPU-driven way lowers under its own when the device leaves it, not the block's later values
	readonly List<RenderAttributes> frozenBlocks = new();
	int frozenBlocksUsed, unfrozenFrom = -1;
	ManagedRenderAttributes freezing;
	Action freezeBlock;

	void FreezeBlock()
	{
		var block = freezing;
		freezing = null;
		if ( block is null || unfrozenFrom < 0 ) return;
		if ( frozenBlocksUsed == frozenBlocks.Count ) frozenBlocks.Add( RenderAttributes.CreateManaged() );
		var frozen = frozenBlocks[frozenBlocksUsed++];
		keptValues.Clear();
		keptCombos.Clear();
		frozen.Managed.SetFrom( block, int.MinValue, keptValues, keptCombos );
		frozen.Managed.RemoveAllBut( keptValues, keptCombos );
		for ( int i = unfrozenFrom; i < queuedCount; i++ )
		{
			if ( queuedCpuDriven[i].ReadsBlock && queuedCpuDriven[i].Block is null ) queuedCpuDriven[i] = queuedCpuDriven[i] with { Block = frozen };
		}

		unfrozenFrom = -1;
	}

	// What game code set on the block, copied for each queued draw that reads it (with the draw's own values over it), the
	// n-th such draw of a block into the n-th set: a block drawn the same way each frame refills its sets with the same names,
	// so their conversions are kept and written in place, and setting the block again for the next draw (a terrain's next tier)
	// changes no set a queued draw reads
	readonly List<RenderAttributes> blockValueSets = new();
	readonly HashSet<uint> keptValues = new(), keptCombos = new();
	int blockValueSetsUsed;

	RenderAttributes BlockValues( ManagedRenderAttributes block, ManagedRenderAttributes own )
	{
		if ( blockValueSetsUsed == blockValueSets.Count ) blockValueSets.Add( RenderAttributes.CreateManaged() );
		var set = blockValueSets[blockValueSetsUsed++];
		var values = set.Managed;
		keptValues.Clear();
		keptCombos.Clear();
		values.SetFrom( block, blockSetupVersion, keptValues, keptCombos );
		if ( own is not null ) values.SetFrom( own, int.MinValue, keptValues, keptCombos );
		values.RemoveAllBut( keptValues, keptCombos );
		return set;
	}

	/// <summary>An engine set's attributes as the scene converts an object's (set by Sandbox.Rendering); null where it can't.</summary>
	internal static Func<BorealisVulkanRenderBackend, RenderAttributes, Borealis.ShaderParameters> ObjectParametersOf { get; set; }

	// Build fallback instance IDs at flush time because growing the ID buffer can replace its backing. A count of instances
	// keeps its object's slot (CountSlot); one that read values set on the block keeps the block as it was (Block, once frozen)
	readonly record struct QueuedCpuDriven( ModelGeometry Geometry, ModelDraw Draw, RenderAttributes Attributes, int Instances, BufferHandle Transforms, int FirstSlot, int CountSlot = -1, bool ReadsBlock = false, RenderAttributes Block = null );

	GpuContext.GpuDrivenBatch[] queuedBatches = new GpuContext.GpuDrivenBatch[16];
	QueuedCpuDriven[] queuedCpuDriven = new QueuedCpuDriven[16];
	bool[] queuedDrawn = new bool[16];
	int queuedCount;
	GameDrawSink queuedSink;
	bool flushingGameDraws;

	// Flush queued draws before game code mutates any attribute set or material they reference.
	readonly List<ManagedRenderAttributes> queuedSets = new();
	readonly List<Material> queuedMaterials = new();

	// The backend whose queue a change to a marked set or material draws first (the main thread's, the one queuing)
	static BorealisVulkanRenderBackend queuing;

	static void FlushQueuing()
	{
		if ( ThreadSafe.IsMainThread ) queuing?.FlushGameDraws();
	}

	// Upload chunks borrowed as buffers, and each own set with a chunk as its g_TransformBuffer, kept while used
	readonly Dictionary<BufferHandle, Borealis.GpuBuffer> borrowedUploads = new();
	readonly Dictionary<(Borealis.ShaderParameters Own, BufferHandle Chunk), (Borealis.ShaderParameters Set, ulong Frame)> transformSets = new();
	ulong transformSetsSwept;

	static readonly StringToken TransformBufferName = new( "g_TransformBuffer" );

	/// <summary>
	/// Queue <paramref name="transforms"/> instances of <paramref name="geometry"/> as GPU-driven batches, when the block has a
	/// sink and everything about the draw can go that way; false, queuing nothing, when it draws CPU-driven. With no transforms,
	/// <paramref name="count"/> instances (<c>Graphics.DrawModelInstanced( model, count )</c>), each instance record holding
	/// its index where a transform slot would be, as its CPU-driven draw's instance ids do.
	/// </summary>
	bool TryQueueGameDraw( ModelGeometry geometry, ReadOnlySpan<Transform> transforms, RenderAttributes attributes, out string cpuDrivenWhy, int count = 0 )
	{
		cpuDrivenWhy = CpuDriven( geometry, transforms, attributes, count );
		if ( cpuDrivenWhy is not null ) CollectionsMarshal.GetValueRefOrAddDefault( GameDrawsCpuDriven, cpuDrivenWhy, out _ )++;
		return cpuDrivenWhy is null;
	}

	/// <summary>Game model draws drawn CPU-driven since this was cleared, by why (tests, diagnostics).</summary>
	internal readonly Dictionary<string, int> GameDrawsCpuDriven = new();

	// Queue the draw, or say why it draws CPU-driven
	string CpuDriven( ModelGeometry geometry, ReadOnlySpan<Transform> transforms, RenderAttributes attributes, int count )
	{
		if ( geometry.Mesh is null ) return "game draw: a model made in code (read back)";
		if ( !GameDrawsGpuDriven ) return "game draw: CPU-driven by choice";
		if ( GameDraws is not { } sink || list is null || flushingGameDraws ) return "game draw: a model outside a custom object's block";
		if ( !sink.Context.GpuDriven ) return "game draw: the frame doesn't draw GPU-driven";
		if ( GameDrawStateMismatch( sink ) is { } mismatch ) return mismatch;

		// What game code set on the block over the frame's own, which the draw reads under its own and the device's wouldn't:
		// taken as the draw's own, under them
		var block = blockAttributes?.Managed;
		var blockValues = block is not null && block.Version != blockSetupVersion;
		if ( blockValues && block.RemovedAt > blockSetupVersion ) return "game draw: values cleared on the block";

		var own = attributes?.Managed;
		if ( own is null && attributes is not null ) return "game draw: native attributes";
		if ( ReferenceEquals( own, block ) ) own = null;

		// Every draw's material as the scene draws it, else the whole model CPU-driven
		var draws = geometry.Draws;
		var materials = 0;
		foreach ( var draw in draws )
		{
			if ( draw.Material is null ) continue;
			if ( !draw.FromMesh || SceneMaterial?.Invoke( this, draw.Material ) is null ) return "game draw: a material the scene doesn't draw";
			if ( TopologyCpuDriven( draw.Geometry.Topology ) is { } topology ) return topology;
			materials++;
		}

		if ( materials == 0 ) return null;

		// A count of instances is the object's: every instance at the slot the block's instance ids start at
		var objectSlot = 0;
		if ( count > 0 )
		{
			if ( ObjectSlot() is not { } slot ) return "game draw: a count of instances outside an object's block";
			objectSlot = slot;
		}

		if ( queuedCount > 0 && !SameSink( queuedSink, sink ) ) FlushGameDraws();
		var drawnWith = blockValues ? BlockValues( block, own ) : own is null ? null : attributes;
		var ownParameters = drawnWith is null ? null : ObjectParametersOf?.Invoke( this, drawnWith );
		if ( drawnWith is not null && ownParameters is null ) return "game draw: attributes the scene can't convert";

		// A count of instances uploads no transforms: the object's slot of the frame's transform buffer
		var instances = count > 0 ? count : transforms.Length;
		var first = objectSlot;
		BufferHandle chunk = default;
		var set = ownParameters;
		if ( count <= 0 )
		{
			var upload = list.AllocateUpload( transforms.Length * TransformSize, TransformSize );
			var entries = MemoryMarshal.Cast<byte, Rendering.GpuInstanceTransform>( upload.Data );
			for ( int i = 0; i < transforms.Length; i++ ) entries[i] = InstanceTransform( transforms[i] );
			first = (int)(upload.Offset / TransformSize);
			chunk = upload.Buffer;
			set = TransformSet( ownParameters, chunk );
		}

		queuedSink = sink;
		queuing = this;
		ManagedRenderAttributes.WritingQueued ??= FlushQueuing;
		Material.ChangingQueued ??= FlushQueuing;
		MarkQueued( own );
		MarkQueued( blockValues ? drawnWith.Managed : block );
		var cpuDrivenAttributes = blockValues ? drawnWith : attributes;

		// A draw reading values set on the block doesn't draw the queue when the block is set again (the next tier's): the
		// block's first change after it freezes a copy for its CPU-driven way instead
		if ( blockValues )
		{
			if ( unfrozenFrom < 0 ) unfrozenFrom = queuedCount;
			freezing = block;
			block.BeforeWrite = freezeBlock ??= FreezeBlock;
		}

		foreach ( var draw in draws )
		{
			if ( draw.Material is null ) continue;
			if ( !draw.Material.QueuedRead )
			{
				draw.Material.QueuedRead = true;
				queuedMaterials.Add( draw.Material );
			}

			var material = SceneMaterial( this, draw.Material );
			AskWhole( material );
			var strip = sink.DepthOnly && !draw.MeshDraw.Translucent && !draw.MeshDraw.AlphaTest && !Borealis.RenderMesh.IsAlphaTest( material );
			var batch = new GpuContext.GpuDrivenBatch( material, geometry.Mesh, draw.MeshDraw, null, strip, -1, instances, first, (long)(draw.Geometry.Count / 3) * instances, null,
				Instances: true, OwnAttributes: set, DirectSlots: true, DrawIds: true, SameSlot: count > 0 );
			Queue( batch, new QueuedCpuDriven( geometry, draw, cpuDrivenAttributes, instances, chunk, first, count > 0 ? objectSlot : -1, blockValues ) );
		}

		return null;
	}

	/// <summary>
	/// The slot of the object whose instance the block's lent ids start at, in the frame's transform buffer: lent with it by
	/// the object's custom draw; null where none is (a draw callback, ids bound since, outside a block).
	/// </summary>
	int? ObjectSlot()
	{
		var (ids, offset) = drawer.InstanceIds;
		if ( lentObjectFrame is not { } frame || !lentIds.IsValid || ids != lentIds ) return null;
		var instance = offset / sizeof( uint );
		return instance < frame.InstanceCount ? frame.InstanceSlot( (int)instance ) : null;
	}

	/// <summary>
	/// Why a draw of <paramref name="topology"/> stays CPU-driven, or null: GPU-driven draws are triangle lists, so lines, points
	/// and strips keep their CPU-driven draw, which draws them as they are.
	/// </summary>
	internal static string TopologyCpuDriven( PrimitiveTopology topology ) => topology == PrimitiveTopology.TriangleList ? null : "game draw: lines, points or strips";

	/// <summary>
	/// Whether what the graphics context has bound is what the frame's context draws into: the sink's target, slice, sRGB
	/// writes, viewport and depth range, no tools pass, overlay stencil or depth bias of its own.
	/// </summary>
	string GameDrawStateMismatch( in GameDrawSink sink )
	{
		var target = sink.Target;
		var color = (target.Color as BackendTexture)?.Handle ?? default;
		var depth = (target.Depth as BackendTexture)?.Handle ?? default;
		if ( context.Target != color || context.Depth != depth || context.DepthSlice != target.DepthSlice ) return "game draw: into a target of its own";
		if ( color.IsValid && context.SrgbWrite != target.SrgbWrite ) return "game draw: sRGB writes of its own";
		var viewport = context.Viewport;
		var rect = target.Viewport;
		if ( viewport.X != rect.Left || viewport.Y != rect.Top || viewport.Z != rect.Width || viewport.W != rect.Height ) return "game draw: a viewport of its own";
		var range = target.MaxZ > target.MinZ ? (target.MinZ, target.MaxZ) : (0f, 1f);
		if ( DepthRange != range ) return "game draw: a depth range of its own";
		if ( drawer.ToolsPass != Borealis.ToolsPass.None ) return "game draw: a tools view";
		if ( drawer.OverlayStencil != Borealis.Gpu.OverlayStencil.None ) return "game draw: overlay stencil";
		if ( DepthBias != (sink.DepthBias, sink.SlopeScaledDepthBias) ) return "game draw: a depth bias of its own";
		return CullInstances && CullView is not null ? "game draw: instances culled (-instance-cull)" : null;
	}

	static bool SameSink( in GameDrawSink a, in GameDrawSink b ) => ReferenceEquals( a.Context, b.Context ) && ReferenceEquals( a.Target.Color, b.Target.Color ) && ReferenceEquals( a.Target.Depth, b.Target.Depth )
		&& a.Target.DepthSlice == b.Target.DepthSlice && a.Mode == b.Mode && a.DepthOnly == b.DepthOnly && a.DepthBias == b.DepthBias && a.SlopeScaledDepthBias == b.SlopeScaledDepthBias;

	void MarkQueued( ManagedRenderAttributes set )
	{
		if ( set is null || set.QueuedRead ) return;
		set.QueuedRead = true;
		queuedSets.Add( set );
	}

	/// <summary>Tests: draws queued and not yet drawn.</summary>
	internal int GameDrawsPending => queuedCount;

	/// <summary>Tests: what the block records, in order: "flush" for the queue's call, "CPU-driven" for a CPU-driven model draw.</summary>
	internal static Action<string> RecordedForTest;

	/// <summary>Tests: a bitmap render keeps the device making models asynchronously (it turns that off to draw what's new).</summary>
	internal static bool KeepAsyncModelsForTest;

	/// <summary>Tests: the block each CPU-driven fallback lowers under, as it draws.</summary>
	internal static Action<RenderAttributes> FallbackBlockForTest;

	void UnmarkQueued()
	{
		if ( freezing is { } block && ReferenceEquals( block.BeforeWrite, freezeBlock ) ) block.BeforeWrite = null;
		freezing = null;
		unfrozenFrom = -1;
		foreach ( var set in queuedSets ) set.QueuedRead = false;
		foreach ( var material in queuedMaterials ) material.QueuedRead = false;
		queuedSets.Clear();
		queuedMaterials.Clear();
		if ( ReferenceEquals( queuing, this ) ) queuing = null;
	}

	// Consecutive rendering scopes reuse attachments. Order their colour and depth writes before the next scope reads or
	// writes them.
	void AttachmentDependency() => list.Barrier( PipelineStage.ColorTargetOutput | PipelineStage.EarlyFragmentTests | PipelineStage.LateFragmentTests, MemoryAccess.ColorTargetWrite | MemoryAccess.DepthTargetWrite,
		PipelineStage.ColorTargetOutput | PipelineStage.EarlyFragmentTests | PipelineStage.LateFragmentTests, MemoryAccess.ColorTargetRead | MemoryAccess.ColorTargetWrite | MemoryAccess.DepthTargetRead | MemoryAccess.DepthTargetWrite );

	void Queue( in GpuContext.GpuDrivenBatch batch, in QueuedCpuDriven cpuDriven )
	{
		if ( queuedCount == queuedBatches.Length )
		{
			Array.Resize( ref queuedBatches, queuedCount * 2 );
			Array.Resize( ref queuedCpuDriven, queuedCount * 2 );
			Array.Resize( ref queuedDrawn, queuedCount * 2 );
		}

		queuedBatches[queuedCount] = batch;
		queuedCpuDriven[queuedCount] = cpuDriven;
		queuedCount++;
		GameDrawsQueued++;
	}

	/// <summary>
	/// <paramref name="own"/> (a draw's converted attributes, or none) with <paramref name="chunk"/>, an upload chunk, as its
	/// <c>g_TransformBuffer</c>: one set per pair, kept while drawn with, so the buckets and records made of it last.
	/// </summary>
	Borealis.ShaderParameters TransformSet( Borealis.ShaderParameters own, BufferHandle chunk )
	{
		var frame = gpu.FrameNumber;
		if ( frame != transformSetsSwept ) SweepTransformSets( frame );

		if ( transformSets.TryGetValue( (own, chunk), out var known ) )
		{
			if ( known.Frame != frame ) transformSets[(own, chunk)] = (known.Set, frame);
			return known.Set;
		}

		if ( !borrowedUploads.TryGetValue( chunk, out var buffer ) )
		{
			var size = gpu.SizeOf( chunk );
			borrowedUploads[chunk] = buffer = services.BorrowBuffer( chunk, (int)Math.Min( size / TransformSize, int.MaxValue ), TransformSize, "Game draw transforms" );
		}

		var set = services.CreateParameters();
		((BackendParameters)set).Parent = own as BackendParameters;
		set.Set( TransformBufferName, buffer );
		transformSets[(own, chunk)] = (set, frame);
		return set;
	}

	readonly List<(Borealis.ShaderParameters, BufferHandle)> staleTransformSets = new();

	// Sets not drawn with for a few frames go, and the chunks none of the rest use
	void SweepTransformSets( ulong frame )
	{
		transformSetsSwept = frame;
		if ( transformSets.Count == 0 ) return;
		staleTransformSets.Clear();
		foreach ( var (key, value) in transformSets )
		{
			if ( value.Frame + 4 < frame ) staleTransformSets.Add( key );
		}

		if ( staleTransformSets.Count == 0 ) return;
		foreach ( var key in staleTransformSets ) transformSets.Remove( key );
		foreach ( var (_, chunk) in staleTransformSets )
		{
			var used = false;
			foreach ( var (key, _) in transformSets ) used |= key.Chunk == chunk;
			if ( !used ) borrowedUploads.Remove( chunk );
		}
	}

	/// <summary>Flushes queued draws in order and hands attachment layouts back to the graphics context.</summary>
	internal void FlushGameDraws()
	{
		if ( queuedCount == 0 || flushingGameDraws ) return;
		RecordedForTest?.Invoke( "flush" );
		flushingGameDraws = true;
		GameDrawFlushes++;
		var count = queuedCount;
		var drawn = queuedDrawn.AsSpan( 0, count );
		drawn.Clear();
		try
		{
			if ( !LeaveGameDrawsForTest ) DrawQueuedGpuDriven( queuedSink, drawn );

			// What the device left, in order, the CPU-driven way
			var census = CensusContext;
			for ( int i = 0; i < count; i++ )
			{
				if ( drawn[i] ) continue;
				GameDrawsLeft++;
				var cpuDriven = queuedCpuDriven[i];
				var lent = drawer.InstanceIds;
				var currentBlock = blockAttributes;
				drawer.InstanceIds = cpuDriven.CountSlot >= 0 ? RepeatedIds( cpuDriven.CountSlot, cpuDriven.Instances ) : InstanceIds( cpuDriven.FirstSlot, cpuDriven.Instances );
				if ( cpuDriven.Block is not null ) blockAttributes = cpuDriven.Block;
				try
				{
					FallbackBlockForTest?.Invoke( blockAttributes );
					DrawModelDraw( cpuDriven.Geometry, cpuDriven.Draw, cpuDriven.Attributes, cpuDriven.Instances, default, 0, cpuDriven.Transforms, census, "game draw: a model the device left" );
				}
				finally
				{
					drawer.InstanceIds = lent;
					blockAttributes = currentBlock;
				}
			}
		}
		finally
		{
			Array.Clear( queuedBatches, 0, count );
			Array.Clear( queuedCpuDriven, 0, count );
			queuedCount = 0;
			// The sink's frame context reaches the frame's whole world: holding it past the flush keeps a destroyed scene alive
			queuedSink = default;
			UnmarkQueued();
			flushingGameDraws = false;
		}
	}

	// The queue as one in-order GPU-driven call on the frame's context
	void DrawQueuedGpuDriven( in GameDrawSink sink, Span<bool> drawn )
	{
		var frameContext = sink.Context;
		var target = sink.Target;
		context.Finish();
		HandLayout( target.Color, toFrame: true );
		HandLayout( target.Depth, toFrame: true );
		HandLayout( target.Normals, toFrame: true );
		AttachmentDependency();
		frameContext.Reclaim();
		frameContext.RestoreBound();

		var inOrder = frameContext.GpuDrivenInOrder;
		frameContext.GpuDrivenInOrder = true;
		try
		{
			frameContext.DrawGpuDriven( sink.Mode, queuedBatches.AsSpan( 0, drawn.Length ), default, null, sink.DepthBias, sink.SlopeScaledDepthBias, drawn );
		}
		finally
		{
			frameContext.GpuDrivenInOrder = inOrder;
		}

		// Back to the graphics context: the frame's scope closed and its view set bound, as when it was lent
		frameContext.Lend();
		HandLayout( target.Color, toFrame: false );
		HandLayout( target.Depth, toFrame: false );
		HandLayout( target.Normals, toFrame: false );
		AttachmentDependency();
		list.EndNative();
	}

	/// <summary>Tell the frame's context where the graphics context left <paramref name="texture"/>, or the other way round.</summary>
	void HandLayout( Borealis.GpuTexture texture, bool toFrame )
	{
		if ( texture is not BackendTexture backing || queuedSink.Context is not { } frameContext ) return;
		if ( toFrame )
		{
			if ( context.Tracks( backing.Handle ) ) frameContext.SetLayout( backing, context.LayoutOf( backing.Handle ) );
		}
		else context.Track( backing.Handle, frameContext.LayoutOf( backing ) );
	}

	/// <summary>Drop what's queued without drawing it (a block that failed): nothing of it reaches the list.</summary>
	void DropGameDraws()
	{
		Array.Clear( queuedBatches, 0, queuedCount );
		Array.Clear( queuedCpuDriven, 0, queuedCount );
		queuedCount = 0;
		queuedSink = default;
		UnmarkQueued();
	}

	/// <summary>Forget the borrowed upload chunks and the sets made with them (the device's frame state let go).</summary>
	void ReleaseGameDrawSets()
	{
		DropGameDraws();
		transformSets.Clear();
		borrowedUploads.Clear();
		blockValueSets.Clear();
		frozenBlocks.Clear();
		blockValueSetsUsed = frozenBlocksUsed = 0;
	}
}
