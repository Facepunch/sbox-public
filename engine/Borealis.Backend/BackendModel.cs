using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Models;
using Borealis.Shaders;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>
/// What a draw binds: its vertex and index buffers, where in them, and how its vertices are laid out; and where the
/// same geometry is in <see cref="GpuDrivenTables"/>' pages, when it's there.
/// </summary>
internal readonly record struct DrawGeometry( BufferHandle Vertices, long VertexOffset, BufferHandle Indices, long IndexOffset, IndexFormat IndexFormat, int BaseVertex, VertexLayout Layout, bool UncompressedTangentFrame, PooledGeometry? Pooled = null )
{
	/// <summary>Vertex IDs reached by the model draw, including BaseVertex. Other geometry uses the whole buffer.</summary>
	public (uint First, uint Stride) VisibilityRange { get; init; }
}

/// <summary>
/// Geometry a <see cref="BackendContext"/> can draw: buffers per model mesh and draw call.
/// </summary>
internal interface IBackendGeometry
{
	/// <summary>What draw <paramref name="drawCall"/> of mesh <paramref name="mesh"/> binds.</summary>
	DrawGeometry For( int mesh, int drawCall );

	/// <summary><see cref="For"/> with vertex and index buffers to bind: draws that share vertices in the GPU-driven pages have none until something asks.</summary>
	DrawGeometry Bound( int mesh, int drawCall ) => For( mesh, drawCall );

	/// <summary>Mark the geometry used by this frame before binding its buffers. Returns false if it has been freed.</summary>
	bool Use() => true;
}

/// <summary>
/// One vertex buffer of a skinned model mesh, as compute skinning (<c>skinning_cs</c>) reads it: the byte it starts at in
/// its buffer (a rigid mesh's is in a GPU-driven page), where its vertices go in the mesh's block of the vertex cache, and
/// native's <c>VertexBufferLayout_t</c> (<c>DeriveVertexBufferLayoutFromFields</c>), with -1 for a field it doesn't have.
/// </summary>
internal readonly record struct SkinnedVertexBuffer( BufferHandle Buffer, int VertexCount, int CacheOffset, int Stride, int BoneIndexOffset, int BoneIndexBits,
	int BoneWeightOffset, int NormalOffset, int TangentOffset, bool CompressedTangentFrame, int Offset )
{
	/// <summary>Native's layout of a vertex buffer's fields for skinning.</summary>
	public static SkinnedVertexBuffer From( BufferHandle buffer, long offset, MeshVertexBuffer source, int cacheOffset )
	{
		int boneIndices = -1, boneIndexBits = 8, boneWeights = -1, normal = 0, tangent = -1;
		var compressed = false;
		foreach ( var field in source.Fields )
		{
			switch ( field.Semantic.ToUpperInvariant() )
			{
				case "BLENDINDICES":
					boneIndices = field.Offset;
					if ( field.Format is ColorFormat.R16G16B16A16_SINT or ColorFormat.R16G16_SINT or ColorFormat.R16G16B16A16_UINT or ColorFormat.R16G16_UINT ) boneIndexBits = 16;
					else if ( field.Format == ColorFormat.R10G10B10A2_UINT ) boneIndexBits = 10;
					break;
				case "BLENDWEIGHT" or "BLENDWEIGHTS":
					boneWeights = field.Offset;
					break;
				case "NORMAL":
					normal = field.Offset;
					compressed = field.PacksTangentFrame;
					break;
				case "TANGENT":
					tangent = field.Offset;
					break;
			}
		}

		return new SkinnedVertexBuffer( buffer, source.Count, cacheOffset, source.Stride, boneIndices, boneIndexBits, boneWeights, normal, tangent, compressed, checked((int)offset) );
	}
}

/// <summary>Vertex-cache draw with offsets for both ID streams and the exclusive upper bound on the IDs it can fetch.</summary>
internal readonly record struct VertexCacheDraw( DrawGeometry Geometry, int FirstVertexId, int FirstCacheVertex, long IdReach );

/// <summary>
/// Geometry with skinned meshes: their vertex buffers as compute skinning reads them, and their draws from the vertex cache.
/// </summary>
internal interface ISkinnedGeometry : IBackendGeometry
{
	/// <summary>A mesh's vertex buffers, in order, as compute skinning reads them; a rigid mesh's for deformation.</summary>
	SkinnedVertexBuffer[] SkinnedBuffers( int mesh );

	/// <summary>
	/// How a mesh's draw reads the vertex cache, or null when it can't: a rigid mesh's are made the first time they're asked
	/// for, as something deforms it.
	/// </summary>
	VertexCacheDraw? VertexCacheFor( int mesh, int drawCall );
}

/// <summary>
/// The pipeline layout key includes the vertex stride, semantic fields and whether the draw uses vertex-cache streams.
/// </summary>
internal sealed class VertexLayout : IEquatable<VertexLayout>
{
	public readonly record struct Field( VertexSemantic Semantic, int Index, VertexFormat Format, int Offset );

	public int Stride { get; }
	public Field[] Fields { get; }

	/// <summary>
	/// Drawn from the vertex cache: streams 2 and 3 are vertex ids (<c>TEXCOORD14</c>, <c>TEXCOORD15</c>), as native's
	/// <c>INPUT_LAYOUT_VARIATION_STREAM1_INSTANCEID_MORPH_VERT_ID</c> layouts read them, and the default stream moves to 4.
	/// </summary>
	public bool VertexCache { get; }

	readonly string key;

	public VertexLayout( int stride, Field[] fields, bool vertexCache = false )
	{
		Stride = stride;
		Fields = fields;
		VertexCache = vertexCache;
		key = $"{stride}:{string.Join( ",", fields )}{(vertexCache ? ":cache" : "")}";
	}

	/// <summary>The field a shader input reads, or null when the mesh has none (it reads the default stream).</summary>
	public Field? Find( VertexSemantic semantic, int index )
	{
		foreach ( var field in Fields )
		{
			if ( field.Semantic == semantic && field.Index == index ) return field;
		}

		return null;
	}

