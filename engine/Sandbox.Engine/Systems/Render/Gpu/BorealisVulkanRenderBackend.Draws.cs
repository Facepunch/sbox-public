using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Borealis.Source2.Shaders;

namespace Sandbox;

/// <summary>
/// Draws from engine buffers and models on Borealis.Vulkan: vertex buffers of any vertex type, 16- or 32-bit indices, counts
/// from indirect arguments, and models drawn with transforms or arguments, each as native's render context draws them.
/// </summary>
internal sealed partial class BorealisVulkanRenderBackend
{
	//
	// Vertex layouts
	//

	static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, VertexStreamLayout> vertexLayouts = new();

	/// <summary>
	/// The stream layout of a vertex type, as <see cref="VertexLayout"/> describes it to native: its fields in declaration
	/// order, each by its layout attribute's semantic and index, packed one after another; the type's marshalled size apart.
	/// </summary>
	internal static VertexStreamLayout LayoutOf( Type type ) => type == typeof( Vertex ) ? VertexStreamLayout.EngineVertex : vertexLayouts.GetOrAdd( type, MakeLayout );

	/// <summary>Forget the layouts made from vertex types: a hotload can change a type's fields and keep the type.</summary>
	internal static void ForgetVertexLayouts() => vertexLayouts.Clear();

	static VertexStreamLayout MakeLayout( Type type )
	{
		var fields = new List<VertexField>();
		var slots = new HashSet<(VertexSemantic, int)>();
		var offset = 0;
		foreach ( var field in type.GetFields( BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic ) )
		{
			var attribute = field.GetCustomAttribute<VertexLayout.BaseAttribute>()
				?? throw new NotImplementedException( $"Vertex struct '{type.FullName}' is missing layout attributes on '{field.Name}'" );

			var semantic = attribute.Semantic switch
			{
				"position" => VertexSemantic.Position,
				"normal" => VertexSemantic.Normal,
				"color" => VertexSemantic.Color,
				"texcoord" => VertexSemantic.TexCoord,
				"tangent" => VertexSemantic.Tangent,
				"blendweight" => VertexSemantic.BlendWeight,
				"blendindices" => VertexSemantic.BlendIndices,
				_ => throw new NotImplementedException( $"No case implemented for semantic {attribute.Semantic}" ),
			};

			var fieldType = field.FieldType;
			var format = fieldType switch
			{
				_ when fieldType == typeof( float ) => VertexFormat.Float,
				_ when fieldType == typeof( Vector2 ) => VertexFormat.Float2,
				_ when fieldType == typeof( Vector3 ) => VertexFormat.Float3,
				_ when fieldType == typeof( Vector4 ) || fieldType == typeof( Color ) => VertexFormat.Float4,
				_ when fieldType == typeof( uint ) => VertexFormat.UInt,
				_ when fieldType == typeof( int ) => VertexFormat.Int,
				_ when fieldType == typeof( char ) => VertexFormat.Byte,
				_ when fieldType == typeof( byte ) => VertexFormat.UByte,
				_ when fieldType == typeof( Color32 ) => VertexFormat.UByte4Norm,
				_ => throw new NotImplementedException( $"No case implemented for type {fieldType}" ),
			};

			// Unnumbered fields take the first free index of their semantic, in order
			var index = attribute.Index;
			if ( index == -1 )
			{
				for ( index = 0; index < 32 && slots.Contains( (semantic, index) ); index++ ) { }
			}

			if ( !slots.Add( (semantic, index) ) )
				throw new NotImplementedException( $"Vertex struct '{type.FullName}' contains '{attribute.Semantic}{index}' multiple times" );

			fields.Add( new VertexField( semantic, index, format, offset ) );
			offset += fieldType.GetManagedSize();
		}

		return new VertexStreamLayout( Marshal.SizeOf( type ), [.. fields] );
	}

	//
	// Draws from buffers, after SetRenderState
	//

	// SetRenderState's vertex layout, for the draw after it: null for none
	VertexStreamLayout pendingLayout;

	static IndexFormat IndexFormatOf( GpuBuffer indices ) => indices.ElementSize == sizeof( ushort ) ? IndexFormat.UInt16 : IndexFormat.UInt32;

