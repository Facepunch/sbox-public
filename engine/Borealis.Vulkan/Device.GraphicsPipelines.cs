using Borealis.Vulkan.Bindings;
using System.Buffers.Binary;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Vulkan;

/// <summary>
/// The parts a graphics pipeline is linked from where the device has pipeline libraries
/// (<see cref="DeviceCapabilities.PipelineLibraries"/>), for <see cref="Device.PreparePipelineParts"/>.
/// </summary>
[Flags]
public enum PipelineParts
{
	/// <summary>No part.</summary>
	None = 0,

	/// <summary>Vertex buffers, attributes and topology. A mesh pipeline has none.</summary>
	VertexInput = 1,

	/// <summary>
	/// The vertex shader (a mesh pipeline's task and mesh shaders), its constants, the binding layouts, wireframe and depth
	/// clamp.
	/// </summary>
	PreRasterization = 2,

	/// <summary>The pixel shader, its constants and the binding layouts.</summary>
	FragmentShader = 4,

	/// <summary>Target formats, blending, samples and alpha to coverage.</summary>
	FragmentOutput = 8,

	/// <summary>Every part.</summary>
	All = 15,
}

/// <summary>
/// One part of graphics pipelines (VK_EXT_graphics_pipeline_library), made once for every pipeline whose info agrees on
/// what the part reads. Its fields change under <c>Device.partLock</c>.
/// </summary>
internal sealed class PipelinePart( PartKey key, uint kind, UInt128 shader, UInt128 task )
{
	public readonly PartKey Key = key;

	/// <summary>Which part (<c>VkGraphicsPipelineLibraryFlagBitsEXT</c>).</summary>
	public readonly uint Kind = kind;

	/// <summary>
	/// The SPIR-V hash of the shader a pre-rasterisation or fragment part was made from (zero for the others), the mesh
	/// shader's in a mesh pipeline, and of its task shader (zero for none): it goes when the last module with either does.
	/// </summary>
	public readonly UInt128 Shader = shader, Task = task;

	/// <summary>Kept in the part manifest this run (<see cref="PipelinePartManifest"/>).</summary>
	public bool Recorded;

	/// <summary>Made from a guess (<see cref="Device.QueuePipelineParts"/>, speculative), and whether a pipeline has linked it since.</summary>
	public bool Guessed, GuessUsed;

	/// <summary>A draw requested this part while another builder was making it.</summary>
	public bool RequestedFallback;

	/// <summary>The library, once made.</summary>
	public ulong Pipeline;

	public bool Ready;
	public Exception Failed;

	/// <summary>Pipelines linked from it that are alive, and links of it under way.</summary>
	public int Users;

	/// <summary>Evicted parts live until the last pipeline releases them.</summary>
	public bool Dropped;
}

/// <summary>
/// The parts a graphics pipeline was linked from: four, or three for a mesh pipeline (no vertex input). With the target
/// formats its output part was made for, which the link repeats.
/// </summary>
internal sealed class LinkedParts( PipelinePart vertexInput, PipelinePart preRasterization, PipelinePart fragment, PipelinePart output, string name, Format[] colorFormats, Format depthFormat )
{
	public readonly PipelinePart VertexInput = vertexInput, PreRasterization = preRasterization, Fragment = fragment, Output = output;
	public readonly string Name = name;
	public readonly Format[] ColorFormats = colorFormats;
	public readonly Format DepthFormat = depthFormat;
}

/// <summary>The bytes of the pipeline info a part reads, compared whole.</summary>
internal sealed class PartKey : IEquatable<PartKey>
{
	readonly byte[] bytes;
	readonly int hash;

	public PartKey( ReadOnlySpan<byte> bytes )
	{
		this.bytes = bytes.ToArray();
		var hasher = new HashCode();
		hasher.AddBytes( bytes );
		hash = hasher.ToHashCode();
	}

	public bool Equals( PartKey other ) => other is not null && hash == other.hash && bytes.AsSpan().SequenceEqual( other.bytes );
	public override bool Equals( object obj ) => Equals( obj as PartKey );
	public override int GetHashCode() => hash;
}

/// <summary>Writes the fields a part reads into its key.</summary>
internal ref struct PartKeyWriter
{
	byte[] buffer;
	int length;

	public PartKeyWriter( uint kind )
	{
		buffer = new byte[128];
		Add( kind );
	}

	public void Add( uint value )
	{
		if ( length + 4 > buffer.Length ) Array.Resize( ref buffer, buffer.Length * 2 );
		BinaryPrimitives.WriteUInt32LittleEndian( buffer.AsSpan( length ), value );
		length += 4;
	}

	public void Add( int value ) => Add( (uint)value );
	public void Add( bool value ) => Add( value ? 1u : 0u );

	public void Add( ulong value )
	{
		Add( (uint)value );
		Add( (uint)(value >> 32) );
	}

	public void Add( UInt128 value )
	{
		Add( (ulong)value );
		Add( (ulong)(value >> 64) );
	}

	public void Add( string text )
	{
		Add( text?.Length ?? -1 );
		foreach ( var c in text ?? "" ) Add( (uint)c );
	}

	public void Add( SpecializationConstant[] constants )
	{
		Add( constants?.Length ?? 0 );
		foreach ( var c in constants ?? [] )
		{
			Add( c.Id );
			Add( c.Value );
		}
	}

	public readonly PartKey Key() => new( buffer.AsSpan( 0, length ) );

	/// <summary>A 128-bit hash of what was written.</summary>
	public readonly UInt128 Hash()
	{
		Span<byte> digest = stackalloc byte[32];
		System.Security.Cryptography.SHA256.HashData( buffer.AsSpan( 0, length ), digest );
		return new UInt128( BinaryPrimitives.ReadUInt64LittleEndian( digest ), BinaryPrimitives.ReadUInt64LittleEndian( digest[8..] ) );
	}
}

/// <summary>
/// A graphics pipeline's render state that's dynamic in every pipeline Borealis.Vulkan makes, packed so a command list
/// compares it with what it last set in one step: cull mode, front face, depth bias enable, depth test, write and compare,
/// stencil test, ops per face and masks.
/// </summary>
internal static class RenderStateBits
{
	public const int Cull = 0, FrontFace = 2, DepthBias = 3, DepthTest = 4, DepthWrite = 5, DepthCompare = 6, StencilTest = 9;
	public const int StencilFront = 10, StencilBack = 22, ReadMask = 34, WriteMask = 42;

	public const ulong CullMask = 3ul << Cull, FrontFaceMask = 1ul << FrontFace, DepthBiasMask = 1ul << DepthBias;
	public const ulong DepthTestMask = 1ul << DepthTest, DepthWriteMask = 1ul << DepthWrite, DepthCompareMask = 7ul << DepthCompare;
	public const ulong StencilTestMask = 1ul << StencilTest, StencilFrontMask = 0xFFFul << StencilFront, StencilBackMask = 0xFFFul << StencilBack;
	public const ulong ReadMaskMask = 0xFFul << ReadMask, WriteMaskMask = 0xFFul << WriteMask;

	public static ulong Pack( in GraphicsPipelineInfo info ) =>
		(ulong)info.CullMode << Cull
		| (ulong)info.FrontFace << FrontFace
		| (info.DepthBias ? DepthBiasMask : 0)
		| (info.DepthTest ? DepthTestMask : 0)
		| (info.DepthWrite ? DepthWriteMask : 0)
		| (ulong)info.DepthCompare << DepthCompare
		| (info.StencilTest ? StencilTestMask : 0)
		| Face( info.StencilFront ) << StencilFront
		| Face( info.StencilBack ) << StencilBack
		| (ulong)info.StencilReadMask << ReadMask
		| (ulong)info.StencilWriteMask << WriteMask;

