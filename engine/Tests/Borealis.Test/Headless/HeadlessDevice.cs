using Borealis;
using Borealis.Gpu;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace BorealisTests.Headless;

/// <summary>
/// A device with no GPU behind it. Resources are plain objects, and contexts record what they're asked to do; what's
/// submitted on a thread goes to that thread's <see cref="Capture"/>. It checks what a GPU wouldn't forgive: a semaphore
/// waited on twice, or before whatever signals it was submitted.
/// </summary>
internal sealed class HeadlessDevice : GpuDevice
{
	/// <summary>
	/// Whether it claims an async compute queue. Off by default; a test that turns it on is <c>[DoNotParallelize]</c>, as
	/// every render system reads it. See <see cref="WithAsyncCompute"/>.
	/// </summary>
	public bool AsyncCompute { get; set; }

	/// <summary>
	/// Whether it claims indirect draw counts.
	/// </summary>
	public bool DrawIndirectCount { get; set; } = true;

	/// <summary>
	/// Whether it has one view's draws split to record in parallel; a tile-based GPU doesn't.
	/// </summary>
	public bool SplitViews { get; set; } = true;

	internal override bool SplitsViews => SplitViews;

	/// <summary>Dispatches <see cref="GpuContext.TryDispatch"/> reports skipped (a shader not there, its variant not made), for tests of what falls back.</summary>
	public Func<GpuMaterial, bool> DispatchFails { get; set; }

	/// <summary>Called with each dispatch's material and parameters as it's recorded, while those are the caller's.</summary>
	public Action<GpuMaterial, ShaderParameters> Dispatched { get; set; }

	/// <summary>
	/// Turn <see cref="AsyncCompute"/> on or off until disposed.
	/// </summary>
	public IDisposable WithAsyncCompute( bool supported )
	{
		var previous = AsyncCompute;
		AsyncCompute = supported;
		return new Restore( () => AsyncCompute = previous );
	}

	sealed class Restore( Action restore ) : IDisposable
	{
		public void Dispose() => restore();
	}

	[ThreadStatic] static FrameCapture capturing;

	/// <summary>
	/// Collect what's submitted on this thread until disposed.
	/// </summary>
	public FrameCapture Capture() => capturing = new FrameCapture( capturing );

	internal static void EndCapture( FrameCapture capture ) => capturing = capture.Previous;

	readonly ConcurrentDictionary<string, GpuTexture> loadedTextures = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, GpuMaterial> loadedMaterials = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<IntPtr, Semaphore> semaphores = new();
	long nextHandle;
	int vertexCache;

	sealed class Semaphore
	{
		public HeadlessContext Signaller;
		public bool Submitted;
		public bool Waited;
	}

	static GpuTexture Placeholder( string name, TextureFormat format = TextureFormat.RGBA8888, bool cube = false )
		=> new HeadlessTexture( new TextureDesc { Width = 1, Height = 1, Depth = 1, Format = format, Samples = 1, Mips = 1, Cube = cube }, name );

	public override GpuTexture CreateTexture( in TextureDesc desc, string name ) => new HeadlessTexture( desc, name );

	public override GpuTexture LoadTexture( string path ) => loadedTextures.GetOrAdd( path, static p => Placeholder( p, cube: p.Contains( "cube", StringComparison.OrdinalIgnoreCase ) ) );

	public override GpuTexture Black { get; } = Placeholder( "black" );

	/// <summary>The missing texture's view index, 0 by default; Borealis.Vulkan's is a real slot.</summary>
	public int MissingIndex { get; set; }

	public override int MissingTextureViewIndex( bool srgb ) => MissingIndex;

	/// <summary>
	/// Told of each texture the device is asked to clear, and to what, while a test watches (<see cref="WatchClears"/>):
	/// nothing is kept otherwise.
	/// </summary>
	Action<GpuTexture, Color> cleared;

	public override void Clear( GpuTexture texture, Color color ) => Volatile.Read( ref cleared )?.Invoke( texture, color );