	public bool Equals( VertexLayout other ) => other is not null && key == other.key;
	public override bool Equals( object obj ) => Equals( obj as VertexLayout );
	public override int GetHashCode() => key.GetHashCode();
	public override string ToString() => key;
}

/// <summary>A compiled model's GPU geometry. <see cref="Load"/> creates a <see cref="RenderMesh"/> with per-LOD draws, materials, switch distances and bounds.</summary>
/// <remarks>
/// Single-weight skinning runs in the vertex shader. Compute skinning writes multi-weight vertices into the vertex cache.
/// Reloadable models release their CPU buffer copies after upload and decode them on demand for meshlets, LODs and traces.
/// </remarks>
public sealed class BackendModel : GpuMesh, IBackendGeometry, ISkinnedGeometry
{
	readonly BackendDevice device;
	readonly DrawGeometry[][] draws;

	/// <summary>
	/// Per draw, what's been asked for: its meshlets (bit 0, <see cref="FirstMeshletRequest"/>), its generated levels (bit 1)
	/// and by a colour pass (bit 2, <see cref="FirstLodRequest"/>).
	/// </summary>
	readonly int[][] meshletRequested;
	readonly SkinnedVertexBuffer[][] skinnedBuffers;
	readonly VertexCacheDraw?[][] vertexCacheDraws;

	// A rigid mesh's vertex buffers' page slots, which its draws from the vertex cache read once something deforms it
	// (RigidVertexCacheDraws); null for an animated mesh
	readonly int[][] rigidVertexSlots;

	readonly List<BufferHandle> buffers = new();

	// Its vertices and indices in the GPU-driven pages (slot, bytes), given back when it's freed
	readonly List<(int Slot, int Bytes)> pageRanges = new();

	// The materials its draws hold (BackendDevice.ModelMaterial), let go when it's freed
	readonly List<string> materialPaths = new();

	Dictionary<string, BackendTexture> morphTextures;
	ConditionalWeakTable<BackendMorphs, Dictionary<int, (float[] Delayed, float Time)>> delayedMorphs;

	/// <summary>The morph atlas texture held by this model from the first draw that needs it.</summary>
	internal BackendTexture MorphTexture( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		var textures = morphTextures ??= new( StringComparer.OrdinalIgnoreCase );
		if ( !textures.TryGetValue( path, out var texture ) ) textures[path] = texture = (BackendTexture)device.HoldTexture( path );
		return texture;
	}

	Dictionary<MorphSet, BackendTexture> runtimeMorphTextures;
	Dictionary<Borealis.Source2.Materials.TextureFile, BackendTexture> importedMorphTextures;

	/// <summary>
	/// A mesh's morph atlas texture, held by this model from the first draw that needs it: a compiled one's from the content,
	/// or one made at run time baked from its deltas (<see cref="MorphSet.BakeAtlas"/>).
	/// </summary>
	internal BackendTexture MorphTexture( MorphSet set, string meshTexture )
	{
		if ( set.AtlasFile is { } file )
		{
			var imported = importedMorphTextures ??= new();
			if ( !imported.TryGetValue( file, out var importedTexture ) )
				imported[file] = importedTexture = device.CreateTexture( file, set.TextureAtlas );
			return importedTexture;
		}

		if ( set.RuntimeAtlas is not { } atlas ) return MorphTexture( set.TextureAtlas ?? meshTexture );

		var textures = runtimeMorphTextures ??= new();
		if ( textures.TryGetValue( set, out var texture ) ) return texture;

		var texels = set.BakeAtlas();
		textures[set] = texture = (BackendTexture)device.CreateTexture( new TextureDesc
		{
			Width = atlas.Width,
			Height = atlas.Height,
			Depth = 1,
			Mips = 1,
			Samples = 1,
			Format = TextureFormat.RGBA16161616,
			Data = System.Runtime.InteropServices.MemoryMarshal.AsBytes( texels.AsSpan() ).ToArray(),
		}, $"{File.Name} morphs" );
		return texture;
	}

	/// <summary>Delayed morph weights by mesh index for this model and the given source.</summary>
	internal Dictionary<int, (float[] Delayed, float Time)> DelayedMorphs( BackendMorphs source )
		=> (delayedMorphs ??= new()).GetValue( source, static _ => new() );

	/// <summary>Whether this is the first ask for a draw's meshlets: a shadow view asks for a static mesh draw's once.</summary>
	internal bool FirstMeshletRequest( int mesh, int call )
		=> (uint)mesh < (uint)meshletRequested.Length && (uint)call < (uint)meshletRequested[mesh].Length && (System.Threading.Interlocked.Or( ref meshletRequested[mesh][call], 1 ) & 1) == 0;

	/// <inheritdoc/>
	internal override GeneratedLevels LevelsFor( in RenderMesh.Draw draw )
	{
		var (mesh, call) = (draw.Mesh, draw.DrawCall);
		if ( !device.MeshLods || device.LodStore is not { } store || File.LodCount > 1 || (uint)mesh >= (uint)draws.Length || (uint)call >= (uint)draws[mesh].Length ) return GeneratedLevels.None;
		if ( levels[mesh][call] is { } known ) return known;

		// Runtime geometry and vertex-displaced surfaces can have a different shape from their stored positions.
		if ( !GeneratesLevels || draw.Material?.PlacesVertices == true ) return levels[mesh][call] = GeneratedLevels.None;

		var geometry = draws[mesh][call];
		if ( geometry.Pooled is not { } pooled || Animated( File.Meshes[mesh] ) ) return levels[mesh][call] = GeneratedLevels.None;

		var range = pooled.Range( (uint)draw.StartIndex, (uint)draw.IndexCount, geometry.BaseVertex );
		if ( FirstLodRequest( mesh, call, color: true ) && Meshlets.MeshletStore.SourceOf( this, mesh, call, pooled.IndexPage, pooled.IndexFormat ) is { } source )
			store.Request( range, source.At( draw.StartIndex, geometry.BaseVertex ), color: true );
		if ( !store.TryGetLevels( range, out var placed, out var errors ) ) return GeneratedLevels.Pending;

		// Relative to the draw's index buffer, as its own start is: levels sit after the buffer's indices in its page
		var ranges = new (int StartIndex, int IndexCount)[placed.Length];
		for ( int k = 0; k < placed.Length; k++ ) ranges[k] = ((int)(placed[k].First - pooled.FirstIndex), (int)placed[k].Count);
		return levels[mesh][call] = placed.Length == 0 ? GeneratedLevels.None : new GeneratedLevels( ranges, errors );
	}