	static ulong Face( StencilFace face ) => (ulong)face.Fail | (ulong)face.Pass << 3 | (ulong)face.DepthFail << 6 | (ulong)face.Compare << 9;

	public static int Field( ulong state, int shift, int bits ) => (int)(state >> shift) & ((1 << bits) - 1);
}

public sealed unsafe partial class Device
{
	// Pipeline libraries: on when the device has fast-linking graphics pipeline libraries and the options allow them
	bool pipelineLibraries;

	// Parts by what they read, one cache per kind, and the lock their fields and the swap of an optimised link change under
	readonly object partLock = new();
	readonly Dictionary<PartKey, PipelinePart> vertexInputParts = new(), preRasterizationParts = new(), fragmentParts = new(), outputParts = new();

	// Optimised links waiting for the background threads, and how many are running
	readonly Queue<(PipelineHandle Handle, LinkedParts Parts, ulong Layout)> optimiseQueue = new();
	Task<Thread[]> optimisers;
	int optimising;
	bool stopOptimising;

	int partsMade, linksMade, optimisedMade, guessesMade, guessesUsed;
	long partTicks, linkTicks, optimiseTicks;

	/// <summary>
	/// Parts made from guesses so far (<see cref="QueuePipelineParts"/> with speculative), and how many of them a pipeline
	/// has linked since: the rest were work for passes nothing drew (yet). Zero without pipeline libraries.
	/// </summary>
	public PartGuessStats PartGuesses => new( Volatile.Read( ref guessesMade ), Volatile.Read( ref guessesUsed ) );

	/// <summary>
	/// Guesses not queued: their pipeline is linked optimised at once (<see cref="LinksDiscardsOptimised"/>), so no part made
	/// ahead for it would be linked. For the tests and reports.
	/// </summary>
	internal int GuessesSkipped => Volatile.Read( ref guessesSkipped );

	int guessesSkipped;

	/// <summary>
	/// What pipeline libraries made so far (<see cref="DeviceCapabilities.PipelineLibraries"/>): parts and the
	/// milliseconds making them, fast links, optimised links made on the background threads, and links still waiting to be
	/// optimised. All zero without pipeline libraries.
	/// </summary>
	public PipelineLibraryStats PipelineLibraryCreation
	{
		get
		{
			int pending;
			lock ( optimiseQueue ) pending = optimiseQueue.Count + optimising;
			static double Ms( long ticks ) => Volatile.Read( ref ticks ) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			return new PipelineLibraryStats( Volatile.Read( ref partsMade ), Ms( partTicks ), Volatile.Read( ref linksMade ), Ms( linkTicks ), Volatile.Read( ref optimisedMade ), Ms( optimiseTicks ), pending );
		}
	}

	static readonly string partLog = Environment.GetEnvironmentVariable( "BOREALIS_PART_LOG" ) ?? (Array.IndexOf( Environment.GetCommandLineArgs(), "-pipeline-part-log" ) is var at and >= 0 && at + 1 < Environment.GetCommandLineArgs().Length ? Environment.GetCommandLineArgs()[at + 1] : null);
	static readonly object partLogLock = new();

	// Pipelines kept for their shader statistics are made whole: a link has none of its own. Mesh pipelines link three
	// parts: task and mesh shaders belong to pre-rasterisation, and there's no vertex input. So are pipelines whose name has
	// one of BOREALIS_WHOLE_PIPELINES' ';'-separated names in it, to find which pipeline a driver links wrong
	bool UsesLibraries( in GraphicsPipelineInfo info ) => pipelineLibraries && !shaderStatistics && !MadeWholeByName( info.Name );

	static readonly string[] wholePipelines = (Environment.GetEnvironmentVariable( "BOREALIS_WHOLE_PIPELINES" ) ?? "").Split( ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );

	static bool MadeWholeByName( string name )
	{
		if ( wholePipelines.Length == 0 || name is null ) return false;
		foreach ( var whole in wholePipelines )
		{
			if ( name.Contains( whole, StringComparison.OrdinalIgnoreCase ) ) return true;
		}

		return false;
	}

	/// <summary>
	/// Create a graphics pipeline using the device cache. With <see cref="DeviceCapabilities.PipelineLibraries"/>,
	/// pipelines can share parts and replace a fast link with an optimised link under the same handle.
	/// The command list sets culling, front face, depth and stencil state when it binds the pipeline.
	/// </summary>
	public PipelineHandle CreateGraphicsPipeline( in GraphicsPipelineInfo info )
	{
		var layout = PipelineLayout( info.Sets, graphics: true );
		if ( info.MeshShader.IsValid && !Capabilities.MeshShaders ) throw new InvalidOperationException( $"{info.Name}: the device has no mesh shaders" );
		// Optimised links can be as expensive as compilation, so eligible draws defer them to builders.
		// When the shader parts are already made, linking (and making any uncached vertex-input / output state part) is fast.
		if ( info.MadeOnBuilders && PipelinesOnBuilders && !(UsesLibraries( info ) && ShaderPartsReady( info, layout ) && !LinksOptimisedAtOnce( info )) ) return Defer( info, layout );

		var (pipeline, parts, optimised) = BuildGraphicsPipeline( info, layout, timeLink: true, out _ );

		var (index, generation) = Pipelines.Add( new PipelineRecord
		{
			Pipeline = pipeline,
			Layout = layout,
			BindPoint = Bindings.Vk.BindPointGraphics,
			RenderState = RenderStateBits.Pack( info ),
			Parts = parts,
			Optimised = optimised,
			Name = info.Name,
		} );

		var handle = new PipelineHandle( index, generation );
		if ( parts is not null && !optimised ) QueueOptimise( handle, parts, layout );
		return handle;
	}

	(ulong Pipeline, LinkedParts Parts, bool Optimised) BuildGraphicsPipeline( in GraphicsPipelineInfo info, ulong layout, bool timeLink, out long started )
	{
		ulong pipeline;
		LinkedParts parts = null;
		var optimised = false;
		started = System.Diagnostics.Stopwatch.GetTimestamp();
		using ( Zone( ZonePipeline, info.Name ) )
		{
			if ( MakesWholeAtOnce( info, layout ) )
			{
				pipeline = MakeWholeAtOnce( info, layout );
				optimised = true;
			}
			else if ( UsesLibraries( info ) )
			{
				parts = AcquireParts( info, layout );
				optimised = LinksOptimisedAtOnce( info );
				try
				{
					var linkStarted = timeLink ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
					pipeline = Link( parts, layout, optimised );
					if ( timeLink ) Interlocked.Add( ref linkTicks, System.Diagnostics.Stopwatch.GetTimestamp() - linkStarted );
					Interlocked.Increment( ref linksMade );
					if ( optimised ) Interlocked.Increment( ref optimisedMade );
				}
				catch
				{
					ReleaseParts( parts );
					throw;
				}
			}
			else
			{
				pipeline = MakeGraphics( info, PipelineParts.All, library: false, layout, null, 0, shaderStatistics ? CaptureStatistics : 0 );
			}
		}

		CountPipeline( started );
		SetName( VkObjectType.Pipeline, pipeline, info.Name );
		if ( shaderStatistics ) KeepStatistics( pipeline, info.Name );
		return (pipeline, parts, optimised);
	}

	/// <summary>
	/// Make the parts of a graphics pipeline ahead of its first use (<see cref="PipelineParts"/>), on any thread, so creating
	/// it is only a fast link: a shader's pre-rasterisation and fragment parts as it loads, say. Parts already made or being
	/// made are skipped. Does nothing without pipeline libraries.
	/// </summary>
	public void PreparePipelineParts( in GraphicsPipelineInfo info, PipelineParts parts = PipelineParts.All ) => PrepareParts( info, parts, guess: false );