	/// <summary>Draw <paramref name="draw"/> with SetRenderState's material and attributes.</summary>
	void DrawPending( in GeometryDraw draw )
	{
		_ = Recording;
		var (shader, surface) = PrepareDraw( pendingMaterial );

		// Vertices from buffers hold plain normals and tangents, as a native view tells its draws
		var lowered = LoweredForPending( pendingAttributes );

		// Bind depth on demand for variants that test or write it, and report usage to the stage plan.
		if ( DeferredDepth is { } deferred && !context.Depth.IsValid && deferred.DrawsIntoFrame() )
		{
			var uses = surface is not null ? surface.RenderState.DepthTest || surface.RenderState.DepthWrite : context.WouldUseDepth( shader, lowered );
			if ( uses )
			{
				DeferredDepth = null;
				deferred.BindDepthNow();
			}
		}

		// Indirect draws index g_TransformBuffer by instance ids counting from the command's first instance, as a model's do, not by the custom object's transform slot
		var lent = drawer.InstanceIds;
		if ( draw.Arguments.IsValid && TransformBufferLength() is > 0 and var transformCount )
			drawer.InstanceIds = InstanceIds( 0, transformCount );

		try
		{
			if ( surface is not null ) context.DrawSurface( surface, lowered, draw );
			else context.Draw( shader, lowered, draw );
		}
		finally
		{
			drawer.InstanceIds = lent;
		}

		NoteDepthUse( pendingMaterial );
	}

	int TransformBufferLength()
	{
		var value = pendingAttributes?.Managed?.Get( "g_TransformBuffer" ) ?? blockAttributes?.Managed?.Get( "g_TransformBuffer" );
		return value is GpuBuffer buffer ? buffer.ElementCount : 0;
	}

	//
	// Models
	//

	/// <summary>
	/// Draw data for one model LOD. The mesh slot selects the indirect arguments, and GPU-driven batches reference the
	/// original compiled mesh draw.
	/// </summary>
	internal readonly record struct ModelDraw( Material Material, int Slot, GeometryDraw Geometry, bool Uncompressed, Borealis.RenderMesh.Draw MeshDraw = default, bool FromMesh = false );

	/// <summary>
	/// Caches a model LOD on this device. Runtime models use Source 2 readback with indices positioned to match native draw
	/// ranges, so existing indirect arguments select the same triangles.
	/// </summary>
	sealed class ModelGeometry
	{
		public BufferHandle Vertices, Indices;
		public ModelDraw[] Draws = [];
		public System.Collections.Concurrent.ConcurrentQueue<BufferHandle> FreeQueue;

		/// <summary>Holds the streamed mesh while cached draws use its buffers.</summary>
		public Borealis.RenderMesh Source;
		public int Revision;

		/// <summary>The mesh a compiled file's draws are taken from, streamed or not (what GPU-driven batches of them name); null for one read back.</summary>
		public Borealis.RenderMesh Mesh;

		/// <summary>A model made in code: the mesh the scene made of it (<see cref="RuntimeMeshOf"/>), which the device frees, not this.</summary>
		public bool Runtime;

		/// <summary>Read back while the scene makes the model's mesh: drawn meanwhile, replaced once the mesh is there.</summary>
		public bool AwaitsRuntime;
		public System.Collections.Concurrent.ConcurrentQueue<Borealis.RenderMesh> ReleaseQueue;
		int released;

		/// <summary>Only one of the finalizer and backend teardown may free these buffers.</summary>
		public bool Release() => System.Threading.Interlocked.Exchange( ref released, 1 ) == 0;

		~ModelGeometry()
		{
			if ( Source is not null ) ReleaseQueue?.Enqueue( Source );
			if ( !Release() ) return;
			if ( Vertices.IsValid ) FreeQueue?.Enqueue( Vertices );
			if ( Indices.IsValid ) FreeQueue?.Enqueue( Indices );
		}
	}

	sealed class ModelLods
	{
		public readonly ModelGeometry[] Lods = new ModelGeometry[32];
	}

	static readonly ModelGeometry NoGeometry = new();

	readonly ConditionalWeakTable<Model, ModelLods> models = new();
	readonly System.Collections.Concurrent.ConcurrentQueue<BufferHandle> freedModelBuffers = new();
	readonly System.Collections.Concurrent.ConcurrentQueue<Borealis.RenderMesh> releasedModelMeshes = new();

	/// <summary>
	/// Whether draws kept from a streamed mesh (<paramref name="source"/>, null for none) still stand for a model at
	/// <paramref name="revision"/>: not once the model has reloaded since they were made at <paramref name="madeAt"/>, nor once
	/// their mesh has been freed.
	/// </summary>
	internal static bool KeepsGeometry( Borealis.RenderMesh source, int madeAt, int revision )
		=> source is null || (madeAt == revision && source.Geometry is not BackendModel { Freed: true });

	/// <summary>Where a draw's indices go in a model's index buffer: native's first index or later, after the last draw's.</summary>
	internal static int PlaceIndices( ref int end, int firstIndex, int count )
	{
		var at = Math.Max( end, firstIndex );
		end = at + count;
		return at;
	}