	/// <summary>Each draw's generated levels once known (<see cref="LevelsFor"/>).</summary>
	readonly GeneratedLevels[][] levels;

	/// <summary>
	/// Whether this is the first ask for a draw's generated levels, or the first by a colour pass (<paramref name="color"/>),
	/// which publishes them: a resident mesh draw asks once each way.
	/// </summary>
	internal bool FirstLodRequest( int mesh, int call, bool color )
	{
		if ( (uint)mesh >= (uint)meshletRequested.Length || (uint)call >= (uint)meshletRequested[mesh].Length ) return false;
		var bits = color ? 6 : 2;
		return (System.Threading.Interlocked.Or( ref meshletRequested[mesh][call], bits ) & bits) != bits;
	}

	/// <summary>The model as read.</summary>
	public ModelFile File { get; }

	/// <inheritdoc/>
	public override string Name => File.Name;

	/// <summary>
	/// Whether its draws may get generated levels: not a model made at run time (<c>Model.Builder</c>'s, which native draws
	/// whole), whose vertices may be cells a vertex stage places rather than positions (a water surface's clipmap).
	/// </summary>
	internal bool GeneratesLevels { get; }

	/// <summary>A model's geometry alone, made as <see cref="Create(BackendDevice, ModelFile, ulong?, int, bool, bool)"/> makes it, without its draws' materials (for tests).</summary>
	internal static BackendModel GeometryOf( BackendDevice device, ModelFile file ) => new( device, file, false );

	BackendModel( BackendDevice device, ModelFile file, bool generatesLevels )
	{
		this.device = device;
		File = file;
		GeneratesLevels = generatesLevels;
		draws = new DrawGeometry[file.Meshes.Count][];
		meshletRequested = new int[file.Meshes.Count][];
		levels = new GeneratedLevels[file.Meshes.Count][];
		skinnedBuffers = new SkinnedVertexBuffer[file.Meshes.Count][];
		vertexCacheDraws = new VertexCacheDraw?[file.Meshes.Count][];
		rigidVertexSlots = new int[file.Meshes.Count][];
		try
		{
			Make( file );

			file.ReleaseBuffers();
		}
		catch
		{
			Free();
			throw;
		}
	}

	/// <summary>
	/// Bytes of a mesh's index buffer <paramref name="buffer"/> its draws may get generated levels of (<see cref="Lods.LodStore"/>):
	/// draws of enough triangles in a model without LODs of its own. Its index page keeps room for their levels.
	/// </summary>
	static int LevelCandidateBytes( ModelFile file, ModelMesh mesh, int buffer, int size )
	{
		if ( file.LodCount > 1 ) return 0;
		long bytes = 0;
		foreach ( var call in mesh.DrawCalls )
		{
			if ( call.IndexBuffer.Buffer == buffer && call.IndexCount / 3 >= Lods.LodConfig.Default.MinRangeTriangles ) bytes += (long)call.IndexCount * size;
		}

		return (int)Math.Min( bytes, (long)mesh.IndexBuffers[buffer].Count * size );
	}

	/// <summary>
	/// A draw adds BaseVertex after fetching each index. Only the stored values need to fit, even on a mesh with more
	/// than 65,536 vertices. Leave the CPU source in its original format for the meshlet and LOD workers.
	/// </summary>
	(BufferHandle Buffer, int PageSlot, uint First, IndexFormat Format) UploadIndices( ModelMesh mesh, int index, GpuDrivenTables tables, bool skinned )
	{
		var source = mesh.IndexBuffers[index];
		var data = source.Data;
		if ( source.Size != 4 ) return Upload( data, IndexFormat.UInt16 );
		var wide = MemoryMarshal.Cast<byte, uint>( data );
		if ( wide.IsEmpty || wide.ContainsAnyExceptInRange( 0u, (uint)ushort.MaxValue ) ) return Upload( data, IndexFormat.UInt32 );

		var narrow = device.Scratch.Rent<ushort>( wide.Length );
		try
		{
			for ( int i = 0; i < wide.Length; i++ ) narrow[i] = (ushort)wide[i];
			return Upload( MemoryMarshal.AsBytes( narrow.AsSpan( 0, wide.Length ) ), IndexFormat.UInt16 );
		}
		finally
		{
			device.Scratch.Return( narrow );
		}

		(BufferHandle, int, uint, IndexFormat) Upload( ReadOnlySpan<byte> bytes, IndexFormat format )
		{
			if ( tables is not null )
			{
				var room = skinned || !GeneratesLevels ? 0 : LevelCandidateBytes( File, mesh, index, format == IndexFormat.UInt32 ? 4 : 2 );
				var (page, slot, first) = tables.AddIndices( bytes, format, room );
				pageRanges.Add( (slot, bytes.Length) );
				return (page, slot, first, format);
			}

			var buffer = device.Gpu.CreateBuffer( new BufferInfo { Size = Math.Max( bytes.Length, 4 ), Usage = BufferUsage.Index, Name = $"{File.Name} {mesh.Name} indices {index}" } );
			if ( bytes.Length > 0 ) device.Gpu.WriteBuffer( buffer, bytes );
			buffers.Add( buffer );
			return (buffer, -1, 0, format);
		}
	}