	void PrepareParts( in GraphicsPipelineInfo info, PipelineParts parts, bool guess, bool fallback = false )
	{
		if ( !UsesLibraries( info ) ) return;
		var layout = PipelineLayout( info.Sets, graphics: true );
		using ( Zone( ZonePipeline, info.Name ) )
		{
			if ( (parts & PipelineParts.PreRasterization) != 0 ) Part( PipelineParts.PreRasterization, info, layout, use: false, guess, fallback );
			if ( (parts & PipelineParts.FragmentShader) != 0 ) Part( PipelineParts.FragmentShader, info, layout, use: false, guess, fallback );
			if ( (parts & PipelineParts.VertexInput) != 0 && !info.MeshShader.IsValid ) Part( PipelineParts.VertexInput, info, layout, use: false );
			if ( (parts & PipelineParts.FragmentOutput) != 0 ) Part( PipelineParts.FragmentOutput, info, layout, use: false );
		}
	}

	/// <summary>
	/// Wait until every optimised link queued so far has replaced its fast one, or the timeout passes; false if it passed.
	/// For measurements and tests.
	/// </summary>
	public bool WaitForOptimisedPipelines( TimeSpan timeout )
	{
		var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
		lock ( optimiseQueue )
		{
			while ( optimiseQueue.Count + optimising > 0 )
			{
				var left = deadline - Environment.TickCount64;
				if ( left <= 0 ) return false;
				Monitor.Wait( optimiseQueue, (int)Math.Min( left, int.MaxValue ) );
			}
		}

		return true;
	}

	/// <summary>Whether a pipeline's optimised link has replaced its fast one, for the tests.</summary>
	internal bool IsOptimised( PipelineHandle pipeline )
	{
		lock ( partLock ) return Get( pipeline ).Optimised;
	}

	/// <summary>Parts alive (in the caches or still used by pipelines), for the tests.</summary>
	internal int PartCount
	{
		get
		{
			lock ( partLock ) return vertexInputParts.Count + preRasterizationParts.Count + fragmentParts.Count + outputParts.Count;
		}
	}

	LinkedParts AcquireParts( in GraphicsPipelineInfo info, ulong layout )
	{
		PipelinePart vertexInput = null, preRasterization = null, fragment = null, output = null;
		try
		{
			preRasterization = Part( PipelineParts.PreRasterization, info, layout, use: true );
			fragment = Part( PipelineParts.FragmentShader, info, layout, use: true );
			if ( !info.MeshShader.IsValid ) vertexInput = Part( PipelineParts.VertexInput, info, layout, use: true );
			output = Part( PipelineParts.FragmentOutput, info, layout, use: true );
		}
		catch
		{
			lock ( partLock )
			{
				foreach ( var part in (ReadOnlySpan<PipelinePart>)[vertexInput, preRasterization, fragment, output] )
				{
					if ( part is not null ) Release( part );
				}
			}

			throw;
		}

		return new LinkedParts( vertexInput, preRasterization, fragment, output, info.Name, [.. info.ColorFormats ?? []], info.DepthFormat );
	}

	/// <summary>
	/// A part by its key: made here if nobody has it. With <paramref name="use"/>, waited for if another thread is making it
	/// and counted as used until <see cref="Release"/>; without, returned as it is.
	/// </summary>
	PipelinePart Part( PipelineParts kind, in GraphicsPipelineInfo info, ulong layout, bool use, bool guess = false, bool fallback = false )
	{
		PipelinePart part = null;
		try
		{
			var shaders = kind is PipelineParts.PreRasterization or PipelineParts.FragmentShader;
			bool make, record, guessUsed;
			bool recordMultisampling = false;
			UInt128 shader = 0, task = 0;
			long started = 0;

			// Keep the modules alive from key creation and publication until the maker is done with them.
			// A thread joining an existing part releases the read lock before waiting for the maker.
			if ( shaders ) shaderUse.EnterReadLock();
			try
			{
				var (cache, key) = kind switch
				{
					PipelineParts.PreRasterization => (preRasterizationParts, PreRasterizationKey( info, layout, out shader, out task )),
					PipelineParts.FragmentShader => (fragmentParts, FragmentKey( info, layout, out shader )),
					PipelineParts.VertexInput => (vertexInputParts, VertexInputKey( info )),
					PipelineParts.FragmentOutput => (outputParts, OutputKey( info )),
					_ => throw new ArgumentOutOfRangeException( nameof( kind ) ),
				};

				lock ( partLock )
				{
					// A destroy can already have dropped the shader's parts even if its worker hasn't removed the module.
					if ( kind == PipelineParts.PreRasterization )
					{
						CheckPartShader( info.MeshShader.IsValid ? info.MeshShader : info.VertexShader );
						if ( info.MeshShader.IsValid && info.TaskShader.IsValid ) CheckPartShader( info.TaskShader );
					}
					else if ( kind == PipelineParts.FragmentShader && info.FragmentShader.IsValid )
					{
						CheckPartShader( info.FragmentShader );
					}

					make = !cache.TryGetValue( key, out part );
					if ( make ) cache[key] = part = new PipelinePart( key, (uint)kind, shader, task ) { Guessed = guess };
					if ( use ) part.Users++;

					// The fallback worker can return immediately. Transfer its load hold to the
					// existing builder until it publishes the part, even if several draws ask.
					if ( fallback && !make && !part.Ready && !part.RequestedFallback )
					{
						part.RequestedFallback = true;
						Interlocked.Increment( ref requestedPartsInFlight );
					}

					guessUsed = use && part.Guessed && !part.GuessUsed;
					if ( guessUsed ) part.GuessUsed = true;

					// Record each linked part once per run for manifest replay.
					record = use && partManifest is not null && !part.Recorded;
					if ( record ) part.Recorded = true;
				}

				if ( make )
				{
					started = System.Diagnostics.Stopwatch.GetTimestamp();
					MakePart( cache, part, info, layout, started );
				}
				if ( record && kind == PipelineParts.FragmentShader ) recordMultisampling = NeedsFragmentMultisampling( info );
			}
			finally
			{
				if ( shaders ) shaderUse.ExitReadLock();
			}

			if ( !make )
			{
				// Made ahead: another thread has it, so there's nothing to do here (and no reason to hold a worker).
				if ( !use ) return part;
				lock ( partLock )
				{
					while ( !part.Ready ) Monitor.Wait( partLock );
				}
			}

			if ( record ) Record( kind, info, shader, recordMultisampling );
			if ( guessUsed )
			{
				Interlocked.Increment( ref guessesUsed );
				if ( partLog is not null )
				{
					var line = $"{DateTime.Now:HH:mm:ss.fff} guessed {kind} {info.Name} shader {(ulong)(shader >> 64):x16} key {part.Key.GetHashCode():x8}\n";
					lock ( partLogLock ) System.IO.File.AppendAllText( partLog, line );
				}
			}

			if ( make && partLog is not null )
			{
				var ms = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
				var constants = kind == PipelineParts.PreRasterization ? info.MeshShader.IsValid ? info.MeshConstants : info.VertexConstants : info.FragmentConstants;
				var line = $"{DateTime.Now:HH:mm:ss.fff} {(use ? "use" : guess ? "guess" : "ahead")} {kind} {ms:0} ms {info.Name} [{string.Join( ',', System.Linq.Enumerable.Select( constants ?? [], c => $"{c.Id}={c.Value}" ) )}] layout {layout:x} shader {(ulong)(shader >> 64):x16} samples {info.Samples} depth {info.DepthFormat} key {part.Key.GetHashCode():x8}\n";
				lock ( partLogLock ) System.IO.File.AppendAllText( partLog, line );
			}

			if ( part.Failed is GpuException gpuError ) throw new GpuException( $"{info.Name} ({kind}): {gpuError.Message}" );
			if ( part.Failed is { } error ) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw( error );
			return part;
		}
		catch
		{
			if ( use && part is not null )
			{
				lock ( partLock ) Release( part );
			}

			throw;
		}
	}