	ModelGeometry GeometryOf( Model model, int lod )
	{
		lod = Math.Clamp( lod, 0, 31 );
		var lods = models.GetOrCreateValue( model );
		if ( lods.Lods[lod] is { } known )
		{
			if ( known.AwaitsRuntime )
			{
				// Still being made: the read-back copy draws (a model drawn once, the frame it's made, draws then too)
				if ( known.Revision == model.Revision && RuntimeMeshOf?.Invoke( this, model ) is { Pending: true } ) return known;

				// Made (or not to be): the copy's buffers go once the GPU is done, and the mesh's draws take its place
				lods.Lods[lod] = null;
				GC.SuppressFinalize( known );
				if ( known.Release() )
				{
					if ( known.Vertices.IsValid ) freedModelBuffers.Enqueue( known.Vertices );
					if ( known.Indices.IsValid ) freedModelBuffers.Enqueue( known.Indices );
				}

				return GeometryOf( model, lod );
			}

			if ( known.Runtime ? known.Revision == model.Revision && known.Mesh.Geometry is not BackendModel { Freed: true } : KeepsGeometry( known.Source, known.Revision, model.Revision ) ) return known;

			// Reloaded since: its mesh let go, made again from what the device loads now
			lods.Lods[lod] = null;
			GC.SuppressFinalize( known );
			services.ReleaseModel( known.Source );
		}

		// A file's mesh, unless it's still loading (nothing drawn until it has); else what Source 2 reads back
		var pending = false;
		var geometry = !model.IsProcedural && !string.IsNullOrEmpty( model.ResourcePath ) ? FileGeometry( model, lod, out pending ) : null;
		if ( geometry is null && pending ) return NoGeometry;

		// A model made in code: the mesh the scene draws it from, once it's made, so its draws can go GPU-driven; read back
		// until then, as it was drawn before, so a model drawn only the frame it's made draws (CPU-driven) too
		var awaits = false;
		if ( geometry is null && model.IsProcedural && RuntimeMeshOf?.Invoke( this, model ) is { } runtime )
		{
			awaits = runtime.Pending;
			if ( !awaits && runtime.Mesh?.Geometry is BackendModel made )
				geometry = new ModelGeometry { Draws = MeshDraws( model, runtime.Mesh, made, lod ), Mesh = runtime.Mesh, Runtime = true, Revision = model.Revision };
		}

		if ( geometry is null )
		{
			geometry = ReadBackGeometry( model, lod );
			geometry.AwaitsRuntime = awaits;
			geometry.Revision = model.Revision;
		}
		lods.Lods[lod] = geometry;
		return geometry;
	}

	readonly Dictionary<string, Borealis.RenderMesh> loadedModels = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A compiled model's draws at a LOD from the mesh Borealis loads for its file, every mesh group, as native draws them all;
	/// null when it has none here, or it's loading (<paramref name="pending"/>).
	/// </summary>
	ModelGeometry FileGeometry( Model model, int lod, out bool pending )
	{
		pending = false;
		var path = model.ResourcePath;
		Borealis.RenderMesh mesh;
		var streamed = services.AsyncModels;
		if ( streamed )
		{
			// As a world's mirror asks (MirrorContent.Mesh): a reload forgets the mesh made before, whichever asks first
			mesh = services.LoadModelAsyncAt( path, ulong.MaxValue, out pending, false, model, model.Revision, model.ResourcePath );
		}
		else if ( !loadedModels.TryGetValue( path, out mesh ) )
		{
			loadedModels[path] = mesh = services.LoadModel( path, ulong.MaxValue );
		}

		if ( mesh?.Geometry is not BackendModel file ) return null;
		if ( lod >= mesh.LodCount ) return NoGeometry;
		var draws = MeshDraws( model, mesh, file, lod );

		// Held for as long as the draws naming its buffers are kept
		if ( !streamed ) return new ModelGeometry { Draws = draws, Mesh = mesh };
		services.HoldModel( mesh );
		return new ModelGeometry { Draws = draws, Source = mesh, Mesh = mesh, Revision = model.Revision, ReleaseQueue = releasedModelMeshes };
	}