	/// <summary>
	/// Returns the two ID stream offsets and the exclusive end of the IDs reachable by each draw.
	/// Near <see cref="BackendDevice.VertexIdLimit"/>, use the draw's actual indices so a shared buffer extending past the limit can still be drawn.
	/// </summary>
	internal static (int FirstVertexId, int FirstCacheVertex, long IdReach)[] VertexCacheIds( ModelMesh mesh )
	{
		var places = new long[mesh.VertexBuffers.Count];
		for ( int v = 1; v < places.Length; v++ ) places[v] = places[v - 1] + mesh.VertexBuffers[v - 1].Count;

		var ids = new (int, int, long)[mesh.DrawCalls.Count];
		long firstVertexId = 0;
		for ( int d = 0; d < ids.Length; d++ )
		{
			var call = mesh.DrawCalls[d];
			var (vertexIndex, vertexOffset) = call.VertexBuffers.Count > 0 ? call.VertexBuffers[0] : (0, 0);
			if ( call.IndexCount > 0 && vertexIndex < places.Length )
			{
				var source = mesh.VertexBuffers[vertexIndex];
				var vertexCount = Math.Max( ((long)source.Count * source.Stride - vertexOffset) / Math.Max( source.Stride, 1 ), 0 );
				var start = Math.Max( firstVertexId, places[vertexIndex] );
				var reach = start + vertexCount;
				if ( reach > BackendDevice.VertexIdLimit && call.IndexBuffer.Buffer < mesh.IndexBuffers.Count )
				{
					var indices = mesh.IndexBuffers[call.IndexBuffer.Buffer];
					var first = call.IndexBuffer.Offset / Math.Max( indices.Size, 1 ) + call.StartIndex;
					long largest = -1;
					for ( int i = 0; i < call.IndexCount && first + i < indices.Count; i++ ) largest = Math.Max( largest, indices[first + i] );
					reach = start + Math.Min( largest + call.BaseVertex + 1, vertexCount );
				}

				ids[d] = ((int)Math.Min( firstVertexId, int.MaxValue ), (int)Math.Min( places[vertexIndex], int.MaxValue ), reach);
			}

			firstVertexId += call.VertexCount;
		}

		return ids;
	}

	/// <summary>
	/// Each skinned mesh's draws' vertex ids (<see cref="VertexCacheIds"/>, null for a mesh that isn't animated), and the
	/// furthest a draw within what floats count reaches: the ids the model needs, widened once for it.
	/// </summary>
	internal static ((int FirstVertexId, int FirstCacheVertex, long IdReach)[][] Ids, long Needed) VertexIdsOf( IReadOnlyList<ModelMesh> meshes )
	{
		var ids = new (int, int, long)[meshes.Count][];
		long needed = 0;
		for ( int m = 0; m < meshes.Count; m++ )
		{
			if ( !Animated( meshes[m] ) ) continue;
			ids[m] = VertexCacheIds( meshes[m] );
			foreach ( var (_, _, reach) in ids[m] )
			{
				if ( reach <= BackendDevice.VertexIdLimit ) needed = Math.Max( needed, reach );
			}
		}

		return (ids, needed);
	}

	void Make( ModelFile file )
	{
		var gpu = device.Gpu;

		// Grow the shared vertex ID buffer once for all of this model's draws.
		var (modelIds, idsNeeded) = VertexIdsOf( file.Meshes );
		if ( idsNeeded > 0 ) _ = device.VertexIdsFor( (int)idsNeeded );

		for ( int m = 0; m < file.Meshes.Count; m++ )
		{
			var mesh = file.Meshes[m];
			var skinned = Animated( mesh );

			// Static geometry can share pages, which compute skinning reads a deformed rigid mesh's vertices from. An animated
			// mesh's buffers are its own, and fall back to CPU-driven drawing if no raw slot is available.
			var tables = skinned ? null : device.GpuDrivenTables;
			var indexTables = skinned && device.GpuDrivenSkinned ? device.GpuDrivenTables : tables;
			var vertexBuffers = new (BufferHandle Buffer, long Offset, VertexLayout Layout, bool Compressed, int PageSlot)[mesh.VertexBuffers.Count];
			SharedGeometry[] shared = null;
			for ( int v = 0; v < vertexBuffers.Length; v++ )
			{
				// Draws that share vertices read the buffers they share, already in the pages, through a record each
				if ( tables is not null && mesh.VertexBuffers[v].Shared is { } vertices )
				{
					var streams = vertices.Buffers.Select( x => vertexBuffers[x] ).ToArray();
					shared ??= new SharedGeometry[vertexBuffers.Length];
					shared[v] = tables.Shared( vertices, streams.Select( x => (x.PageSlot, x.Offset) ).ToArray(), streams.Select( x => x.Layout ).ToArray() );
					vertexBuffers[v] = (default, 0, Together( streams.Select( x => x.Layout ) ), mesh.VertexBuffers[v].CompressedTangentFrame, streams[0].PageSlot);
					continue;
				}

				vertexBuffers[v] = Upload( gpu, mesh.VertexBuffers[v], $"{file.Name} {mesh.Name} vertices {v}", tables );
				if ( skinned && indexTables is not null ) vertexBuffers[v].PageSlot = gpu.TryBindlessIndex( vertexBuffers[v].Buffer, out var slot, BackendDevice.RawBufferReserve ) ? Slotted( slot ) : device.NoteSkinnedWithoutSlot( file.Name );
			}

			// Compute skinning reads a mesh's vertex buffers by byte address, and writes each into the mesh's block of the
			// vertex cache after the ones before it (CRenderMesh's m_VBSizeOffsets): an animated mesh's as it's posed or
			// morphed, a rigid one's once something deforms it
			skinnedBuffers[m] = new SkinnedVertexBuffer[vertexBuffers.Length];
			var cacheOffset = 0;
			for ( int v = 0; v < vertexBuffers.Length; v++ )
			{
				skinnedBuffers[m][v] = SkinnedVertexBuffer.From( vertexBuffers[v].Buffer, vertexBuffers[v].Offset, mesh.VertexBuffers[v], cacheOffset );
				cacheOffset += mesh.VertexBuffers[v].Count;
			}

			// Shared vertices have no place of their own for a deformed copy to be read from: such a mesh doesn't deform
			if ( shared is not null ) skinnedBuffers[m] = [];
			else if ( !skinned ) rigidVertexSlots[m] = vertexBuffers.Select( x => x.PageSlot ).ToArray();

			var indexBuffers = new (BufferHandle Buffer, int PageSlot, uint First, IndexFormat Format)[mesh.IndexBuffers.Count];
			for ( int i = 0; i < indexBuffers.Length; i++ ) indexBuffers[i] = UploadIndices( mesh, i, indexTables, skinned );

			draws[m] = new DrawGeometry[mesh.DrawCalls.Count];
			meshletRequested[m] = new int[mesh.DrawCalls.Count];
			levels[m] = new GeneratedLevels[mesh.DrawCalls.Count];
			vertexCacheDraws[m] = skinned ? new VertexCacheDraw?[mesh.DrawCalls.Count] : null;
			var firstVertexId = 0;
			var cacheIds = modelIds[m];
			for ( int d = 0; d < mesh.DrawCalls.Count; d++ )
			{
				var call = mesh.DrawCalls[d];

				if ( call.IndexCount <= 0 )
				{
					firstVertexId += call.VertexCount;
					continue;
				}

				// One vertex stream: every compiled draw binds one buffer (the second stream is Borealis's instance ids)
				var (vertexIndex, vertexOffset) = call.VertexBuffers.Count > 0 ? call.VertexBuffers[0] : (0, 0);
				var vertices = vertexBuffers[vertexIndex];
				var (indexIndex, indexOffset) = call.IndexBuffer;
				var indices = indexBuffers[indexIndex];
				// Bind offsets are in source bytes. First and StartIndex count elements regardless of the upload format.
				var first = indices.First + (uint)(indexOffset / mesh.IndexBuffers[indexIndex].Size);
				var indexSize = indices.Format == IndexFormat.UInt32 ? 4L : 2L;

				// Skinned draws read blend indices from this record and use a separate record for the vertex cache.
				PooledGeometry? pooled = null;
				var vertexSource = mesh.VertexBuffers[vertexIndex];
				var vertexCount = (int)(((long)vertexSource.Count * vertexSource.Stride - vertexOffset) / Math.Max( vertices.Layout.Stride, 1 ));
				if ( indexTables is not null && indices.Buffer.IsValid && vertices.PageSlot >= 0 )
				{
					var copies = shared?[vertexIndex];
					var record = copies?.Record( 0 ) ?? indexTables.Geometry( vertices.PageSlot, vertices.Offset + vertexOffset, vertices.Layout, vertexCount );
					var (positionPage, positionOffset) = indexTables.PositionStream( record );
					pooled = new PooledGeometry( record, indices.Buffer, indices.PageSlot, first, indices.Format, VertexCount: vertexCount, PositionPage: positionPage, PositionOffset: positionOffset, Shared: copies );
				}

				draws[m][d] = new DrawGeometry( vertices.Buffer, vertices.Offset + vertexOffset, indices.Buffer, first * indexSize, indices.Format, call.BaseVertex, vertices.Layout, !vertices.Compressed, pooled )
				{
					VisibilityRange = pooled.HasValue ? VisibilityRange( mesh.IndexBuffers[indexIndex], call, vertexCount ) : default,
				};

				if ( skinned && cacheIds is not null )
					vertexCacheDraws[m][d] = VertexCacheDrawOf( mesh, m, d, firstVertexId, skinnedBuffers[m][vertexIndex].CacheOffset, cacheIds[d].IdReach, vertices.PageSlot, vertexCount, indexTables );

				firstVertexId += call.VertexCount;
			}
		}
	}