	// Under partLock, which also orders publication against Destroy( ShaderHandle ) dropping the shader's parts.
	void CheckPartShader( ShaderHandle shader )
	{
		if ( shadersGoing.Contains( shader ) ) throw new ArgumentException( $"shader {shader.Index} was destroyed or never existed" );
	}

	void MakePart( Dictionary<PartKey, PipelinePart> cache, PipelinePart part, in GraphicsPipelineInfo info, ulong layout, long started )
	{
		var kind = (PipelineParts)part.Kind;
		ulong made = 0;
		Exception failed = null;
		try
		{
			BeforePartBuild?.Invoke( kind );
			made = MakeGraphicsWithShaders( info, kind, library: true, layout, null, 0, 0 );
			SetName( VkObjectType.Pipeline, made, $"{info.Name} ({kind})" );
		}
		catch ( Exception e )
		{
			failed = e;
		}
		finally
		{
			Interlocked.Add( ref partTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started );
			Interlocked.Increment( ref partsMade );
			if ( part.Guessed ) Interlocked.Increment( ref guessesMade );

			lock ( partLock )
			{
				part.Pipeline = made;
				part.Failed = failed;
				part.Ready = true;
				if ( part.RequestedFallback ) Interlocked.Decrement( ref requestedPartsInFlight );
				if ( failed is not null )
				{
					// A destroy may have dropped this entry already. Don't evict a new maker's entry.
					if ( cache.TryGetValue( part.Key, out var cached ) && cached == part ) cache.Remove( part.Key );
					part.Dropped = true;
				}

				Monitor.PulseAll( partLock );
				if ( part.Dropped && part.Users == 0 ) DestroyPart( part );
			}
		}
	}

	void Record( PipelineParts kind, in GraphicsPipelineInfo info, UInt128 shader, bool fragmentMultisampling )
	{
		// A mesh pipeline's pre-rasterisation part needs its task and mesh modules both: the manifest replays parts of one
		if ( kind == PipelineParts.PreRasterization && info.MeshShader.IsValid ) return;

		BindingSlot[][] sets;
		try
		{
			sets = SlotsOf( info.Sets );
		}
		catch ( ArgumentException )
		{
			// A binding layout went while a worker made the pipeline: not kept
			return;
		}

		if ( PipelinePartManifest.Write( kind, info, shader, sets, fragmentMultisampling ) is { } line ) partManifest.Use( line, shader );
	}

	PartKey VertexInputKey( in GraphicsPipelineInfo info )
	{
		var key = new PartKeyWriter( Bindings.Vk.LibraryVertexInput );
		key.Add( (int)info.Topology );
		key.Add( info.VertexBuffers?.Length ?? 0 );
		foreach ( var buffer in info.VertexBuffers ?? [] )
		{
			key.Add( buffer.Stride );
			key.Add( (int)buffer.StepRate );
		}

		key.Add( info.Attributes?.Length ?? 0 );
		foreach ( var attribute in info.Attributes ?? [] )
		{
			key.Add( attribute.Location );
			key.Add( attribute.Buffer );
			key.Add( (int)attribute.Format );
			key.Add( attribute.Offset );
		}

		return key.Key();
	}

	// A shader part is keyed by its SPIR-V and what its layout's sets hold, not by handles: a module or layout made again
	// with the same contents (another variant, the part manifest's replay) finds the part made
	PartKey PreRasterizationKey( in GraphicsPipelineInfo info, ulong layout, out UInt128 shader, out UInt128 task )
	{
		var key = new PartKeyWriter( Bindings.Vk.LibraryPreRasterization );
		var mesh = info.MeshShader.IsValid;
		key.Add( mesh );
		shader = ShaderHash( mesh ? info.MeshShader : info.VertexShader );
		task = mesh ? ShaderHash( info.TaskShader ) : 0;
		if ( mesh )
		{
			key.Add( task );
			key.Add( info.TaskShader.IsValid ? info.TaskEntry ?? "main" : null );
			key.Add( info.TaskShader.IsValid ? info.TaskConstants : null );
			key.Add( shader );
			key.Add( info.MeshEntry ?? "main" );
			key.Add( info.MeshConstants );
		}
		else
		{
			key.Add( shader );
			key.Add( info.VertexEntry ?? "main" );
			key.Add( info.VertexConstants );
		}

		key.Add( LayoutHash( layout ) );
		key.Add( info.Wireframe );
		key.Add( info.DepthClamp );
		return key.Key();
	}

	bool UsesFragmentWave32( in GraphicsPipelineInfo info ) => info.FragmentWave32 && Capabilities.FragmentWave32;

	PartKey FragmentKey( in GraphicsPipelineInfo info, ulong layout, out UInt128 shader )
	{
		var key = new PartKeyWriter( Bindings.Vk.LibraryFragmentShader );
		shader = ShaderHash( info.FragmentShader );
		key.Add( shader );
		key.Add( info.FragmentShader.IsValid ? info.FragmentEntry ?? "main" : null );
		key.Add( info.FragmentShader.IsValid ? info.FragmentConstants : null );
		key.Add( info.FragmentShader.IsValid && UsesFragmentWave32( info ) );
		if ( NeedsFragmentMultisampling( info ) )
		{
			key.Add( Math.Max( info.Samples, 1 ) );
			key.Add( info.AlphaToCoverage );
		}
		key.Add( LayoutHash( layout ) );
		return key.Key();
	}

	PartKey OutputKey( in GraphicsPipelineInfo info )
	{
		var key = new PartKeyWriter( Bindings.Vk.LibraryFragmentOutput );
		var colors = info.ColorFormats ?? [];
		key.Add( colors.Length );
		for ( int i = 0; i < colors.Length; i++ )
		{
			key.Add( (int)VkFormatOf( colors[i] ) );
			var blend = BlendOf( info, i );
			key.Add( blend.Enable );
			key.Add( (int)blend.SourceColor | (int)blend.DestinationColor << 8 | (int)blend.ColorOp << 16 );
			key.Add( (int)blend.SourceAlpha | (int)blend.DestinationAlpha << 8 | (int)blend.AlphaOp << 16 );
			key.Add( WriteMaskOf( blend ) );
		}

		key.Add( (int)VkFormatOf( info.DepthFormat ) );
		key.Add( Math.Max( info.Samples, 1 ) );
		key.Add( info.AlphaToCoverage );
		return key.Key();
	}

	UInt128 ShaderHash( ShaderHandle shader ) => shader.IsValid ? Shaders.Get( shader.Index, shader.Generation ).Hash : 0;

	// Called only by the failed-result interpolated string handler. Reuse the pipeline library's SPIR-V key.
	string DescribeStage( string stage, ShaderHandle shader, string entry, SpecializationConstant[] constants )
	{
		var hash = ShaderHash( shader );
		var key = hash == 0 ? "unavailable" : hash.ToString( "x32" );
		var values = constants is { Length: > 0 } ? string.Join( ",", constants.Select( c => $"{c.Id}=0x{c.Value:x8}" ) ) : "none";
		return $" {stage} {entry ?? "main"} SPIR-V key={key} specialization={values}";
	}

	string DescribeGraphicsStages( in GraphicsPipelineInfo info, PipelineParts parts )
	{
		var text = $"parts={parts}";
		if ( (parts & PipelineParts.PreRasterization) != 0 )
		{
			if ( info.MeshShader.IsValid )
			{
				if ( info.TaskShader.IsValid ) text += DescribeStage( "task", info.TaskShader, info.TaskEntry, info.TaskConstants );
				text += DescribeStage( "mesh", info.MeshShader, info.MeshEntry, info.MeshConstants );
			}
			else text += DescribeStage( "vertex", info.VertexShader, info.VertexEntry, info.VertexConstants );
		}
		if ( (parts & PipelineParts.FragmentShader) != 0 && info.FragmentShader.IsValid )
			text += DescribeStage( "fragment", info.FragmentShader, info.FragmentEntry, info.FragmentConstants );
		return text;
	}