	/// <summary>
	/// A model's mesh's draws at a LOD as native's draw calls (its materials, slots and base vertices), every mesh group: a
	/// compiled file's, or the one the scene made of a model made in code (<see cref="RuntimeMeshOf"/>).
	/// </summary>
	ModelDraw[] MeshDraws( Model model, Borealis.RenderMesh mesh, BackendModel file, int lod )
	{
		if ( lod >= mesh.LodCount ) return [];
		var meshes = model.MeshInfo.Meshes;
		var draws = new List<ModelDraw>();
		foreach ( var draw in mesh.DrawsForLod( lod ) )
		{
			if ( draw.IndexCount < MinimumIndices( (Graphics.PrimitiveType)draw.PrimitiveType ) || draw.Mesh >= meshes.Length || draw.DrawCall >= meshes[draw.Mesh].DrawCalls.Length ) continue;
			var geometry = ((IBackendGeometry)file).For( draw.Mesh, draw.DrawCall );

			// A skinned mesh, one skinned into the vertex cache too, draws its own streams here: its bind pose, as native's does

			// Native's base vertex is where its arguments start: the buffer is bound that far before Borealis's
			var native = meshes[draw.Mesh].DrawCalls[draw.DrawCall];
			var layout = UnrolledLayout( geometry.Layout, false );
			var vertexOffset = geometry.VertexOffset + (long)(geometry.BaseVertex - native.BaseVertex) * layout.Stride;
			if ( vertexOffset < 0 ) continue;

			draws.Add( new ModelDraw( native.Material, draw.DrawCall, new GeometryDraw
			{
				Vertices = geometry.Vertices,
				VertexOffset = vertexOffset,
				Layout = layout,
				Indices = geometry.Indices,
				IndexOffset = geometry.IndexOffset,
				IndexFormat = geometry.IndexFormat,
				Topology = Topology( (Graphics.PrimitiveType)draw.PrimitiveType ),
				First = draw.StartIndex,
				Count = draw.IndexCount,
				BaseVertex = native.BaseVertex,
			}, geometry.UncompressedTangentFrame, draw, true ) );
		}

		return [.. draws];
	}

	/// <summary>
	/// The mesh the scene makes of a model made in code (set by Sandbox.Rendering; <c>MirrorContent.Mesh</c>), pending while
	/// it's made; null where it has none, and the model's draws are read back.
	/// </summary>
	internal static Func<BorealisVulkanRenderBackend, Model, (Borealis.RenderMesh Mesh, bool Pending)?> RuntimeMeshOf { get; set; }

	/// <summary>A model made at run time, its draws at a LOD read back from Source 2's buffers.</summary>
	ModelGeometry ReadBackGeometry( Model model, int lod )
	{
		var vertices = new List<Vertex>();
		var indices = new List<uint>();
		var draws = new List<(Material Material, int Slot, Graphics.PrimitiveType Primitive, int First, int Count, long IndexOffset, long VertexOffset)>();
		var meshes = model.MeshInfo.Meshes;
		for ( int mesh = 0; mesh < meshes.Length; mesh++ )
		{
			if ( (meshes[mesh].LodMask & (1 << lod)) == 0 ) continue;
			for ( int call = 0; call < meshes[mesh].DrawCalls.Length; call++ )
			{
				var info = meshes[mesh].DrawCalls[call];
				// Texture coordinates as the draw's shaders read them, not only native's two-component reader's
				if ( info.Indices < MinimumIndices( (Graphics.PrimitiveType)info.PrimitiveType ) || !model.TryReadDrawCall( mesh, call, out var v, out var i, out _, asDrawn: true ) ) continue;

				var end = indices.Count;
				var at = PlaceIndices( ref end, info.StartIndex, i.Length );
				while ( indices.Count < at ) indices.Add( 0 );
				draws.Add( (info.Material, call, (Graphics.PrimitiveType)info.PrimitiveType, info.StartIndex, i.Length, (long)(at - info.StartIndex) * sizeof( uint ), (long)vertices.Count * Unsafe.SizeOf<Vertex>()) );
				vertices.AddRange( v );
				indices.AddRange( i );
			}
		}

		var geometry = new ModelGeometry { FreeQueue = freedModelBuffers };
		if ( indices.Count == 0 ) return geometry;

		geometry.Vertices = gpu.CreateBuffer( new BufferInfo { Size = (long)vertices.Count * Unsafe.SizeOf<Vertex>(), Usage = BufferUsage.Vertex | BufferUsage.CopyDestination, Name = $"Model {model.Name}" } );
		geometry.Indices = gpu.CreateBuffer( new BufferInfo { Size = (long)indices.Count * sizeof( uint ), Usage = BufferUsage.Index | BufferUsage.CopyDestination, Name = $"Model {model.Name} indices" } );
		gpu.WriteBuffer( geometry.Vertices, MemoryMarshal.AsBytes( CollectionsMarshal.AsSpan( vertices ) ) );
		gpu.WriteBuffer<uint>( geometry.Indices, CollectionsMarshal.AsSpan( indices ) );

		// Read back with plain normals and tangents
		var drawn = new ModelDraw[draws.Count];
		for ( int d = 0; d < drawn.Length; d++ )
		{
			var (material, slot, primitive, first, count, indexOffset, vertexOffset) = draws[d];
			drawn[d] = new ModelDraw( material, slot, new GeometryDraw
			{
				Vertices = geometry.Vertices,
				VertexOffset = vertexOffset,
				Layout = VertexStreamLayout.EngineVertex,
				Indices = geometry.Indices,
				IndexOffset = indexOffset,
				IndexFormat = IndexFormat.UInt32,
				Topology = Topology( primitive ),
				First = first,
				Count = count,
			}, true );
		}

		geometry.Draws = drawn;
		return geometry;
	}