	// Read the original indices once, before upload releases their bytes. Draws sharing a stream can start
	// anywhere in it, and VertexCount alone doesn't give the range (indices need not be dense).
	static (uint First, uint Stride) VisibilityRange( MeshIndexBuffer indices, MeshDrawCall call, int vertices )
	{
		var start = call.IndexBuffer.Offset / indices.Size + call.StartIndex;
		if ( start < 0 || start > indices.Count - call.IndexCount ) return default;
		var reader = indices.GetReader();
		uint min = uint.MaxValue, max = 0;
		for ( int i = 0; i < call.IndexCount; i++ )
		{
			var index = reader[start + i];
			min = Math.Min( min, index );
			max = Math.Max( max, index );
		}

		long first = min + (long)call.BaseVertex, last = max + (long)call.BaseVertex;
		if ( first < 0 || last >= vertices ) return default;

		// Subtracting First from a word-aligned mask base can wrap. Keep every instance's base even
		// so it can never equal the shader's 0xffffffff sentinel, even when the allocation starts at zero.
		var origin = (uint)first & ~1u;
		return (origin, ((uint)last - origin + 2) & ~1u);
	}

	/// <summary>
	/// How draw <paramref name="d"/> of mesh <paramref name="m"/> reads the vertex cache, its geometry pooled in
	/// <paramref name="tables"/> when given; null when its ids reach past what floats count.
	/// </summary>
	VertexCacheDraw? VertexCacheDrawOf( ModelMesh mesh, int m, int d, int firstVertexId, int cacheVertex, long reach, int pageSlot, int vertexCount, GpuDrivenTables tables )
	{
		// Both ID streams must fit within the range that floats can represent exactly.
		if ( reach > BackendDevice.VertexIdLimit )
		{
			device.Warn?.Invoke( $"Borealis.Vulkan: {File.Name} {mesh.Name} draw {d} reaches vertex ID {reach} (limit {BackendDevice.VertexIdLimit}), skipping vertex-cache draw" );
			return null;
		}

		var geometry = draws[m][d];
		var cacheLayout = device.Layout( new VertexLayout( geometry.Layout.Stride, geometry.Layout.Fields, vertexCache: true ) );
		var reachCount = (int)Math.Min( reach - Math.Max( firstVertexId, cacheVertex ), vertexCount );
		var cachePooled = tables is not null && geometry.Pooled is { } p && tables.VertexCacheGeometry( pageSlot, geometry.VertexOffset, geometry.Layout, reachCount, firstVertexId, cacheVertex ) is var cacheRecord and not 0
			? p with { GeometryRecord = cacheRecord, PositionPage = tables.PositionStream( cacheRecord ).Page, PositionOffset = tables.PositionStream( cacheRecord ).Offset }
			: (PooledGeometry?)null;
		return new VertexCacheDraw( geometry with { Layout = cacheLayout, Pooled = cachePooled }, firstVertexId, cacheVertex, reach );
	}