	static BlendState BlendOf( in GraphicsPipelineInfo info, int target ) => info.Blend is { Length: > 0 } ? info.Blend[Math.Min( target, info.Blend.Length - 1 )] : BlendState.Opaque;
	static uint WriteMaskOf( BlendState blend ) => blend.WriteMask == 0 ? Bindings.Vk.ColorComponentAll : (uint)blend.WriteMask & Bindings.Vk.ColorComponentAll;

	/// <summary>
	/// Link the parts into a pipeline (three for a mesh pipeline, four otherwise): fast, or optimised as a whole (slow, but
	/// as fast on the GPU as one made whole). The link gives the output part's target formats again.
	/// </summary>
	ulong Link( LinkedParts parts, ulong layout, bool optimise )
	{
		var libraries = stackalloc ulong[4];
		var count = 0;
		if ( parts.VertexInput is not null ) libraries[count++] = parts.VertexInput.Pipeline;
		libraries[count++] = parts.PreRasterization.Pipeline;
		libraries[count++] = parts.Fragment.Pipeline;
		libraries[count++] = parts.Output.Pipeline;
		var formats = new GraphicsPipelineInfo { ColorFormats = parts.ColorFormats, DepthFormat = parts.DepthFormat, Name = parts.Name };
		return MakeGraphics( formats, PipelineParts.None, library: false, layout, libraries, count, optimise ? Bindings.Vk.PipelineCreateLinkTimeOptimization : 0 );
	}

	/// <summary>
	/// Make a graphics pipeline, or with <paramref name="library"/> the library of the <paramref name="parts"/> of one, from
	/// <paramref name="info"/> and any <paramref name="libraries"/> given.
	/// </summary>
	ulong MakeGraphics( in GraphicsPipelineInfo info, PipelineParts parts, bool library, ulong layout, ulong* libraries, int libraryCount, uint flags )
	{
		// One made whole waits while another thread makes one the driver sees as the same (WholeKey)
		var whole = parts == PipelineParts.All && !library && libraryCount == 0;
		var key = whole ? WholeKey( info, layout, flags ) : 0;
		if ( whole ) EnterWhole( key );
		try
		{
			// A shader isn't destroyed while a pipeline is made from it on another thread (Destroy( ShaderHandle ) waits)
			var shaders = (parts & (PipelineParts.PreRasterization | PipelineParts.FragmentShader)) != 0;
			if ( shaders ) shaderUse.EnterReadLock();
			try
			{
				return MakeGraphicsWithShaders( info, parts, library, layout, libraries, libraryCount, flags );
			}
			finally
			{
				if ( shaders ) shaderUse.ExitReadLock();
			}
		}
		finally
		{
			if ( whole ) ExitWhole( key );
		}
	}

	// Whole pipelines being made, by WholeKey
	readonly HashSet<ulong> wholeMaking = new();

	/// <summary>
	/// Serialize whole pipelines with the same key so concurrent builders can reuse the driver's cache.
	/// Dynamic state is excluded from the key. A hash collision only serializes two builds.
	/// </summary>
	void EnterWhole( ulong key )
	{
		lock ( wholeMaking )
		{
			while ( !wholeMaking.Add( key ) ) Monitor.Wait( wholeMaking );
		}
	}

	void ExitWhole( ulong key )
	{
		lock ( wholeMaking )
		{
			wholeMaking.Remove( key );
			Monitor.PulseAll( wholeMaking );
		}
	}

	/// <summary>A hash of what a whole pipeline is made from that isn't dynamic state (<see cref="MakeGraphicsWithShaders"/>).</summary>
	static ulong WholeKey( in GraphicsPipelineInfo info, ulong layout, uint flags )
	{
		var h = 14695981039346656037ul;
		void Add( ulong value ) => h = (h ^ value) * 1099511628211ul;
		void Shader( ShaderHandle shader, string entry, SpecializationConstant[] constants )
		{
			Add( ((ulong)shader.Generation << 32) | shader.Index );
			Add( (ulong)(entry?.GetHashCode() ?? 0) );
			if ( constants is null ) return;
			Add( (ulong)constants.Length );
			foreach ( var c in constants ) Add( ((ulong)c.Id << 32) | c.Value );
		}

		Shader( info.VertexShader, info.VertexEntry, info.VertexConstants );
		Shader( info.FragmentShader, info.FragmentEntry, info.FragmentConstants );
		Shader( info.MeshShader, info.MeshEntry, info.MeshConstants );
		Shader( info.TaskShader, info.TaskEntry, info.TaskConstants );
		Add( layout );
		Add( flags );
		Add( (ulong)info.Topology | (info.FragmentWave32 ? 1ul << 16 : 0) | (info.Wireframe ? 1ul << 17 : 0) | (info.DepthClamp ? 1ul << 18 : 0) | (info.AlphaToCoverage ? 1ul << 19 : 0) );
		Add( ((ulong)(uint)info.Samples << 32) | (uint)info.DepthFormat );
		foreach ( var buffer in info.VertexBuffers ?? [] ) Add( ((ulong)(uint)buffer.Stride << 32) | (uint)buffer.StepRate );
		foreach ( var attribute in info.Attributes ?? [] ) Add( (ulong)attribute.GetHashCode() );
		foreach ( var format in info.ColorFormats ?? [] ) Add( (uint)format );
		foreach ( var blend in info.Blend ?? [] ) Add( (ulong)blend.GetHashCode() );
		return h;
	}

	readonly ReaderWriterLockSlim shaderUse = new();