	/// <summary>Free the geometry of models that have gone (the GPU is done with it before it's destroyed).</summary>
	void FreeModelGeometry()
	{
		while ( freedModelBuffers.TryDequeue( out var handle ) ) gpu.Destroy( handle );
		while ( releasedModelMeshes.TryDequeue( out var mesh ) ) services.ReleaseModel( mesh );
	}

	void DestroyModelGeometry()
	{
		foreach ( var (_, lods) in models )
		{
			foreach ( var geometry in lods.Lods )
			{
				if ( geometry?.Source is { } source )
				{
					GC.SuppressFinalize( geometry );
					geometry.Source = null;
					services.ReleaseModel( source );
				}

				if ( geometry is null || !geometry.Release() ) continue;
				if ( geometry.Vertices.IsValid ) gpu.Destroy( geometry.Vertices );
				if ( geometry.Indices.IsValid ) gpu.Destroy( geometry.Indices );
				geometry.Vertices = geometry.Indices = default;
			}
		}

		models.Clear();
		loadedModels.Clear();
		FreeModelGeometry();
		if ( instanceIds.IsValid ) gpu.Destroy( instanceIds );
		instanceIds = default;
		instanceIdCount = 0;
	}

	/// <summary>
	/// Draws the model LOD with instance IDs indexing <c>g_TransformBuffer</c>. Indexed indirect arguments occupy 20 bytes
	/// per draw slot.
	/// </summary>
	void DrawModelGeometry( ModelGeometry geometry, RenderAttributes attributes, int instances, BufferHandle arguments = default, long argumentsOffset = 0, BufferHandle transforms = default, (BufferHandle Buffer, long Offset) ids = default, string kind = null )
	{
		if ( geometry.Draws.Length == 0 ) return;

		var lent = drawer.InstanceIds;
		if ( ids.Buffer.IsValid ) drawer.InstanceIds = ids;
		var census = CensusContext;
		try
		{
			foreach ( var draw in geometry.Draws ) DrawModelDraw( geometry, draw, attributes, instances, arguments, argumentsOffset, transforms, census, kind );
		}
		finally
		{
			drawer.InstanceIds = lent;
		}
	}

	/// <summary>
	/// One of a model's draws the CPU-driven way, through the graphics context, with the instance ids bound; counted in a census
	/// as <paramref name="kind"/>, or by <see cref="GameDrawKind"/> without one.
	/// </summary>
	void DrawModelDraw( ModelGeometry geometry, in ModelDraw draw, RenderAttributes attributes, int instances, BufferHandle arguments, long argumentsOffset, BufferHandle transforms, BackendContext census, string kind )
	{
		if ( draw.Material is null ) return;

		var before = census?.CensusMark() ?? default;
		RecordedForTest?.Invoke( "CPU-driven" );
		var (shader, surface) = PrepareDraw( draw.Material );
		var lowered = LoweredForModel( attributes, transforms, draw.Uncompressed );
		var drawn = draw.Geometry with
		{
			Instances = instances,
			Arguments = arguments,
			ArgumentsOffset = argumentsOffset + draw.Slot * 20L,
			DrawCount = 1,
		};
		if ( surface is not null ) context.DrawSurface( surface, lowered, drawn );
		else context.Draw( shader, lowered, drawn );
		census?.CensusGameDraw( before, kind ?? GameDrawKind( geometry, arguments ), surface is not null ? $"{surface.Name} (surface)" : shader?.Name, draw.Material.Name, instances, (long)(draw.Geometry.Count / 3) * instances, arguments.IsValid );
	}

	/// <summary>Classifies CPU-driven draws for the draw census.</summary>
	static string GameDrawKind( ModelGeometry geometry, BufferHandle arguments ) => geometry.Mesh is null ? "game draw: a model made in code (read back)"
		: arguments.IsValid ? "game draw: a model with indirect arguments" : "game draw: a model (not GPU-driven here)";

	static readonly int TransformBufferId = AttributeIds.Of( "g_TransformBuffer" );
	static readonly int UncompressedTangentFrameId = AttributeIds.Of( UncompressedTangentFrame );

	/// <summary>
	/// Caches lowered attributes with the engine set. Refresh changed values incrementally, rebuild after removals,
	/// and refresh texture backings when a device frame or view draw can change them.
	/// </summary>
	sealed class LoweredSet
	{
		public readonly ShaderAttributes Set = new();
		public ManagedRenderAttributes Owner;
		public BorealisVulkanRenderBackend Maker;
		public LoweredSet Next;
		public int Version, Backings, Built, ViewDraws;
		public ulong Frame;
		public BufferHandle Lent;
		public bool Transforms, Uncompressed, Pending, Dispatch, Block, Textures, BlockTangent, BlockTransform;
	}