	/// <summary>Note into <paramref name="into"/> each clear until the returned scope ends.</summary>
	public IDisposable WatchClears( List<(GpuTexture Texture, Color Color)> into )
	{
		Volatile.Write( ref cleared, ( texture, color ) =>
		{
			lock ( into ) into.Add( (texture, color) );
		} );
		return new ClearWatch( this );
	}

	sealed class ClearWatch( HeadlessDevice device ) : IDisposable
	{
		public void Dispose() => Volatile.Write( ref device.cleared, null );
	}

	public override IDisposable CreateBuffer( int elementCount, int elementSize, GpuBuffer.UsageFlags usage, string name ) => new HeadlessBuffer( elementCount, elementSize, usage, name );

	public override void SetData( GpuBuffer buffer, ReadOnlySpan<byte> data ) { }

	public override ShaderParameters CreateParameters() => new HeadlessParameters();

	public override GpuTexture SheetMetadata { get; } = Placeholder( "sheet metadata" );

	public override GpuMaterial LoadMaterial( string path ) => loadedMaterials.GetOrAdd( path, static p => new HeadlessMaterial( p, p ) );

	public override GpuMaterial MaterialFromShader( string shaderPath ) => loadedMaterials.GetOrAdd( shaderPath, static p => new HeadlessMaterial( p, p ) );

	public override GpuMaterial CreateMaterial( string name, string shaderPath ) => new HeadlessMaterial( name, shaderPath );

	internal override GpuContext CreateContext( GpuContext frame = null ) => new HeadlessContext( this, (HeadlessContext)frame );

	public override bool SupportsAsyncCompute => AsyncCompute;

	public override bool SupportsDrawIndirectCount => DrawIndirectCount;

	/// <summary>
	/// Whether it claims to draw aggregates GPU-driven, culled on the GPU and resident (it records nothing of them): what
	/// views prepare for such a device. Off by default; a test that turns it on is <c>[DoNotParallelize]</c>.
	/// </summary>
	public bool ResidentAggregates { get; set; }

	internal override bool DrawsAggregatesGpuDriven => ResidentAggregates;

	/// <summary>
	/// With <see cref="ResidentAggregates"/>, whether it claims to take a cache's settled casters on the GPU by when each last
	/// moved (<see cref="GpuDevice.DrawsSettledResident"/>), as the backend does. Off by default.
	/// </summary>
	public bool SettledResident { get; set; }

	internal override bool DrawsSettledResident => ResidentAggregates && SettledResident;

	/// <summary>
	/// With <see cref="ResidentAggregates"/>, whether its contexts claim a GPU-driven path that draws nothing, so the views' resident
	/// lists are handed over and every batch is left to the CPU-driven way (<see cref="GpuContext.GpuDriven"/>). Off by default.
	/// </summary>
	public bool LeavesGpuDriven { get; set; }

	/// <summary>Whether views draw into depth without a stencil until a material needs one (<see cref="GpuDevice.KnowsStencilUse"/>).</summary>
	public bool StencilUse { get; set; }

	internal override bool KnowsStencilUse => StencilUse;

	/// <summary>Whether its opaque pass writes normals and roughness for reflections (<see cref="GpuDevice.WritesForwardNormals"/>).</summary>
	public bool ForwardNormals { get; set; }

	internal override bool WritesForwardNormals => ForwardNormals;

	internal override bool CullsAggregatesGpuDriven => ResidentAggregates;

	internal override bool DrawsAggregatesResident => ResidentAggregates;

	/// <summary>
	/// Whether it claims resident meshes (<see cref="GpuDevice.DrawsMeshesResident"/>, with <see cref="ResidentAggregates"/>) and takes
	/// every material resident. Off by default; a test that turns it on is <c>[DoNotParallelize]</c>.
	/// </summary>
	public bool ResidentMeshes { get; set; }

	internal override bool DrawsMeshesResident => ResidentMeshes;

	internal override bool TakesResident( GpuMaterial material ) => ResidentMeshes;

	/// <summary>
	/// Whether it claims to stream textures (<see cref="GpuDevice.StreamsTextures"/>), so what draws without a size of its own
	/// gives one through <see cref="AddTextureSizes"/>. Off by default; a test that turns it on is <c>[DoNotParallelize]</c>.
	/// </summary>
	public bool StreamTextures { get; set; }