	ulong MakeGraphicsWithShaders( in GraphicsPipelineInfo info, PipelineParts parts, bool library, ulong layout, ulong* libraries, int libraryCount, uint flags )
	{
		using var strings = new NativeStrings();
		var vertexInputPart = (parts & PipelineParts.VertexInput) != 0;
		var preRasterizationPart = (parts & PipelineParts.PreRasterization) != 0;
		var fragmentPart = (parts & PipelineParts.FragmentShader) != 0;
		var outputPart = (parts & PipelineParts.FragmentOutput) != 0;

		var stages = stackalloc VkPipelineShaderStageCreateInfo[3];
		var specializations = stackalloc VkSpecializationInfo[3];
		var stageCount = 0u;
		void Stage( uint stage, ShaderHandle shader, string entry, SpecializationConstant[] constants, VkPipelineShaderStageCreateInfo* stages, VkSpecializationInfo* specializations, NativeStrings strings )
		{
			stages[stageCount] = new VkPipelineShaderStageCreateInfo
			{
				sType = VkStructureType.PipelineShaderStageCreateInfo,
				stage = stage,
				module = Shaders.Get( shader.Index, shader.Generation ).Module,
				pName = strings.Add( entry ?? "main" ),
				pSpecializationInfo = Specialize( constants, &specializations[stageCount], strings ),
			};
			stageCount++;
		}

		// A mesh pipeline: task (if any) and mesh shaders, and no vertex input
		var meshPipeline = info.MeshShader.IsValid;
		if ( preRasterizationPart )
		{
			if ( meshPipeline && info.TaskShader.IsValid ) Stage( Bindings.Vk.StageTask, info.TaskShader, info.TaskEntry, info.TaskConstants, stages, specializations, strings );
			if ( meshPipeline ) Stage( Bindings.Vk.StageMesh, info.MeshShader, info.MeshEntry, info.MeshConstants, stages, specializations, strings );
			else Stage( Bindings.Vk.StageVertex, info.VertexShader, info.VertexEntry, info.VertexConstants, stages, specializations, strings );
		}

		VkPipelineShaderStageRequiredSubgroupSizeCreateInfo fragmentSubgroup;
		if ( fragmentPart && info.FragmentShader.IsValid )
		{
			Stage( Bindings.Vk.StageFragment, info.FragmentShader, info.FragmentEntry, info.FragmentConstants, stages, specializations, strings );
			if ( UsesFragmentWave32( info ) )
			{
				fragmentSubgroup = new VkPipelineShaderStageRequiredSubgroupSizeCreateInfo
				{
					sType = VkStructureType.PipelineShaderStageRequiredSubgroupSizeCreateInfo,
					requiredSubgroupSize = 32,
				};
				stages[stageCount - 1].pNext = &fragmentSubgroup;
			}
		}

		var buffers = info.VertexBuffers ?? [];
		var attributes = info.Attributes ?? [];
		var vkBuffers = stackalloc VkVertexInputBindingDescription[Math.Max( buffers.Length, 1 )];
		var vkAttributes = stackalloc VkVertexInputAttributeDescription[Math.Max( attributes.Length, 1 )];
		for ( int i = 0; i < buffers.Length; i++ ) vkBuffers[i] = new VkVertexInputBindingDescription { binding = (uint)i, stride = (uint)buffers[i].Stride, inputRate = (int)buffers[i].StepRate };
		for ( int i = 0; i < attributes.Length; i++ )
		{
			vkAttributes[i] = new VkVertexInputAttributeDescription { location = (uint)attributes[i].Location, binding = (uint)attributes[i].Buffer, format = attributes[i].Format.ToVk(), offset = (uint)attributes[i].Offset };
		}

		var vertexInput = new VkPipelineVertexInputStateCreateInfo
		{
			sType = VkStructureType.PipelineVertexInputStateCreateInfo,
			vertexBindingDescriptionCount = (uint)buffers.Length,
			pVertexBindingDescriptions = vkBuffers,
			vertexAttributeDescriptionCount = (uint)attributes.Length,
			pVertexAttributeDescriptions = vkAttributes,
		};

		var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { sType = VkStructureType.PipelineInputAssemblyStateCreateInfo, topology = (int)info.Topology };
		var viewport = new VkPipelineViewportStateCreateInfo { sType = VkStructureType.PipelineViewportStateCreateInfo, viewportCount = 1, scissorCount = 1 };

		// Cull mode, front face and depth bias enable are dynamic: these are what a pipeline made whole starts with
		var raster = new VkPipelineRasterizationStateCreateInfo
		{
			sType = VkStructureType.PipelineRasterizationStateCreateInfo,
			depthClampEnable = info.DepthClamp ? 1u : 0u,
			polygonMode = info.Wireframe ? 1 : 0,
			cullMode = (uint)info.CullMode,
			frontFace = (int)info.FrontFace,
			depthBiasEnable = info.DepthBias ? 1u : 0u,
			lineWidth = 1,
		};

		var multisample = new VkPipelineMultisampleStateCreateInfo
		{
			sType = VkStructureType.PipelineMultisampleStateCreateInfo,
			rasterizationSamples = (uint)Math.Max( info.Samples, 1 ),
			alphaToCoverageEnable = info.AlphaToCoverage ? 1u : 0u,
		};

		static VkStencilOpState Stencil( StencilFace face, byte read, byte write ) => new()
		{
			failOp = (int)face.Fail,
			passOp = (int)face.Pass,
			depthFailOp = (int)face.DepthFail,
			compareOp = (int)face.Compare,
			compareMask = read,
			writeMask = write,
		};

		// Dynamic too, but for depth bounds (never tested)
		var depthStencil = new VkPipelineDepthStencilStateCreateInfo
		{
			sType = VkStructureType.PipelineDepthStencilStateCreateInfo,
			depthTestEnable = info.DepthTest ? 1u : 0u,
			depthWriteEnable = info.DepthWrite ? 1u : 0u,
			depthCompareOp = (int)info.DepthCompare,
			stencilTestEnable = info.StencilTest ? 1u : 0u,
			front = Stencil( info.StencilFront, info.StencilReadMask, info.StencilWriteMask ),
			back = Stencil( info.StencilBack, info.StencilReadMask, info.StencilWriteMask ),
		};

		var colorFormats = info.ColorFormats ?? [];
		var vkColorFormats = stackalloc VkFormat[Math.Max( colorFormats.Length, 1 )];
		var blends = stackalloc VkPipelineColorBlendAttachmentState[Math.Max( colorFormats.Length, 1 )];
		for ( int i = 0; i < colorFormats.Length; i++ )
		{
			vkColorFormats[i] = VkFormatOf( colorFormats[i] );
			var blend = BlendOf( info, i );
			blends[i] = new VkPipelineColorBlendAttachmentState
			{
				blendEnable = blend.Enable ? 1u : 0u,
				srcColorBlendFactor = (int)blend.SourceColor,
				dstColorBlendFactor = (int)blend.DestinationColor,
				colorBlendOp = (int)blend.ColorOp,
				srcAlphaBlendFactor = (int)blend.SourceAlpha,
				dstAlphaBlendFactor = (int)blend.DestinationAlpha,
				alphaBlendOp = (int)blend.AlphaOp,
				colorWriteMask = WriteMaskOf( blend ),
			};
		}

		var colorBlend = new VkPipelineColorBlendStateCreateInfo
		{
			sType = VkStructureType.PipelineColorBlendStateCreateInfo,
			attachmentCount = (uint)colorFormats.Length,
			pAttachments = blends,
		};

		// The state each part owns that a command list sets (RenderStateBits), viewport and scissor, depth bias and the
		// stencil reference
		var dynamicStates = stackalloc int[14];
		var dynamicCount = 0u;
		if ( preRasterizationPart )
		{
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicViewport;
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicScissor;
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicDepthBias;
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicCullMode;
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicFrontFace;
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicDepthBiasEnable;
		}

		if ( fragmentPart )
		{
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicDepthTestEnable;
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicDepthWriteEnable;
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicDepthCompareOp;
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicStencilTestEnable;
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicStencilOp;
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicStencilCompareMask;
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicStencilWriteMask;
			dynamicStates[dynamicCount++] = Bindings.Vk.DynamicStencilReference;
		}

		var dynamic = new VkPipelineDynamicStateCreateInfo { sType = VkStructureType.PipelineDynamicStateCreateInfo, dynamicStateCount = dynamicCount, pDynamicStates = dynamicStates };

		// Formats belong to the output part; the shader parts render to whatever it says. A link of parts gives its output
		// part's again: the state is the part's, and a link without them says it renders to nothing
		var linking = libraryCount > 0 && !library;
		var formats = outputPart || linking;
		var depthFormat = formats ? VkFormatOf( info.DepthFormat ) : VkFormat.Undefined;
		var rendering = new VkPipelineRenderingCreateInfo
		{
			sType = VkStructureType.PipelineRenderingCreateInfo,
			colorAttachmentCount = formats ? (uint)colorFormats.Length : 0,
			pColorAttachmentFormats = vkColorFormats,
			depthAttachmentFormat = depthFormat,
			stencilAttachmentFormat = formats && info.DepthFormat.HasStencil() ? depthFormat : VkFormat.Undefined,
		};

		var libraryParts = new VkGraphicsPipelineLibraryCreateInfoEXT { sType = VkStructureType.GraphicsPipelineLibraryCreateInfoExt, flags = (uint)parts };
		var linked = new VkPipelineLibraryCreateInfoKHR { sType = VkStructureType.PipelineLibraryCreateInfoKhr, libraryCount = (uint)libraryCount, pLibraries = libraries };
		void* next = null;
		if ( parts != PipelineParts.None || linking )
		{
			rendering.pNext = next;
			next = &rendering;
		}

		if ( library )
		{
			libraryParts.pNext = next;
			next = &libraryParts;
			flags |= Bindings.Vk.PipelineCreateLibrary | Bindings.Vk.PipelineCreateRetainLinkTimeOptimizationInfo;
		}
		if ( libraryCount > 0 )
		{
			linked.pNext = next;
			next = &linked;
		}

		var cache = Volatile.Read( ref pipelineCache );
		var compilesShaders = libraryCount == 0 && stageCount > 0;
		var checkEntry = compilesShaders && ChecksCacheEntries;
		VkPipelineCreationFeedback feedback = default;
		var feedbackInfo = new VkPipelineCreationFeedbackCreateInfo { sType = VkStructureType.PipelineCreationFeedbackCreateInfo, pNext = next, pPipelineCreationFeedback = &feedback };
		if ( checkEntry ) next = &feedbackInfo;

		var create = new VkGraphicsPipelineCreateInfo
		{
			sType = VkStructureType.GraphicsPipelineCreateInfo,
			pNext = next,
			stageCount = stageCount,
			pStages = stageCount > 0 ? stages : null,
			pVertexInputState = vertexInputPart && !meshPipeline ? &vertexInput : null,
			pInputAssemblyState = vertexInputPart && !meshPipeline ? &inputAssembly : null,
			pViewportState = preRasterizationPart ? &viewport : null,
			pRasterizationState = preRasterizationPart ? &raster : null,
			pMultisampleState = outputPart || (fragmentPart && NeedsFragmentMultisampling( info )) ? &multisample : null,
			pDepthStencilState = fragmentPart ? &depthStencil : null,
			pColorBlendState = outputPart ? &colorBlend : null,
			pDynamicState = dynamicCount > 0 ? &dynamic : null,
			layout = preRasterizationPart || fragmentPart || libraryCount > 0 ? layout : 0,
			basePipelineIndex = -1,
			flags = flags,
		};

		ulong pipeline;
		var sizeBefore = checkEntry ? CacheSize( cache ) : 0;
		using ( Enter( "vkCreateGraphicsPipelines" ) ) using ( InCall( libraryCount > 0 ? "vkCreateGraphicsPipelines (link libraries)"u8 : "vkCreateGraphicsPipelines"u8, info.Name ) ) Vk.vkCreateGraphicsPipelines( Vk.Device, cache, 1, &create, null, &pipeline ).Check( $"vkCreateGraphicsPipelines ({info.Name ?? "link"}, {DescribeGraphicsStages( info, parts )})" );
		if ( checkEntry ) CheckCacheEntry( cache, feedback.flags, sizeBefore );
		return pipeline;
	}