	// Ways of lowering one engine set kept on it; more lower again over the last
	const int LoweredPerSet = 4;

	// Reclaim idle lowered sets for reuse by short-lived engine attribute sets.
	readonly List<LoweredSet> loweredSets = new();
	readonly Stack<LoweredSet> spareLowered = new();
	ulong loweredSwept;

	// Textures lowered by Lower since this was last zeroed
	int loweredTextures;

	ShaderAttributes LoweredForModel( RenderAttributes attributes, BufferHandle transforms, bool uncompressed ) => LoweredFor( attributes, transforms, uncompressed, pending: false );

	/// <summary>The same for draws from buffers or CPU vertices; the identity transform is added here so drawing doesn't change the kept set.</summary>
	ShaderAttributes LoweredForPending( RenderAttributes attributes ) => LoweredFor( attributes, default, true, pending: true );

	ShaderAttributes LoweredFor( RenderAttributes attributes, BufferHandle transforms, bool uncompressed, bool pending, bool dispatch = false )
	{
		if ( attributes?.Managed is null && attributes?.ShadowSet is { } copy ) attributes = copy;
		if ( attributes?.Managed is null )
			throw new NotSupportedException( "Native render attributes can't be drawn with on Borealis.Vulkan" );

		var managed = attributes.Managed;
		var frame = gpu.FrameNumber;
		if ( frame != loweredSwept ) SweepLowered( frame );

		var block = blockAttributes?.Managed is { } b && !ReferenceEquals( b, managed ) ? LoweredBlock( b ) : null;
		var hasBlock = block is not null;

		// Under a block, the lent transforms are in the block's lowered set
		var lent = hasBlock ? default : lentTransforms;
		var version = managed.Version;
		// Lowered draws hold the sampled backing, and dispatches copy from it when taking a texture back from a view.
		var viewDraws = Texture.ViewDraws;

		// This way of lowering the set if it's kept, else a new one, else the last kept
		LoweredSet made = null, last = null;
		var count = 0;
		for ( var kept = managed.Lowered as LoweredSet; kept is not null; kept = kept.Next )
		{
			if ( !ReferenceEquals( kept.Maker, this ) ) continue;
			if ( kept.Block == hasBlock && kept.Lent == lent && kept.Transforms == transforms.IsValid && kept.Uncompressed == uncompressed && kept.Pending == pending && kept.Dispatch == dispatch )
			{
				made = kept;
				break;
			}

			last = kept;
			count++;
		}

		// Only forward from it: a store read on another thread can be older (RenderAttributes' held copy), with nothing set since.
		// A draw from buffers adds the tangent frame and transform the block lacks: a block that has other of them lowers it again
		var blockTangent = block?.Get( UncompressedTangentFrameId ) is not null;
		var blockTransform = block?.Get( TransformBufferId ) is not null;
		var full = made is null || made.Backings != backingsVersion || made.Built != made.Set.OwnVersion
			|| version < made.Version || (version > made.Version && managed.RemovedAt > made.Version)
			|| (pending && (made.BlockTangent != blockTangent || made.BlockTransform != blockTransform));
		if ( made is null )
		{
			if ( count < LoweredPerSet )
			{
				made = spareLowered.TryPop( out var spare ) ? spare : new LoweredSet();
				(made.Owner, made.Maker) = (managed, this);
				made.Next = managed.Lowered as LoweredSet;
				managed.Lowered = made;
				loweredSets.Add( made );
			}
			else made = last;
		}

		var set = made.Set;

		// A dispatch's textures are the engine's own copies (EngineWrites)
		loweringDispatch = dispatch;
		loweredTextures = 0;
		try
		{
			if ( full )
			{
				set.Clear();
				if ( lent.IsValid ) set.SetById( TransformBufferId, lent );
				Lower( managed, set );
				made.Textures = false;
			}
			else
			{
				if ( version != made.Version ) Lower( managed, set, made.Version );
				if ( made.Textures && (made.Frame != frame || made.ViewDraws != viewDraws) ) LowerTextures( managed, set );
			}
		}
		finally
		{
			loweringDispatch = false;
		}

		made.Textures |= loweredTextures > 0;
		set.Under = block;

		// Over what the attributes set, as when made: set again, a changed value can have replaced them
		if ( transforms.IsValid ) set.SetById( TransformBufferId, transforms );
		if ( pending )
		{
			if ( set.Get( UncompressedTangentFrameId ) is null ) set.SetById( UncompressedTangentFrameId, 1.0f );
			context.EnsureTransform( set );
		}
		else if ( !dispatch ) set.SetById( UncompressedTangentFrameId, uncompressed ? 1.0f : 0.0f );

		(made.Version, made.Block, made.BlockTangent, made.BlockTransform, made.Frame, made.Lent, made.Transforms, made.Uncompressed, made.Pending, made.Dispatch, made.ViewDraws, made.Backings, made.Built)
			= (version, hasBlock, blockTangent, blockTransform, frame, lent, transforms.IsValid, uncompressed, pending, dispatch, viewDraws, backingsVersion, set.OwnVersion);
		return set;
	}