	/// <summary>
	/// A rigid mesh's draws from the vertex cache, made the first time something deforms it rather than as it loads: most
	/// rigid meshes never are, and their ids would widen the device's vertex ids to the largest of them. Null for a mesh
	/// that isn't rigid, or once the model is freed.
	/// </summary>
	VertexCacheDraw?[] RigidVertexCacheDraws( int m )
	{
		if ( rigidVertexSlots[m] is not { } pageSlots ) return null;
		lock ( rigidVertexSlots )
		{
			if ( vertexCacheDraws[m] is { } made ) return made;
			if ( freed ) return null;

			var mesh = File.Meshes[m];
			var ids = VertexCacheIds( mesh );
			long needed = 0;
			foreach ( var (_, _, reach) in ids )
			{
				if ( reach <= BackendDevice.VertexIdLimit ) needed = Math.Max( needed, reach );
			}

			if ( needed > 0 ) _ = device.VertexIdsFor( (int)needed );

			// Pooled for GPU-driven draws as an animated mesh's are
			var tables = device.GpuDrivenSkinned ? device.GpuDrivenTables : null;
			var cacheDraws = new VertexCacheDraw?[mesh.DrawCalls.Count];
			var firstVertexId = 0;
			for ( int d = 0; d < cacheDraws.Length; d++ )
			{
				var call = mesh.DrawCalls[d];
				if ( call.IndexCount > 0 )
				{
					var (vertexIndex, vertexOffset) = call.VertexBuffers.Count > 0 ? call.VertexBuffers[0] : (0, 0);
					var source = mesh.VertexBuffers[vertexIndex];
					var vertexCount = (int)(((long)source.Count * source.Stride - vertexOffset) / Math.Max( draws[m][d].Layout.Stride, 1 ));
					cacheDraws[d] = VertexCacheDrawOf( mesh, m, d, firstVertexId, skinnedBuffers[m][vertexIndex].CacheOffset, ids[d].IdReach, pageSlots[vertexIndex], vertexCount, tables );
				}

				firstVertexId += call.VertexCount;
			}

			System.Threading.Volatile.Write( ref vertexCacheDraws[m], cacheDraws );
			return cacheDraws;
		}
	}

	/// <summary>The layout of vertices with several buffers' fields side by side, a semantic an earlier one has left out: as <see cref="ModelMesh.ShareDrawStreams"/> lays them out.</summary>
	VertexLayout Together( IEnumerable<VertexLayout> layouts )
	{
		var fields = new List<VertexLayout.Field>();
		var stride = 0;
		foreach ( var layout in layouts )
		{
			foreach ( var field in layout.Fields )
			{
				if ( !fields.Exists( x => x.Semantic == field.Semantic && x.Index == field.Index ) ) fields.Add( field with { Offset = field.Offset + stride } );
			}

			stride += layout.Stride;
		}

		return device.Layout( new VertexLayout( stride, [.. fields] ) );
	}

	// Vertex buffers with every copy of shared vertices written out, for draws that bind one, by mesh and vertex buffer
	readonly Dictionary<(int Mesh, int Buffer), BufferHandle> expanded = new();

	DrawGeometry IBackendGeometry.Bound( int mesh, int drawCall )
	{
		var geometry = draws[mesh][drawCall];
		if ( geometry.Pooled?.Shared is null ) return geometry;

		var index = File.Meshes[mesh].DrawCalls[drawCall].VertexBuffers[0].Buffer;
		lock ( expanded )
		{
			if ( !expanded.TryGetValue( (mesh, index), out var buffer ) )
				expanded[(mesh, index)] = buffer = Upload( device.Gpu, File.Meshes[mesh].VertexBuffers[index], $"{File.Name} {File.Meshes[mesh].Name} vertices {index}", null ).Buffer;
			return geometry with { Vertices = buffer };
		}
	}

	// Slots of the raw buffer array its skinned vertex buffers hold, freed with them
	int slots;

	int Slotted( int slot )
	{
		slots++;
		device.NoteSkinnedSlots( 1 );
		return slot;
	}

	/// <summary>
	/// A vertex buffer on the GPU, and where it starts there: in a GPU-driven page when <paramref name="tables"/> is given,
	/// which both paths draw from, else a buffer of its own. Normals in the older
	/// 8:8:8:8 encoding are repacked as 10:10:10:2, as native does for shaders that decode it (every s&amp;box shader that
	/// reads <c>UncompressedTangentFrame</c>). Its own buffer is a storage buffer too, as pages are, which compute skinning
	/// reads: a rigid mesh's once something deforms it.
	/// </summary>
	(BufferHandle Buffer, long Offset, VertexLayout Layout, bool Compressed, int PageSlot) Upload( Device gpu, MeshVertexBuffer source, string name, GpuDrivenTables tables )
	{
		var data = source.Data;
		var fields = new List<VertexLayout.Field>();
		foreach ( var field in source.Fields )
		{
			var format = field.Format;
			if ( field.NeedsTangentRepack )
			{
				data = (byte[])data.Clone();
				format = TangentFrame.Repack( data, source.Count, source.Stride, field.Offset, format );
			}

			if ( field.Usage is not { } semantic || (field with { Format = format }).VertexFormat is not { } vertexFormat || field.PerInstance ) continue;
			fields.Add( new VertexLayout.Field( semantic, field.SemanticIndex, vertexFormat, field.Offset ) );
		}

		var layout = device.Layout( new VertexLayout( source.Stride, fields.ToArray() ) );

		if ( tables is not null )
		{
			var (page, offset, slot) = tables.AddVertexStream( data );
			pageRanges.Add( (slot, data.Length) );
			return (page, offset, layout, source.CompressedTangentFrame, slot);
		}

		var buffer = gpu.CreateBuffer( new BufferInfo { Size = Math.Max( data.Length, 4 ), Usage = BufferUsage.Vertex | BufferUsage.Storage, Name = name } );
		if ( data.Length > 0 ) gpu.WriteBuffer( buffer, data );
		buffers.Add( buffer );
		return (buffer, 0, layout, source.CompressedTangentFrame, -1);
	}