	//
	// Optimised links, made on background threads and swapped in
	//

	/// <summary>
	/// Some AMD drivers incorrectly draw discarded fragments in fast-linked pipelines using OpDemoteToHelperInvocation or
	/// OpKill with later derivatives.
	/// Use an optimised initial link for these pipelines. Deferred draws link on builder threads.
	/// </summary>
	internal bool LinksDiscardsOptimised { get; set; }

	/// <summary>Whether a pipeline is linked optimised at once instead of fast linked first (<see cref="LinksDiscardsOptimised"/>).</summary>
	bool LinksOptimisedAtOnce( in GraphicsPipelineInfo info ) => linksAllOptimised || LinksDiscardsOptimised && info.FragmentShader.IsValid && Shaders.Get( info.FragmentShader.Index, info.FragmentShader.Generation ).Discards;

	/// <summary>Every pipeline linked optimised at once, never fast linked (<c>BOREALIS_LINK_OPTIMISED=1</c>), to tell a driver's fast links from its optimised ones.</summary>
	static readonly bool linksAllOptimised = Environment.GetEnvironmentVariable( "BOREALIS_LINK_OPTIMISED" ) == "1";

	/// <summary>
	/// Build a pipeline whole when it needs an optimised initial link and its parts are missing, to avoid compiling it twice.
	/// <c>BOREALIS_DISCARD_WHOLE=0</c> forces a link from parts.
	/// </summary>
	bool MakesWholeAtOnce( in GraphicsPipelineInfo info, ulong layout ) => makesWholeAtOnce && UsesLibraries( info ) && !linksAllOptimised && LinksOptimisedAtOnce( info ) && !PartsReady( info, layout );

	static readonly bool makesWholeAtOnce = Environment.GetEnvironmentVariable( "BOREALIS_DISCARD_WHOLE" ) != "0";

	int wholeMade;
	long wholeTicks;