	/// <summary>Take back the lowered sets nothing drew with in the last two device frames, for other engine sets to reuse.</summary>
	void SweepLowered( ulong frame )
	{
		loweredSwept = frame;
		for ( int i = loweredSets.Count - 1; i >= 0; i-- )
		{
			var kept = loweredSets[i];
			if ( kept.Frame + 2 > frame ) continue;
			Forget( kept );
			loweredSets[i] = loweredSets[^1];
			loweredSets.RemoveAt( loweredSets.Count - 1 );
			spareLowered.Push( kept );
		}
	}

	// Unhook a lowered set from its engine set and empty it
	static void Forget( LoweredSet kept )
	{
		var owner = kept.Owner;
		if ( ReferenceEquals( owner.Lowered, kept ) ) owner.Lowered = kept.Next;
		else
		{
			for ( var before = owner.Lowered as LoweredSet; before is not null; before = before.Next )
			{
				if ( !ReferenceEquals( before.Next, kept ) ) continue;
				before.Next = kept.Next;
				break;
			}
		}

		kept.Set.Clear();
		(kept.Owner, kept.Maker, kept.Next) = (null, null, null);
	}

	/// <summary>Forget the kept lowered attributes, which hold the engine sets they came from.</summary>
	void ReleaseModelAttributes()
	{
		foreach ( var kept in loweredSets ) Forget( kept );
		loweredSets.Clear();
		spareLowered.Clear();
	}

	//
	// Instance transforms
	//

	/// <summary>Bytes of one <c>TransformBufferData_t</c> (<see cref="Rendering.GpuInstanceTransform"/>).</summary>
	const int TransformSize = 64;

	/// <summary>
	/// Writes opaque white transform entries into frame upload memory and returns their buffer and sequential instance IDs.
	/// </summary>
	(BufferHandle Transforms, (BufferHandle Buffer, long Offset) Ids) UploadTransforms( ReadOnlySpan<Transform> transforms )
	{
		var upload = Recording.AllocateUpload( transforms.Length * TransformSize, TransformSize );
		var entries = MemoryMarshal.Cast<byte, Rendering.GpuInstanceTransform>( upload.Data );
		for ( int i = 0; i < transforms.Length; i++ ) entries[i] = InstanceTransform( transforms[i] );

		var first = (int)(upload.Offset / TransformSize);
		return (upload.Buffer, InstanceIds( first, transforms.Length ));
	}

	/// <summary>
	/// The view of the pass a custom object draws in (<see cref="BorealisVulkanCustomDraw.Draw"/>), which its instanced model draws are
	/// culled against (<see cref="DrawCulled"/>); null outside one, where nothing is culled.
	/// </summary>
	internal Borealis.RenderView CullView { get; set; }

	/// <summary>Enables GPU culling of instanced models in custom-object depth passes with <c>-instance-cull</c>.</summary>
	internal static bool CullInstances = Utility.CommandLine.HasSwitch( "-instance-cull" );

	/// <summary>The fewest instances worth culling: a draw of fewer draws them all.</summary>
	const int MinCulledInstances = 64;

	ShaderAttributes cullAttributes;