	internal override bool StreamsTextures => StreamTextures;

	/// <summary>The texture size sources it takes from (<see cref="AddTextureSizes"/>), as a streaming device keeps them.</summary>
	internal readonly System.Collections.Generic.List<ITextureSizeSource> TextureSizeSources = new();

	internal override void AddTextureSizes( ITextureSizeSource source )
	{
		lock ( TextureSizeSources )
		{
			if ( StreamTextures && !TextureSizeSources.Contains( source ) ) TextureSizeSources.Add( source );
		}
	}

	internal override void RemoveTextureSizes( ITextureSizeSource source )
	{
		lock ( TextureSizeSources ) TextureSizeSources.Remove( source );
	}

	public override int AllocateVertexCache( int vertices )
	{
		lock ( semaphores )
		{
			if ( VertexCacheRoom == 0 ) return -1;
			if ( VertexCacheRoom > 0 ) VertexCacheRoom--;
			return (vertexCache += vertices) - vertices;
		}
	}

	/// <summary>How many more vertex-cache allocations find room, as a test sets it; unlimited when negative.</summary>
	public int VertexCacheRoom { get; set; } = -1;

	public override Vector4 MorphSubrect( int handle ) => MorphSubrects?.Invoke( handle ) ?? default;

	/// <summary>Where each morph handle's rectangle is in the atlas, as a test has it; none placed when unset.</summary>
	public Func<int, Vector4> MorphSubrects { get; set; }

	public override float RenderTime => 0;

	public override IntPtr CreateConstantBuffer( int size ) => (IntPtr)Interlocked.Increment( ref nextHandle );

	public override void DestroyConstantBuffer( IntPtr buffer ) { }

	internal GpuSemaphore Signal( HeadlessContext context )
	{
		var handle = (IntPtr)Interlocked.Increment( ref nextHandle );
		semaphores[handle] = new Semaphore { Signaller = context };
		return new GpuSemaphore( handle );
	}

	internal void Wait( GpuSemaphore semaphore )
	{
		if ( !semaphores.TryGetValue( semaphore.Handle, out var state ) ) throw new InvalidOperationException( $"Waiting on semaphore {semaphore.Handle}, which nothing signals" );
		if ( state.Waited ) throw new InvalidOperationException( $"Semaphore {semaphore.Handle} already has a waiter: binary semaphores have one" );
		state.Waited = true;
	}

	/// <summary>
	/// A context's recording reaching its queue.
	/// </summary>
	internal void Submit( HeadlessContext context, GpuSemaphore wait, GpuSemaphore signal, List<GpuCommand> commands )
	{
		if ( wait.Handle != IntPtr.Zero )
		{
			if ( !semaphores.TryRemove( wait.Handle, out var waited ) || !waited.Submitted )
				throw new InvalidOperationException( $"Submitted waiting on semaphore {wait.Handle} before its signaller was: the GPU would never start it" );
		}

		if ( signal.Handle != IntPtr.Zero ) semaphores[signal.Handle].Submitted = true;

		var submission = new GpuSubmission( context, context.AsyncCompute, wait, signal, commands.ToArray() );
		capturing?.Add( submission );
	}
}

/// <summary>
/// What's submitted on a thread while it's open (<see cref="HeadlessDevice.Capture"/>): each context's recording, in
/// submission order.
/// </summary>
internal sealed class FrameCapture( FrameCapture previous ) : IDisposable
{
	internal FrameCapture Previous { get; } = previous;

	readonly List<GpuSubmission> submissions = new();

	/// <summary>
	/// Every submission, in order.
	/// </summary>
	public IReadOnlyList<GpuSubmission> Submissions => submissions;

	/// <summary>
	/// Every command, in submission order.
	/// </summary>
	public IEnumerable<GpuCommand> Commands
	{
		get
		{
			foreach ( var submission in submissions )
				foreach ( var command in submission.Commands )
					yield return command;
		}
	}

	internal void Add( GpuSubmission submission )
	{
		submissions.Add( submission );
		Previous?.Add( submission );
	}

	public void Dispose() => HeadlessDevice.EndCapture( this );
}