	/// <summary>Pipelines made whole instead of linked optimised at once from parts not made yet (<see cref="LinksDiscardsOptimised"/>), and the milliseconds making them.</summary>
	public (int Made, double Ms) WholeAtOnceCreation => (Volatile.Read( ref wholeMade ), Volatile.Read( ref wholeTicks ) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

	ulong MakeWholeAtOnce( in GraphicsPipelineInfo info, ulong layout )
	{
		var started = System.Diagnostics.Stopwatch.GetTimestamp();
		var pipeline = MakeGraphics( info, PipelineParts.All, library: false, layout, null, 0, 0 );
		Interlocked.Add( ref wholeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started );
		Interlocked.Increment( ref wholeMade );
		return pipeline;
	}

	// A fragment library reading SampleId needs the raster sample count when compiled.
	// Supplying it only at link time can leave every invocation reading sample zero.
	bool NeedsFragmentMultisampling( in GraphicsPipelineInfo info ) =>
		info.FragmentShader.IsValid && Shaders.Get( info.FragmentShader.Index, info.FragmentShader.Generation ).SampleRateShading;

	static bool UsesSampleRateShading( ReadOnlySpan<byte> spirv )
	{
		// OpCapability instructions come first after the five-word SPIR-V header.
		const uint opCapability = (2u << 16) | 17;
		const uint sampleRateShading = 35;
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( spirv );
		for ( int i = 5; i + 1 < words.Length && words[i] == opCapability; i += 2 )
			if ( words[i + 1] == sampleRateShading ) return true;

		return false;
	}

	/// <summary>Whether SPIR-V has an instruction that discards: OpKill, OpTerminateInvocation or OpDemoteToHelperInvocation.</summary>
	internal static bool Discards( ReadOnlySpan<byte> spirv )
	{
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( spirv );
		for ( int i = 5; i < words.Length; )
		{
			var count = (int)(words[i] >> 16);
			if ( (words[i] & 0xFFFF) is 252 or 4416 or 5380 ) return true;
			i += Math.Max( count, 1 );
		}

		return false;
	}

	static readonly bool optimiseLinksByDefault = Environment.GetEnvironmentVariable( "BOREALIS_OPTIMISED_LINKS" ) != "0";

	/// <summary>Replace fast links in the background. <c>BOREALIS_OPTIMISED_LINKS=0</c> disables replacement.</summary>
	internal bool OptimisesLinks { get; set; } = optimiseLinksByDefault;

	/// <summary>
	/// Pause new optimised links during loading to leave builders available for pipelines needed by draws. Links already
	/// in progress finish.
	/// </summary>
	public bool HoldOptimisedLinks
	{
		get => Volatile.Read( ref holdOptimising );
		set
		{
			if ( Volatile.Read( ref holdOptimising ) == value ) return;
			lock ( optimiseQueue )
			{
				holdOptimising = value;
				Monitor.PulseAll( optimiseQueue );
			}
		}
	}

	bool holdOptimising;

	void QueueOptimise( PipelineHandle handle, LinkedParts parts, ulong layout )
	{
		if ( !OptimisesLinks ) return;
		lock ( partLock ) Use( parts );
		lock ( optimiseQueue )
		{
			if ( stopOptimising )
			{
				lock ( partLock ) ReleaseParts( parts );
				return;
			}

			optimiseQueue.Enqueue( (handle, parts, layout) );
			// Thread.Start waits for the new thread to run. Never hold up a draw while low-priority workers start.
			optimisers ??= Task.Run( StartOptimisers );
			Monitor.Pulse( optimiseQueue );
		}
	}

	Thread[] StartOptimisers()
	{
		var threads = new Thread[Math.Clamp( Environment.ProcessorCount / 4, 1, 4 )];
		for ( int i = 0; i < threads.Length; i++ )
		{
			threads[i] = new Thread( Optimise ) { IsBackground = true, Name = $"Borealis.Vulkan optimised links {i}" };
			threads[i].Start();
		}
		return threads;
	}

	void Optimise()
	{
		// Lower priority after startup so a busy loading screen cannot starve the startup handshake.
		Thread.CurrentThread.Priority = ThreadPriority.Lowest;
		// Lowest does nothing on Linux
		ThreadNice.LowerCurrent( ThreadNice.Lowest );

		while ( true )
		{
			(PipelineHandle Handle, LinkedParts Parts, ulong Layout) job;
			lock ( optimiseQueue )
			{
				while ( (optimiseQueue.Count == 0 || holdOptimising) && !stopOptimising ) Monitor.Wait( optimiseQueue );
				if ( stopOptimising ) return;
				job = optimiseQueue.Dequeue();
				optimising++;
			}

			ulong made = 0;
			var started = System.Diagnostics.Stopwatch.GetTimestamp();
			try
			{
				using ( Zone( ZonePipeline ) ) made = Link( job.Parts, job.Layout, optimise: true );
				SetName( VkObjectType.Pipeline, made, job.Parts.Name );
			}
			catch ( GpuException e )
			{
				// The fast link stays
				message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Vulkan.OptimisedLinkFailed", $"{job.Parts.Name}: {e.Message}; its fast link stays" ) );
			}

			Interlocked.Add( ref optimiseTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started );

			lock ( partLock )
			{
				if ( made != 0 && Pipelines.IsAlive( job.Handle.Index, job.Handle.Generation ) )
				{
					// Lists recording now may have bound the fast one: it goes with this frame's garbage
					ref var record = ref Pipelines.Get( job.Handle.Index, job.Handle.Generation );
					var fast = record.Pipeline;
					Volatile.Write( ref record.Pipeline, made );
					record.Optimised = true;
					Defer( () => Vk.vkDestroyPipeline( Vk.Device, fast, null ) );
					Interlocked.Increment( ref optimisedMade );
				}
				else if ( made != 0 )
				{
					// Destroyed while it was made: nothing ever bound this one
					Vk.vkDestroyPipeline( Vk.Device, made, null );
				}

				ReleaseParts( job.Parts );
			}

			lock ( optimiseQueue )
			{
				optimising--;
				Monitor.PulseAll( optimiseQueue );
			}
		}
	}

	/// <summary>Stop the background threads, finishing the links they're making; links still queued aren't made.</summary>
	void StopOptimising()
	{
		Task<Thread[]> startup;
		lock ( optimiseQueue )
		{
			stopOptimising = true;
			startup = optimisers;
			Monitor.PulseAll( optimiseQueue );
		}

		if ( startup is not null )
		{
			foreach ( var thread in startup.GetAwaiter().GetResult() ) thread.Join();
		}

		lock ( optimiseQueue )
		{
			lock ( partLock )
			{
				while ( optimiseQueue.TryDequeue( out var job ) ) ReleaseParts( job.Parts );
			}

			optimising = 0;
			Monitor.PulseAll( optimiseQueue );
		}
	}

	//
	// Part lifetimes: a part goes once its shader has and no pipeline uses it. Under the parts' lock
	//

	void Use( LinkedParts parts )
	{
		if ( parts.VertexInput is not null ) parts.VertexInput.Users++;
		parts.PreRasterization.Users++;
		parts.Fragment.Users++;
		parts.Output.Users++;
	}

	void ReleaseParts( LinkedParts parts )
	{
		lock ( partLock )
		{
			if ( parts.VertexInput is not null ) Release( parts.VertexInput );
			Release( parts.PreRasterization );
			Release( parts.Fragment );
			Release( parts.Output );
		}
	}

	void Release( PipelinePart part )
	{
		part.Users--;
		if ( part.Dropped && part.Users == 0 && part.Ready ) DestroyPart( part );
	}

	void DestroyPart( PipelinePart part )
	{
		if ( part.Pipeline != 0 ) Vk.vkDestroyPipeline( Vk.Device, part.Pipeline, null );
		part.Pipeline = 0;
	}

	// Modules alive per SPIR-V hash: the parts made from it go when the last one does
	readonly Dictionary<UInt128, int> modulesAlive = new();

	/// <summary>A module was made: the first alive with its SPIR-V queues the part manifest's parts for it.</summary>
	void ShaderMade( ShaderHandle shader, UInt128 hash )
	{
		int alive;
		lock ( partLock )
		{
			modulesAlive.TryGetValue( hash, out alive );
			modulesAlive[hash] = ++alive;
		}

		if ( alive == 1 ) QueueRecordedParts( shader, hash );
	}

	/// <summary>
	/// A module was destroyed: when it was the last alive with its SPIR-V, the parts made from it are forgotten, each going
	/// when the pipelines linked from it have. Under <see cref="partLock"/>.
	/// </summary>
	void DropParts( UInt128 shader )
	{
		if ( !pipelineLibraries ) return;
		if ( modulesAlive.TryGetValue( shader, out var alive ) && alive > 1 )
		{
			modulesAlive[shader] = alive - 1;
			return;
		}

		modulesAlive.Remove( shader );
		Drop( preRasterizationParts, shader );
		Drop( fragmentParts, shader );
	}

	void Drop( Dictionary<PartKey, PipelinePart> cache, UInt128 shader )
	{
		List<PipelinePart> dropped = null;
		foreach ( var part in cache.Values )
		{
			if ( part.Shader == shader || part.Task == shader ) (dropped ??= new()).Add( part );
		}

		foreach ( var part in dropped ?? [] )
		{
			cache.Remove( part.Key );
			part.Dropped = true;
			if ( part.Users == 0 && part.Ready ) DestroyPart( part );
		}
	}

	/// <summary>At shutdown, after the pipelines: every part still alive.</summary>
	void DestroyParts( List<PipelineRecord> pipelines )
	{
		StopBuilding();
		StopOptimising();
		DestroyComputeAhead();
		var alive = new HashSet<PipelinePart>();
		foreach ( var cache in (ReadOnlySpan<Dictionary<PartKey, PipelinePart>>)[vertexInputParts, preRasterizationParts, fragmentParts, outputParts] )
		{
			alive.UnionWith( cache.Values );
			cache.Clear();
		}

		foreach ( var record in pipelines )
		{
			if ( record.Parts is not { } parts ) continue;
			if ( parts.VertexInput is not null ) alive.Add( parts.VertexInput );
			alive.Add( parts.PreRasterization );
			alive.Add( parts.Fragment );
			alive.Add( parts.Output );
		}

		foreach ( var part in alive ) DestroyPart( part );
	}
}

/// <summary>What pipeline libraries made (<see cref="Device.PipelineLibraryCreation"/>).</summary>
public readonly record struct PipelineLibraryStats( int Parts, double PartMs, int Links, double LinkMs, int Optimised, double OptimiseMs, int Pending );

/// <summary>Parts made from guesses (<see cref="Device.PartGuesses"/>) and how many of them a pipeline linked.</summary>
public readonly record struct PartGuessStats( int Made, int Used )
{
	/// <summary>Guessed parts nothing linked (so far).</summary>
	public int Wasted => Made - Used;
}