	/// <summary>
	/// Culls against the four side planes while preserving instance order. Falls back for non-indexed draws
	/// and shaders that read the original instance index.
	/// </summary>
	bool DrawCulled( Model model, ModelGeometry geometry, RenderAttributes attributes, Borealis.RenderView view, BufferHandle transforms, int first, int count, string kind )
	{
		if ( !CullInstances || count < MinCulledInstances || view.Orthographic && view.OrthoSize.x <= 0 ) return false;

		var commands = 0;
		foreach ( var draw in geometry.Draws )
		{
			if ( draw.Material is null ) continue;
			if ( !draw.Geometry.Indices.IsValid ) return false;

			var (shader, surface) = PrepareDraw( draw.Material );
			if ( context.ReadsInstanceIndex( shader, surface, LoweredForModel( attributes, transforms, draw.Uncompressed ) ) ) return false;
			commands = Math.Max( commands, draw.Slot + 1 );
		}

		if ( commands == 0 ) return false;

		// Each draw's indexed arguments, as it draws directly; the cull writes their instance counts
		var list = Recording;
		var arguments = list.AllocateUpload( commands * 20, 16 );
		var words = MemoryMarshal.Cast<byte, uint>( arguments.Data );
		words.Clear();
		foreach ( var draw in geometry.Draws )
		{
			if ( draw.Material is null ) continue;
			var at = draw.Slot * 5;
			words[at] = (uint)draw.Geometry.Count;
			words[at + 2] = (uint)draw.Geometry.First;
			words[at + 3] = (uint)draw.Geometry.BaseVertex;
		}

		var kept = list.AllocateUpload( count * TransformSize, TransformSize );
		var keptFirst = (int)(kept.Offset / TransformSize);

		var bounds = model.Bounds;
		var frustum = view.Frustum;
		var cull = cullAttributes ??= new ShaderAttributes();
		cull.Set( "CullTransforms", transforms );
		cull.Set( "CullKept", kept.Buffer );
		cull.Set( "CullArguments", arguments.Buffer );
		cull.Set( "CullFirst", first );
		cull.Set( "CullCount", count );
		cull.Set( "CullKeptFirst", keptFirst );
		cull.Set( "CullArgumentsOffset", arguments.Offset );
		cull.Set( "CullCommands", commands );
		cull.Set( "CullBoundsCenter", bounds.Center.x, bounds.Center.y, bounds.Center.z );
		var extents = bounds.Size * 0.5f;
		cull.Set( "CullBoundsExtents", extents.x, extents.y, extents.z );
		for ( int i = 0; i < 4; i++ )
		{
			var plane = frustum.Plane( i );
			cull.Set( CullPlaneNames[i], plane.x, plane.y, plane.z, plane.w );
		}

		drawer.Material = null;
		if ( !context.Dispatch( Shader( "shaders/passes/gpu_driven/borealis_instance_cull_cs.shader" ), cull, 1, 1, 1 ) ) return false;

		// Only the draws that read what it wrote wait for it, not the work before it
		list.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.DrawIndirect | PipelineStage.VertexShader, MemoryAccess.IndirectRead | MemoryAccess.ShaderRead );

		DrawModelGeometry( geometry, attributes, 1, arguments.Buffer, arguments.Offset, kept.Buffer, InstanceIds( keptFirst, count ), kind );
		return true;
	}

	static readonly string[] CullPlaneNames = ["CullPlane0", "CullPlane1", "CullPlane2", "CullPlane3"];

	/// <summary>
	/// <see cref="Rendering.GpuInstanceTransform.From"/>'s entry, made straight from the transform's rotation, scale and position:
	/// the rows of its 3x4 matrix, alpha 1 and a white tint.
	/// </summary>
	internal static Rendering.GpuInstanceTransform InstanceTransform( in Transform transform )
	{
		var q = transform.Rotation;
		var s = transform.Scale;
		var p = transform.Position;
		float xx = q.x * q.x, yy = q.y * q.y, zz = q.z * q.z;
		float xy = q.x * q.y, xz = q.x * q.z, yz = q.y * q.z;
		float wx = q.w * q.x, wy = q.w * q.y, wz = q.w * q.z;

		return new Rendering.GpuInstanceTransform
		{
			Row0 = new Vector4( (1 - 2 * (yy + zz)) * s.x, 2 * (xy - wz) * s.y, 2 * (xz + wy) * s.z, p.x ),
			Row1 = new Vector4( 2 * (xy + wz) * s.x, (1 - 2 * (xx + zz)) * s.y, 2 * (yz - wx) * s.z, p.y ),
			Row2 = new Vector4( 2 * (xz - wy) * s.x, 2 * (yz + wx) * s.y, (1 - 2 * (xx + yy)) * s.z, p.z ),
			Alpha = 1.0f,
			Tint = 0xFFFFFF,
		};
	}

	// 0, 1, 2 ... as 32-bit values: the instance ids of transforms written in a row, read from the first's
	BufferHandle instanceIds;
	int instanceIdCount;

	/// <summary>Instance ids <paramref name="first"/> to <paramref name="first"/> + <paramref name="count"/> - 1, as a stream.</summary>
	(BufferHandle Buffer, long Offset) InstanceIds( int first, int count )
	{
		var needed = first + count;
		if ( needed > instanceIdCount )
		{
			if ( instanceIds.IsValid ) gpu.Destroy( instanceIds );
			instanceIdCount = (int)Math.Max( 65536, System.Numerics.BitOperations.RoundUpToPowerOf2( (uint)needed ) );
			instanceIds = gpu.CreateBuffer( new BufferInfo { Size = (long)instanceIdCount * sizeof( uint ), Usage = BufferUsage.Vertex | BufferUsage.CopyDestination, Name = "Instance ids" } );
			var values = new uint[instanceIdCount];
			for ( int i = 0; i < values.Length; i++ ) values[i] = (uint)i;
			gpu.WriteBuffer<uint>( instanceIds, values );
		}

		return (instanceIds, (long)first * sizeof( uint ));
	}
}