	internal const int PositionStride = 12;
	internal static readonly VertexLayout PositionLayout = new( PositionStride, [new VertexLayout.Field( VertexSemantic.Position, 0, VertexFormat.Float3, 0 )] );

	DrawGeometry IBackendGeometry.For( int mesh, int drawCall ) => draws[mesh][drawCall];

	SkinnedVertexBuffer[] ISkinnedGeometry.SkinnedBuffers( int mesh ) => (uint)mesh < (uint)skinnedBuffers.Length ? skinnedBuffers[mesh] : [];

	VertexCacheDraw? ISkinnedGeometry.VertexCacheFor( int mesh, int drawCall ) => (System.Threading.Volatile.Read( ref vertexCacheDraws[mesh] ) ?? RigidVertexCacheDraws( mesh ))?[drawCall];

	long lastUsedFrame = -1;

	/// <summary>
	/// The device frame (<see cref="Device.FrameNumber"/>) a draw or skinning dispatch last recorded it in, or -1: the device
	/// doesn't free a model something drew after its last holder let it go (<see cref="BackendDevice.ReleaseModel"/>).
	/// </summary>
	internal long LastUsedFrame => System.Threading.Volatile.Read( ref lastUsedFrame );

	bool IBackendGeometry.Use() => Use();

	internal bool Use()
	{
		if ( Freed ) return false;

		// Written once a frame: draws of it on every recording thread read the same value after that
		var frame = (long)device.Gpu.FrameNumber;
		if ( System.Threading.Volatile.Read( ref lastUsedFrame ) != frame ) System.Threading.Volatile.Write( ref lastUsedFrame, frame );
		return true;
	}

	/// <summary>
	/// What native's model gives Borealis to skin a mesh with (<c>RenderTools.GetModelMeshSkinning</c>): its bones' inverse bind poses
	/// and the model bones they are, its weights per vertex and its vertices across its buffers. A rigid mesh's has no bones
	/// or weights. Null when it has no bone table, as native writes nothing for a mesh without one.
	/// </summary>
	static RenderMesh.MeshSkin Skin( ModelFile file, int mesh )
	{
		var source = file.Meshes[mesh];

		// A rigid mesh skins with no weights, by its object's transform, while it morphs (a model built in code without bones)
		// or something deforms it
		if ( !source.IsSkinned )
		{
			return new RenderMesh.MeshSkin { VertexCount = source.VertexBuffers.Sum( x => x.Count ), InverseBindPoses = [], MasterBones = [], Morphs = Morphs( source ) };
		}

		int[] masters;
		try
		{
			masters = file.MeshBoneToModelBone( mesh );
		}
		catch ( System.IO.InvalidDataException )
		{
			return null;
		}

		return new RenderMesh.MeshSkin
		{
			BlendWeightCount = source.BoneWeightCount,
			VertexCount = source.VertexBuffers.Sum( x => x.Count ),
			InverseBindPoses = source.Bones.Select( x => Affine( x.InverseBindPose ) ).ToArray(),
			MasterBones = masters,
			Morphs = Morphs( source ),
		};
	}

	/// <summary>Whether a mesh has morphs its flex rules can weight.</summary>
	static bool Morphs( ModelMesh mesh ) => mesh.Morphs is { FlexDescs.Count: > 0, Controllers.Count: > 0 };

	/// <summary>
	/// Whether a mesh is animated on the GPU, skinned into the vertex cache: it has bones, or morphs (a rigid one skins with
	/// no weights). Its buffers are its own, as compute skinning reads them.
	/// </summary>
	static bool Animated( ModelMesh mesh ) => mesh.IsSkinned || Morphs( mesh );

	/// <summary>A row-vector affine matrix as <c>matrix3x4_t</c>: rows of the transposed rotation, translation in w.</summary>
	static Matrix3x4 Affine( in System.Numerics.Matrix4x4 m ) => new()
	{
		Row0 = new Vector4( m.M11, m.M21, m.M31, m.M41 ),
		Row1 = new Vector4( m.M12, m.M22, m.M32, m.M42 ),
		Row2 = new Vector4( m.M13, m.M23, m.M33, m.M43 ),
	};

	/// <summary>
	/// Load a compiled model from <paramref name="device"/>'s content and make the mesh Borealis draws: per LOD, the draws
	/// of every mesh that draws at it and is in <paramref name="meshGroups"/> (by default the model's default mesh groups),
	/// with materials from <paramref name="materialGroup"/>. Null if the model isn't built.
	/// </summary>
	public static RenderMesh Load( BackendDevice device, string path, ulong? meshGroups = null, int materialGroup = 0 )
	{
		if ( device.Content.TryRead( path ) is not { } data ) return null;
		return Create( device, ModelFile.Read( data, device.Content.TryRead, () => device.Content.TryRead( path ) ), meshGroups, materialGroup );
	}

	/// <summary>
	/// Make the mesh Borealis draws from a model already read (see <see cref="Load"/>). <paramref name="drawFastPath"/> takes
	/// each draw's depth fast path from its own flag (<c>m_bUseShadowFastPath</c>) as well as its material, as native's mesh
	/// system sets it for a model made at run time (a water surface, which moves its vertices in its vertex shader, has it off).
	/// Without <paramref name="generateLevels"/> its draws get no generated levels (<see cref="GeneratesLevels"/>).
	/// </summary>
	public static RenderMesh Create( BackendDevice device, ModelFile file, ulong? meshGroups = null, int materialGroup = 0, bool drawFastPath = false, bool generateLevels = true )
		=> Create<object>( device, file, meshGroups, materialGroup, drawFastPath, generateLevels, null, null );

	internal static RenderMesh Create<T>( BackendDevice device, ModelFile file, ulong? meshGroups, int materialGroup, bool drawFastPath, bool generateLevels,
		T source, Func<T, int, int, GpuMaterial> runtimeMaterial )
	{
		var geometry = new BackendModel( device, file, generateLevels );
		try
		{
			return Create( geometry, device, file, meshGroups, materialGroup, drawFastPath, source, runtimeMaterial );
		}
		catch
		{
			geometry.Free();
			throw;
		}
	}

	static RenderMesh Create<T>( BackendModel geometry, BackendDevice device, ModelFile file, ulong? meshGroups, int materialGroup, bool drawFastPath,
		T source, Func<T, int, int, GpuMaterial> runtimeMaterial )
	{
		var mask = meshGroups ?? file.DefaultMeshGroupMask;
		var lods = new RenderMesh.Draw[file.LodCount][];

		for ( int lod = 0; lod < lods.Length; lod++ )
		{
			var list = new List<RenderMesh.Draw>();
			for ( int m = 0; m < file.Meshes.Count; m++ )
			{
				var mesh = file.Meshes[m];
				if ( !file.DrawsAtLod( m, lod ) || (mesh.MeshGroupMask & mask) == 0 ) continue;
				// The bridge's runtime material overlay matches only draws present at LOD 0, including when those draws are reused at other LODs.
				bool usesRuntimeMaterial = runtimeMaterial is not null && file.DrawsAtLod( m, 0 );

				for ( int d = 0; d < mesh.DrawCalls.Count; d++ )
				{
					var call = mesh.DrawCalls[d];

					if ( call.IndexCount <= 0 ) continue;

					var allowsFastPath = !drawFastPath || (call.Flags & MeshDrawFlags.ShadowFastPath) != 0;
					var material = usesRuntimeMaterial ? runtimeMaterial( source, m, d ) : null;
					// A replacement may rule out the fast path, but may not enable it if the serialized material wouldn't.
					var borrowed = material is not null && (!allowsFastPath || !material.ShadowFastPath || RenderMesh.IsTranslucent( material ) || RenderMesh.IsAlphaTest( material ));
					if ( !borrowed )
					{
						var materialPath = file.MaterialFor( call.Material, materialGroup );
						material = device.ModelMaterial( materialPath );
						geometry.materialPaths.Add( materialPath );
					}

					// Prewarm the surface variants this draw can use. A lightmapped mesh can also draw without a lightmap.
					if ( !borrowed && material is SurfaceMaterial surface )
					{
						var kinds = Animated( mesh ) ? SurfaceDrawKinds.Skinned | SurfaceDrawKinds.Dynamic : (call.Flags & MeshDrawFlags.BakedLightingFromLightmap) != 0 ? SurfaceDrawKinds.StaticLightmapped | SurfaceDrawKinds.Static : SurfaceDrawKinds.Static;
						device.Surfaces.NoteMaterial( surface.Shader, surface.RenderState, kinds );
						surface.PassesNoted = true;
					}
					var translucent = RenderMesh.IsTranslucent( material );
					var alphaTest = RenderMesh.IsAlphaTest( material );
					var fastPath = !borrowed && allowsFastPath && !translucent && !alphaTest && material is { ShadowFastPath: true };
					Vector3? tint = call.Tint == System.Numerics.Vector3.One ? null : new Vector3( call.Tint.X, call.Tint.Y, call.Tint.Z );
					var lightmapped = (call.Flags & MeshDrawFlags.BakedLightingFromLightmap) != 0;
					var vertexLit = (call.Flags & MeshDrawFlags.BakedLightingFromVertexStream) != 0;
					list.Add( new RenderMesh.Draw( m, d, call.StartIndex, call.IndexCount, call.VertexCount, (int)call.Primitive, material, translucent, alphaTest, fastPath, lightmapped, tint, call.UvDensity, allowsFastPath ) { VertexLit = vertexLit } );
				}
			}

			lods[lod] = list.ToArray();
		}

		var bounds = new BBox( new Vector3( file.Mins.X, file.Mins.Y, file.Mins.Z ), new Vector3( file.Maxs.X, file.Maxs.Y, file.Maxs.Z ) );
		var renderMesh = new RenderMesh( geometry, bounds, lods, file.LodSwitchDistances.ToArray() );

		// Skinning, and the bind pose in the model's space, where an object with no bones of its own is posed
		var skins = new RenderMesh.MeshSkin[file.Meshes.Count];
		for ( int m = 0; m < skins.Length; m++ ) skins[m] = Skin( file, m );
		var bindPose = file.Skeleton.BindPose().Select( x => Affine( x ) ).ToArray();
		renderMesh.SetSkinning( skins, bindPose );
		return renderMesh;
	}

	/// <summary>True once <see cref="Free"/> starts. GPU destruction can finish later.</summary>
	public bool Freed => freed;

	volatile bool freed;

	/// <summary>Releases the buffers, materials and morph resources once GPU use has finished. Further calls are harmless and freed geometry skips drawing and skinning.</summary>
	public void Free()
	{
		freed = true;

		// Not while a rigid mesh's draws from the vertex cache are being made from them (RigidVertexCacheDraws)
		lock ( rigidVertexSlots )
		{
			for ( int m = 0; m < draws.Length; m++ )
			{
				if ( draws[m] is { } meshDraws ) Array.Clear( meshDraws );
				if ( vertexCacheDraws[m] is { } cacheDraws ) Array.Clear( cacheDraws );
				skinnedBuffers[m] = [];
			}
		}

		foreach ( var buffer in buffers ) device.Gpu.Destroy( buffer );
		buffers.Clear();
		device.NoteSkinnedSlots( -slots );
		slots = 0;
		if ( device.GpuDrivenTables is { } tables )
		{
			foreach ( var (slot, bytes) in pageRanges ) tables.ReleaseRange( slot, bytes );
		}

		pageRanges.Clear();
		foreach ( var path in materialPaths ) device.ReleaseModelMaterial( path );
		materialPaths.Clear();
		if ( morphTextures is not null ) device.ReleaseTextures( morphTextures.Keys );
		morphTextures = null;
		if ( runtimeMorphTextures is not null )
		{
			foreach ( var texture in runtimeMorphTextures.Values ) texture.Dispose();
		}

		runtimeMorphTextures = null;
		if ( importedMorphTextures is not null )
		{
			foreach ( var texture in importedMorphTextures.Values ) texture.Dispose();
			importedMorphTextures = null;
		}
		delayedMorphs = null;
	}
}
