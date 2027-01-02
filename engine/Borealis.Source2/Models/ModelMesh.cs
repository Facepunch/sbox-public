using Borealis.Vulkan;
using Borealis.Source2.Compression;
using Borealis.Source2.Resources;
using Borealis.Source2.Shaders;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;

namespace Borealis.Source2.Models;

/// <summary>
/// One of a model's meshes (<c>CRenderMesh</c>): its vertex and index buffers, decoded, and its draw calls, bounds and
/// skeleton. Embedded in a <c>.vmdl_c</c> as an <c>MDAT</c> (KV3) and <c>MBUF</c> (buffers) block pair, or a
/// <c>.vmesh_c</c> of its own (<c>DATA</c> and <c>VBIB</c>).
/// </summary>
public sealed class ModelMesh
{
	/// <summary>Its name: <c>body_lod0</c>, the model's file name for single-mesh models.</summary>
	public string Name { get; init; }

	/// <summary>Its index among the model's meshes, what draws name it by.</summary>
	public int Index { get; init; }

	/// <summary>The mesh groups (bits) it belongs to: a body group choice, or all of them.</summary>
	public ulong MeshGroupMask { get; init; }

	/// <summary>The LODs (bits) it draws at; 0xFF for every LOD.</summary>
	public byte LodMask { get; init; }

	/// <summary>Bounds of its draws in the model's space (the union of its scene objects').</summary>
	public Vector3 Mins { get; init; }

	/// <summary>Bounds of its draws in the model's space.</summary>
	public Vector3 Maxs { get; init; }

	/// <summary>Its vertex buffers, decoded.</summary>
	public IReadOnlyList<MeshVertexBuffer> VertexBuffers { get; init; }

	/// <summary>Its index buffers, decoded.</summary>
	public IReadOnlyList<MeshIndexBuffer> IndexBuffers { get; init; }

	/// <summary>Its draw calls, across its scene objects in order (as <c>IModel::GetDrawCallInfo</c> numbers them).</summary>
	public IReadOnlyList<MeshDrawCall> DrawCalls { get; init; }

	/// <summary>The bones its vertices are weighted to, in its own order; empty when it isn't skinned.</summary>
	public IReadOnlyList<MeshBone> Bones { get; init; }

	/// <summary>Bone weights per vertex its skinning uses (<c>m_nBoneWeightCount</c>).</summary>
	public int BoneWeightCount { get; init; }

	/// <summary>Whether it has morph targets (an <c>MRPH</c> block).</summary>
	public bool HasMorphs { get; init; }

	/// <summary>Its morph targets and flex rules, or null when it has none (or they couldn't be read).</summary>
	public MorphSet Morphs { get; init; }

	/// <summary>The compiled morph texture its morphs are baked into, or null.</summary>
	public string MorphTexture { get; init; }

	/// <summary>Whether it's skinned: it has bones.</summary>
	public bool IsSkinned => Bones.Count > 0;

	/// <summary>
	/// Vertices its draws use, as <c>CRenderMesh::CalculateNumTriangles</c> counts them: each draw's count, once per
	/// vertex buffer per scene object.
	/// </summary>
	public int VertexCount
	{
		get
		{
			var count = 0;
			var counted = new HashSet<(int, int)>();
			foreach ( var draw in DrawCalls )
			{
				var added = false;
				foreach ( var (buffer, _) in draw.VertexBuffers ) added |= counted.Add( (draw.SceneObject, buffer) );
				if ( added ) count += draw.VertexCount;
			}

			return count;
		}
	}

	/// <summary>Triangles its draws draw.</summary>
	public int TriangleCount => DrawCalls.Sum( x => x.IndexCount / 3 );

	/// <inheritdoc/>
	public override string ToString() => Name;

	/// <summary>The same mesh over other buffers (as many, laid out the same): a cooked copy's.</summary>
	internal ModelMesh WithBuffers( IReadOnlyList<MeshVertexBuffer> vertexBuffers, IReadOnlyList<MeshIndexBuffer> indexBuffers ) => new()
	{
		Name = Name,
		Index = Index,
		MeshGroupMask = MeshGroupMask,
		LodMask = LodMask,
		Mins = Mins,
		Maxs = Maxs,
		VertexBuffers = vertexBuffers,
		IndexBuffers = indexBuffers,
		DrawCalls = DrawCalls,
		Bones = Bones,
		BoneWeightCount = BoneWeightCount,
		HasMorphs = HasMorphs,
		Morphs = Morphs,
		MorphTexture = MorphTexture,
	};

	internal static ModelMesh Read( ReadOnlySpan<byte> kv3, ReadOnlySpan<byte> buffers, string name, int index, ulong meshGroups, byte lods, bool morphs, string morphTexture,
		MorphSet morphSet = null, ReadOnlySpan<byte> meshlets = default )
		=> Read( ResourceFile.ReadObject( kv3 ), buffers, name, index, meshGroups, lods, morphs, morphTexture, morphSet, meshlets );

	/// <summary>
	/// Read a mesh from its decoded <c>CRenderMesh</c> and buffer blocks. <paramref name="againBuffers"/> gives the buffer block
	/// again, when the file can be read again: its buffers can then be let go once they're on the GPU (<see cref="MeshVertexBuffer.Release"/>).
	/// <paramref name="againMeshlets"/> gives the meshlet block again, so its cooked levels' indices can be let go too.
	/// </summary>
	internal static ModelMesh Read( Dictionary<string, object> root, ReadOnlySpan<byte> buffers, string name, int index, ulong meshGroups, byte lods, bool morphs, string morphTexture,
		MorphSet morphSet = null, ReadOnlySpan<byte> meshlets = default, Func<ReadOnlyMemory<byte>> againBuffers = null,
		(MeshVertexBuffer[] Vertices, MeshIndexBuffer[] Indices)? meshBuffers = null, bool mergeStreams = true, Func<ReadOnlyMemory<byte>> againMeshlets = null )
	{
		var (vertexBuffers, indexBuffers) = meshBuffers ?? ReadBuffers( buffers, name, againBuffers );

		// The compiler's meshlets (an MSHL block), each index buffer given its ranges'
		if ( !meshlets.IsEmpty && CookedMeshlets.Read( meshlets, vertexBuffers, indexBuffers, againMeshlets ) is { } cooked )
		{
			for ( int i = 0; i < indexBuffers.Length; i++ )
			{
				if ( cooked[i] is not null ) indexBuffers[i] = indexBuffers[i] with { Meshlets = cooked[i] };
			}
		}

		var draws = new List<MeshDrawCall>();
		var mins = new Vector3( float.MaxValue );
		var maxs = new Vector3( float.MinValue );
		var sceneObjects = 0;
		foreach ( var sceneObject in Kv.Objects( root.Get( "m_sceneObjects" ) ) )
		{
			mins = Vector3.Min( mins, Kv.Vector3( sceneObject.Get( "m_vMinBounds" ) ) );
			maxs = Vector3.Max( maxs, Kv.Vector3( sceneObject.Get( "m_vMaxBounds" ) ) );
			foreach ( var draw in Kv.Objects( sceneObject.Get( "m_drawCalls" ) ) ) draws.Add( MeshDrawCall.Read( draw, vertexBuffers, name ) with { SceneObject = sceneObjects } );
			sceneObjects++;
		}

		if ( draws.Count == 0 ) mins = maxs = Vector3.Zero;
		if ( mergeStreams )
		{
			// A skinned mesh's vertices are each written into the vertex cache, so its draws can't share them
			var hasBones = root.Get( "m_skeleton" ) is Dictionary<string, object> s && Kv.Objects( s.Get( "m_bones" ) ).Any();
			if ( !hasBones && !morphs ) vertexBuffers = ShareDrawStreams( draws, vertexBuffers, indexBuffers );
			vertexBuffers = MergeDrawStreams( draws, vertexBuffers );
		}

		EmptyDraws( draws, vertexBuffers, indexBuffers );
		indexBuffers = IndexUnindexedDraws( draws, indexBuffers );

		var bones = new List<MeshBone>();
		var weights = 4;
		if ( root.Get( "m_skeleton" ) is Dictionary<string, object> skeleton )
		{
			weights = (int)Kv.Number( skeleton.Get( "m_nBoneWeightCount" ), 4 );
			if ( weights is < 0 or > 8 ) throw new InvalidDataException( $"Invalid bone weight count {weights}" );
			foreach ( var bone in Kv.Objects( skeleton.Get( "m_bones" ) ) )
				bones.Add( new MeshBone( bone.Get( "m_boneName" ) as string, bone.Get( "m_parentName" ) as string, Kv.Matrix3x4( bone.Get( "m_invBindPose" ) ) ) );
		}

		return new ModelMesh
		{
			Name = name,
			Index = index,
			MeshGroupMask = meshGroups,
			LodMask = lods,
			Mins = mins,
			Maxs = maxs,
			VertexBuffers = vertexBuffers,
			IndexBuffers = indexBuffers,
			DrawCalls = draws,
			Bones = bones,
			BoneWeightCount = weights,
			HasMorphs = morphs,
			MorphTexture = string.IsNullOrEmpty( morphTexture ) ? null : morphTexture,
			Morphs = morphSet,
		};
	}

	/// <summary>
	/// A draw that binds several vertex buffers (a run-time mesh's streams: Hammer keeps a mesh's vertex paint and tint in a
	/// buffer beside its positions) reads one: its buffers' vertices side by side in a buffer added to the mesh's, each
	/// buffer's fields after the ones before (a semantic already given is left out), from where the draw binds each. Draws
	/// that bind the same buffers at the same places share it. A stream stepping per instance is left as it is.
	/// </summary>
	internal static MeshVertexBuffer[] MergeDrawStreams( List<MeshDrawCall> draws, MeshVertexBuffer[] vertexBuffers )
	{
		List<MeshVertexBuffer> added = null;
		Dictionary<string, int> merged = null;
		for ( int i = 0; i < draws.Count; i++ )
		{
			var draw = draws[i];
			if ( draw.VertexBuffers.Count < 2 ) continue;

			var streams = draw.VertexBuffers;
			var perInstance = false;
			foreach ( var (buffer, _) in streams )
			{
				if ( (uint)buffer >= (uint)vertexBuffers.Length || vertexBuffers[buffer].Stride == 0 ) perInstance = true;
				else perInstance |= vertexBuffers[buffer].Fields.Any( x => x.PerInstance );
			}
			if ( perInstance ) continue;

			var key = string.Join( ";", streams.Select( x => $"{x.Buffer}@{x.Offset}" ) );
			merged ??= new();
			added ??= new();
			if ( !merged.TryGetValue( key, out var index ) )
			{
				// Vertices every stream has from where it's bound
				var count = int.MaxValue;
				var stride = 0;
				foreach ( var (buffer, offset) in streams )
				{
					var source = vertexBuffers[buffer];
					count = Math.Min( count, source.Count - offset / source.Stride );
					stride += source.Stride;
				}
				count = Math.Max( count, 0 );

				var fields = new List<VertexField>();
				var parts = new List<(MeshVertexBuffer Source, int Offset)>();
				var at = 0;
				foreach ( var (buffer, offset) in streams )
				{
					var source = vertexBuffers[buffer];
					AddFields( fields, source, at );
					parts.Add( (source, offset) );
					at += source.Stride;
				}

				// Built from its streams again when it's let go of
				index = vertexBuffers.Length + added.Count;
				added.Add( new MeshVertexBuffer( count, stride, [.. fields], MergeData( parts, count, stride ) ) { Again = () => MergeData( parts, count, stride ) } );
				merged[key] = index;
			}

			var mergedBuffer = added[index - vertexBuffers.Length];
			draws[i] = draw with { VertexBuffers = [(index, 0)], CompressedTangentFrame = mergedBuffer.CompressedTangentFrame };
		}

		return added is null ? vertexBuffers : [.. vertexBuffers, .. added];
	}

	/// <summary>
	/// Draws of the same indices over the same vertices with one material are copies of a prop a map compiler stored once,
	/// each with its own transform and, in a second buffer, its own lightmap coordinates. They and the draws that bind the same
	/// buffers read a buffer added to the mesh's, which numbers each draw's vertices apart but isn't stored
	/// (<see cref="MeshVertexBuffer.Shared"/>): the renderer reads the shared ones through each draw's geometry record.
	/// </summary>
	internal static MeshVertexBuffer[] ShareDrawStreams( List<MeshDrawCall> draws, MeshVertexBuffer[] vertexBuffers, MeshIndexBuffer[] indexBuffers )
	{
		var first = new Dictionary<(int Buffer, long Vertex, (int, int) IndexBuffer, int StartIndex, int IndexCount, string Material), MeshDrawCall>();
		List<int[]> shared = null;
		foreach ( var draw in draws )
		{
			if ( !Readable( draw ) ) continue;
			var (buffer, offset) = draw.VertexBuffers[0];
			var key = (buffer, offset + (long)draw.BaseVertex * vertexBuffers[buffer].Stride, draw.IndexBuffer, draw.StartIndex, draw.IndexCount, draw.Material);
			if ( first.TryAdd( key, draw ) ) continue;
			shared ??= new();
			if ( !shared.Exists( x => Binds( draw, x ) ) ) shared.Add( draw.VertexBuffers.Select( x => x.Buffer ).ToArray() );
		}

		if ( shared is null ) return vertexBuffers;

		var added = new List<MeshVertexBuffer>();
		var reaches = new Dictionary<((int, int) IndexBuffer, int StartIndex, int IndexCount), int>();
		foreach ( var buffers in shared )
		{
			var sources = buffers.Select( x => vertexBuffers[x] ).ToArray();
			var fields = new List<VertexField>();
			var stride = 0;
			foreach ( var source in sources )
			{
				AddFields( fields, source, stride );
				stride += source.Stride;
			}

			var copies = new List<SharedVertices.Copy>();
			var index = vertexBuffers.Length + added.Count;
			var count = 0;
			var compressed = fields.FirstOrDefault( x => string.Equals( x.Semantic, "NORMAL", StringComparison.OrdinalIgnoreCase ) ).PacksTangentFrame;
			for ( int i = 0; i < draws.Count; i++ )
			{
				var draw = draws[i];
				if ( !Readable( draw ) || !Binds( draw, buffers ) ) continue;

				// As many vertices as its indices reach, which every buffer has from where the draw reads it
				var vertices = Reach( draw );
				var offsets = new int[buffers.Length];
				for ( int s = 0; s < offsets.Length; s++ )
				{
					offsets[s] = draw.VertexBuffers[s].Offset + draw.BaseVertex * sources[s].Stride;
					vertices = Math.Min( vertices, sources[s].Count - offsets[s] / sources[s].Stride );
				}

				vertices = Math.Max( vertices, 0 );
				copies.Add( new SharedVertices.Copy( count, vertices, offsets ) );
				draws[i] = draw with { VertexBuffers = [(index, 0)], BaseVertex = count, CompressedTangentFrame = compressed };
				count = checked(count + vertices);
			}

			var made = new SharedVertices( buffers, sources, [.. copies] );
			added.Add( new MeshVertexBuffer( count, stride, [.. fields], null ) { Shared = made, Again = () => made.Expand( stride ) } );
		}

		return [.. vertexBuffers, .. added];

		static bool Binds( MeshDrawCall draw, int[] buffers ) => draw.VertexBuffers.Count == buffers.Length && draw.VertexBuffers.Select( x => x.Buffer ).SequenceEqual( buffers );

		int Reach( MeshDrawCall draw )
		{
			var key = (draw.IndexBuffer, draw.StartIndex, draw.IndexCount);
			if ( reaches.TryGetValue( key, out var reach ) ) return reach;
			var indices = indexBuffers[draw.IndexBuffer.Buffer];
			var values = indices.GetReader();
			var at = draw.IndexBuffer.Offset / indices.Size + draw.StartIndex;
			var end = Math.Min( at + draw.IndexCount, indices.Count );
			for ( ; at < end; at++ ) reach = Math.Max( reach, (int)values[at] + 1 );
			return reaches[key] = reach;
		}

		bool Readable( MeshDrawCall draw )
		{
			if ( draw.IndexCount <= 0 || draw.VertexBuffers.Count == 0 || (uint)draw.IndexBuffer.Buffer >= (uint)indexBuffers.Length || indexBuffers[draw.IndexBuffer.Buffer].Size == 0 ) return false;
			foreach ( var (buffer, _) in draw.VertexBuffers )
			{
				if ( (uint)buffer >= (uint)vertexBuffers.Length || vertexBuffers[buffer].Stride == 0 || vertexBuffers[buffer].Fields.Any( x => x.PerInstance ) ) return false;
			}

			return true;
		}
	}

	/// <summary>Adds a buffer's fields, <paramref name="at"/> bytes into a vertex that has several buffers' side by side; a semantic already given is left out.</summary>
	static void AddFields( List<VertexField> fields, MeshVertexBuffer source, int at )
	{
		foreach ( var field in source.Fields )
		{
			if ( fields.Any( x => x.SemanticIndex == field.SemanticIndex && string.Equals( x.Semantic, field.Semantic, StringComparison.OrdinalIgnoreCase ) ) ) continue;
			fields.Add( field with { Offset = field.Offset + at, Slot = 0 } );
		}
	}

	/// <summary>The streams' vertices side by side, each from where its draw binds it.</summary>
	static byte[] MergeData( List<(MeshVertexBuffer Source, int Offset)> parts, int count, int stride )
	{
		var data = new byte[count * stride];
		var at = 0;
		foreach ( var (source, offset) in parts )
		{
			var from = source.Data;
			for ( int v = 0; v < count; v++ )
				from.AsSpan( offset + v * source.Stride, source.Stride ).CopyTo( data.AsSpan( v * stride + at ) );
			at += source.Stride;
		}

		return data;
	}

	/// <summary>
	/// An empty mesh (a run-time mesh with no vertices or indices: its buffers are 0 x 0) draws nothing, as native draws it:
	/// a draw whose vertex buffer has no vertices, or whose indices are in an index buffer with none, draws no vertices
	/// and no indices.
	/// </summary>
	internal static void EmptyDraws( List<MeshDrawCall> draws, MeshVertexBuffer[] vertexBuffers, MeshIndexBuffer[] indexBuffers )
	{
		for ( int i = 0; i < draws.Count; i++ )
		{
			var draw = draws[i];
			var vertices = draw.VertexBuffers.Count > 0 ? draw.VertexBuffers[0].Buffer : 0;
			var noVertices = vertices < vertexBuffers.Length && vertexBuffers[vertices].Count == 0;
			var noIndices = draw.IndexCount > 0 && (uint)draw.IndexBuffer.Buffer < (uint)indexBuffers.Length && indexBuffers[draw.IndexBuffer.Buffer].Count == 0;
			if ( noVertices || noIndices ) draws[i] = draw with { VertexCount = 0, IndexCount = 0 };
		}
	}

	/// <summary>
	/// A mesh made in code without indices (<c>Mesh.SetVertexRange</c> alone) draws its vertices in order, as native draws it
	/// unindexed: its draws with no indices become ranges of an index buffer counting up from zero, added to its others.
	/// </summary>
	internal static MeshIndexBuffer[] IndexUnindexedDraws( List<MeshDrawCall> draws, MeshIndexBuffer[] indexBuffers )
	{
		var vertices = 0;
		foreach ( var draw in draws )
		{
			if ( draw.IndexCount <= 0 && draw.VertexCount > 0 ) vertices = Math.Max( vertices, draw.BaseVertex + draw.VertexCount );
		}

		if ( vertices == 0 ) return indexBuffers;

		var data = new byte[vertices * sizeof( uint )];
		var counting = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( data.AsSpan() );
		for ( int i = 0; i < vertices; i++ ) counting[i] = (uint)i;

		var slot = indexBuffers.Length;
		for ( int i = 0; i < draws.Count; i++ )
		{
			var draw = draws[i];
			if ( draw.IndexCount > 0 || draw.VertexCount <= 0 ) continue;
			draws[i] = draw with { StartIndex = draw.BaseVertex, IndexCount = draw.VertexCount, BaseVertex = 0, IndexBuffer = (slot, 0) };
		}

		return [.. indexBuffers, new MeshIndexBuffer( vertices, sizeof( uint ), data ) { Generated = true }];
	}

	/// <summary>
	/// The buffer block (<c>VBIBBlockHeader_t</c>): two resource arrays (<c>int offset</c> from the field, <c>uint
	/// count</c>) of <c>RenderMeshBufferData_t</c>, vertex buffers then index buffers.
	/// </summary>
	static (MeshVertexBuffer[] Vertices, MeshIndexBuffer[] Indices) ReadBuffers( ReadOnlySpan<byte> block, string name, Func<ReadOnlyMemory<byte>> again )
	{
		var vertices = new MeshVertexBuffer[Count( block, 4 )];
		var indices = new MeshIndexBuffer[Count( block, 12 )];
		var vertexStart = Offset( block, 0 );
		var indexStart = Offset( block, 8 );

		for ( int i = 0; i < vertices.Length; i++ )
		{
			var (count, stride, fields, data) = Buffer( block, vertexStart + i * 24, name );
			vertices[i] = new MeshVertexBuffer( count, stride, fields, data ) { Again = Reload( again, i, false, name, data.Length ) };
		}

		for ( int i = 0; i < indices.Length; i++ )
		{
			var (count, stride, _, data) = Buffer( block, indexStart + i * 24, name, index: true );
			indices[i] = new MeshIndexBuffer( count, stride, data ) { Again = Reload( again, i, true, name, data.Length ) };
		}

		return (vertices, indices);
	}

	/// <summary>Decodes buffer <paramref name="number"/> of the buffer block again, or null when the block can't be got again.</summary>
	static Func<byte[]> Reload( Func<ReadOnlyMemory<byte>> block, int number, bool index, string name, int length )
	{
		if ( block is null ) return null;
		return () =>
		{
			var span = block().Span;
			// Only the bytes: the fields were read with the buffer
			var data = Buffer( span, Offset( span, index ? 8 : 0 ) + number * 24, name, index, fields: false ).Data;

			// A file rebuilt since it was read (an asset recompiled under a running game) isn't the one its draws were made from
			if ( data.Length != length ) throw new InvalidDataException( $"Mesh {name} changed since it was read" );
			return data;
		};
	}

	/// <summary>A relative offset at <paramref name="field"/>, from the start of the block; one outside the block is corrupt.</summary>
	static int Offset( ReadOnlySpan<byte> block, int field )
	{
		if ( field < 0 || field + 4L > block.Length ) throw new InvalidDataException( $"Mesh offset at {field} runs past its block" );
		var at = field + (long)BinaryPrimitives.ReadInt32LittleEndian( block[field..] );
		if ( at < 0 || at > block.Length ) throw new InvalidDataException( $"Mesh offset {at} at {field} is outside its block" );
		return (int)at;
	}

	static int Count( ReadOnlySpan<byte> block, int field )
	{
		if ( field + 4 > block.Length ) throw new InvalidDataException( $"Mesh buffer block of {block.Length} bytes is too short" );
		var count = BinaryPrimitives.ReadUInt32LittleEndian( block[field..] );
		if ( count > 64 ) throw new InvalidDataException( $"{count} buffers in a mesh" );
		return (int)count;
	}

	/// <summary>
	/// <c>RenderMeshBufferData_t</c>: <c>int elementCount, int elementSize</c>, a resource array of 56-byte
	/// <c>RenderMeshInputLayoutField_t</c>s and one of the data, meshopt encoded when it's shorter than count times size.
	/// Without <paramref name="fields"/> (a buffer decoded again), its fields are checked but not read.
	/// </summary>
	static (int Count, int Stride, VertexField[] Fields, byte[] Data) Buffer( ReadOnlySpan<byte> block, int at, string name, bool index = false, bool fields = true )
	{
		if ( at < 0 || at + 24L > block.Length ) throw new InvalidDataException( $"Mesh {name} has a buffer at {at}, past its block" );
		var count = BinaryPrimitives.ReadInt32LittleEndian( block[at..] );
		// Retail VBIB records pack storage flags above the 26-bit element stride.
		var descriptor = BinaryPrimitives.ReadUInt32LittleEndian( block[(at + 4)..] );
		var stride = (int)(descriptor & 0x03FFFFFF);
		var fieldStart = Offset( block, at + 8 );
		var fieldCount = Count( block, at + 12 );
		var dataStart = Offset( block, at + 16 );
		var dataSize = BinaryPrimitives.ReadUInt32LittleEndian( block[(at + 20)..] );
		// An empty buffer (an empty run-time mesh's, 0 x 0) is a valid one with nothing in it
		if ( count < 0 || (count > 0 && stride == 0) || (long)count * stride > int.MaxValue ) throw new InvalidDataException( $"Mesh {name} has a buffer of {count} x {stride} bytes" );
		if ( fieldStart < 0 || fieldStart + fieldCount * 56L > block.Length || dataStart < 0 || dataStart + (long)dataSize > block.Length )
			throw new InvalidDataException( $"Mesh {name} has a buffer whose fields or data run past its block" );

		var layout = fields ? new VertexField[fieldCount] : [];
		for ( int f = 0; f < layout.Length; f++ )
		{
			var field = block[(fieldStart + f * 56)..];
			var semantic = field[..32];
			var length = semantic.IndexOf( (byte)0 );
			layout[f] = new VertexField(
				VertexField.SemanticName( length < 0 ? semantic : semantic[..length] ),
				BinaryPrimitives.ReadInt32LittleEndian( field[32..] ),
				(ColorFormat)BinaryPrimitives.ReadUInt32LittleEndian( field[36..] ),
				BinaryPrimitives.ReadInt32LittleEndian( field[40..] ),
				BinaryPrimitives.ReadInt32LittleEndian( field[44..] ),
				BinaryPrimitives.ReadInt32LittleEndian( field[48..] ) == 1,
				BinaryPrimitives.ReadInt32LittleEndian( field[52..] ) );
		}

		var source = block.Slice( dataStart, (int)dataSize );
		var size = count * stride;
		if ( source.Length >= size ) return (count, stride, layout, source[..size].ToArray());
		if ( (descriptor & 0x08000000) == 0 ) return (count, stride, layout, Decode( source, count, stride, index ));

		// Zstandard around the meshopt stream: unpacked into pooled scratch, garbage only the decoded buffer leaves
		var frameSize = Zstd.FrameContentSize( source );
		if ( frameSize > size ) throw new InvalidDataException( $"Mesh {name} has a Zstandard frame larger than the decoded buffer" );
		var capacity = frameSize >= 0 ? (int)frameSize : size;
		var unpacked = ArrayPool<byte>.Shared.Rent( capacity );
		try
		{
			var written = Zstd.Decompress( source, unpacked.AsSpan( 0, capacity ) );
			return (count, stride, layout, Decode( unpacked.AsSpan( 0, written ), count, stride, index ));
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( unpacked );
		}
	}

	static byte[] Decode( ReadOnlySpan<byte> source, int count, int stride, bool index )
		=> index ? Meshopt.DecodeIndexBuffer( source, count, stride ) : Meshopt.DecodeVertexBuffer( source, count, stride );
}

/// <summary>
/// A decoded vertex buffer: <paramref name="Count"/> vertices of <paramref name="Stride"/> bytes laid out as
/// <paramref name="Fields"/> say.
/// </summary>
public sealed record MeshVertexBuffer( int Count, int Stride, VertexField[] Fields, byte[] Data )
{
	// Apart from the record, so its equality (the bytes by reference) doesn't change when they're let go
	readonly BufferBytes data = new( Data );

	/// <summary>
	/// The vertices' bytes. A buffer read from a file whose bytes were let go (<see cref="Release"/>) decodes them again,
	/// and keeps them only weakly after.
	/// </summary>
	public byte[] Data { get => data.Get(); init => data = new( value ); }

	/// <summary>Decodes the bytes again, for a buffer that can be let go of.</summary>
	internal Func<byte[]> Again { init => data.Again = value; }

	/// <summary>Let go of the bytes once they're on the GPU, when <see cref="Again"/> can get them back: nothing holds them until the next read.</summary>
	internal void Release() => data.Release();

	/// <summary>
	/// What the buffer is made of when the file doesn't have it: draws that share vertices (<see cref="ModelMesh.ShareDrawStreams"/>).
	/// <see cref="Data"/> writes every draw's out, so read them where they're stored (<see cref="SharedVertices.Stored"/>)
	/// where that will do. Null for a buffer the file has.
	/// </summary>
	public SharedVertices Shared { get; init; }

	/// <summary>The field with a semantic (case doesn't matter, as native matches them) and index, or null.</summary>
	public VertexField? Find( string semantic, int index = 0 )
	{
		foreach ( var field in Fields )
		{
			if ( field.SemanticIndex == index && string.Equals( field.Semantic, semantic, StringComparison.OrdinalIgnoreCase ) ) return field;
		}

		return null;
	}

	/// <summary>
	/// Whether normals and tangents are packed in the 32-bit normal field (<c>DeriveVertexBufferLayoutFromFields</c>):
	/// octahedral normal and diamond tangent in 10:10:10:2, or the older 8:8:8:8 encoding.
	/// </summary>
	public bool CompressedTangentFrame => Find( "NORMAL" )?.PacksTangentFrame == true;

	/// <summary>
	/// Whether the normal field holds the older 8:8:8:8 encoding (<c>PackNormal_UBYTE4</c>), which native repacks once it
	/// knows the material's shader can decode the 10:10:10:2 one (<see cref="TangentFrame.RepackLegacy"/>).
	/// </summary>
	public bool LegacyTangentFrame => Find( "NORMAL" )?.Format is ColorFormat.R8G8B8A8_UNORM;

	/// <summary>A float field's values for a vertex (position, normal, uv...), widened to four.</summary>
	public Vector4 Read( VertexField field, int vertex ) => GetReader().Read( field, vertex );

	/// <summary>Hold the decoded bytes for a sequence of reads, even after upload releases the buffer.</summary>
	internal Reader GetReader() => new( Data, Stride );

	internal readonly struct Reader( byte[] bytes, int stride )
	{
		internal ReadOnlySpan<byte> Field( VertexField field, int vertex ) => bytes.AsSpan( vertex * stride + field.Offset );
		internal Vector4 Read( VertexField field, int vertex ) => field.Read( Field( field, vertex ) );
	}

	/// <inheritdoc/>
	public override string ToString() => $"{Count} x {Stride} ({string.Join( ", ", Fields )})";
}

/// <summary>A decoded index buffer: <paramref name="Count"/> indices of <paramref name="Size"/> bytes (2 or 4).</summary>
public sealed record MeshIndexBuffer( int Count, int Size, byte[] Data )
{
	// Apart from the record, so its equality (the bytes by reference) doesn't change when they're let go
	readonly BufferBytes data = new( Data );

	/// <summary>
	/// The indices' bytes. A buffer read from a file whose bytes were let go (<see cref="Release"/>) decodes them again,
	/// and keeps them only weakly after.
	/// </summary>
	public byte[] Data { get => data.Get(); init => data = new( value ); }

	/// <summary>Decodes the bytes again, for a buffer that can be let go of.</summary>
	internal Func<byte[]> Again { init => data.Again = value; }

	/// <summary>Let go of the bytes once they're on the GPU, when <see cref="Again"/> can get them back: nothing holds them until the next read.</summary>
	internal void Release() => data.Release();

	/// <summary>Made by the reader, not in the file: the counting indices of a mesh's unindexed draws.</summary>
	public bool Generated { get; init; }

	/// <summary>The meshlets cooked for ranges of it (their indices in meshlet order), or null.</summary>
	public CookedMeshlets Meshlets { get; init; }

	// 32-bit indices held as they are, for a buffer made of them (Wide) rather than of bytes
	readonly uint[] wide;

	MeshIndexBuffer( uint[] indices ) : this( indices.Length, 4, null ) => wide = indices;

	/// <summary>
	/// A buffer of 32-bit indices read through <see cref="this[int]"/> from the array itself, not copied into bytes (a
	/// generated LOD level's, for its meshlets): <see cref="Data"/> is null.
	/// </summary>
	public static MeshIndexBuffer Wide( uint[] indices ) => new( indices );

	/// <summary>An index.</summary>
	public uint this[int i] => GetReader()[i];

	/// <summary>Hold the decoded indices for a sequence of reads, even after upload releases the buffer.</summary>
	internal Reader GetReader() => new( wide, Data, Size );

	internal readonly struct Reader( uint[] wide, byte[] bytes, int size )
	{
		internal uint this[int i] => wide is not null ? wide[i] : size == 2 ? BinaryPrimitives.ReadUInt16LittleEndian( bytes.AsSpan( i * 2 ) ) : BinaryPrimitives.ReadUInt32LittleEndian( bytes.AsSpan( i * 4 ) );
	}

	/// <inheritdoc/>
	public override string ToString() => $"{Count} x {Size}";
}

/// <summary>
/// The bytes of a decoded buffer. Ones read from a file can be let go once they're on the GPU (<see cref="Release"/>): the
/// next read decodes them again (<see cref="Again"/>) and they're kept weakly after, so the reads of a build in a row decode
/// once, and nothing holds them between builds.
/// </summary>
internal sealed class BufferBytes
{
	byte[] strong;
	WeakReference<byte[]> weak;

	/// <summary>Decodes the bytes again; null for bytes that can't be got back, which are never let go.</summary>
	public Func<byte[]> Again;

	public BufferBytes( byte[] bytes ) => strong = bytes;

	public byte[] Get() => Volatile.Read( ref strong ) ?? (Again is null ? null : Decode());

	byte[] Decode()
	{
		if ( weak is { } cached && cached.TryGetTarget( out var alive ) ) return alive;
		lock ( this )
		{
			if ( strong is { } resident ) return resident;
			if ( weak is { } kept && kept.TryGetTarget( out var again ) ) return again;
			var bytes = Again();
			if ( weak is null ) weak = new( bytes );
			else weak.SetTarget( bytes );
			return bytes;
		}
	}

	public void Release()
	{
		if ( Again is null ) return;
		lock ( this )
		{
			if ( strong is not { } bytes ) return;
			if ( weak is null ) weak = new( bytes );
			else weak.SetTarget( bytes );
			Volatile.Write( ref strong, null );
		}
	}
}

/// <summary>
/// A vertex buffer field (<c>RenderMeshInputLayoutField_t</c>): its semantic name and index, format, offset, slot and
/// whether it steps per instance.
/// </summary>
public readonly record struct VertexField( string Semantic, int SemanticIndex, ColorFormat Format, int Offset, int Slot, bool PerInstance, int InstanceStepRate )
{
	internal bool PacksTangentFrame => Format is ColorFormat.R10G10B10A2_UNORM or ColorFormat.R8G8B8A8_UNORM or ColorFormat.R32_UINT;

	// The semantics compiled meshes use, shared by every field naming one rather than a string per field read
	static readonly string[] KnownSemantics = ["POSITION", "NORMAL", "TEXCOORD", "TANGENT", "COLOR", "BLENDINDICES", "BLENDWEIGHT", "BLENDWEIGHTS", "BINORMAL", "PSIZE", "POSITIONT"];

	/// <summary>A semantic's name from its ASCII bytes: the shared string for a known one (exactly as spelled), a new one otherwise.</summary>
	internal static string SemanticName( ReadOnlySpan<byte> ascii )
	{
		foreach ( var known in KnownSemantics )
		{
			if ( System.Text.Ascii.Equals( ascii, known ) ) return known;
		}

		return Encoding.ASCII.GetString( ascii );
	}

	/// <summary>A semantic's name: the shared string for a known one (exactly as spelled), else the one given.</summary>
	internal static string SemanticName( string name )
	{
		foreach ( var known in KnownSemantics )
		{
			if ( string.Equals( name, known, StringComparison.Ordinal ) ) return known;
		}

		return name;
	}
	internal bool NeedsTangentRepack => Semantic.Equals( "NORMAL", StringComparison.OrdinalIgnoreCase )
		&& Format is ColorFormat.R8G8B8A8_UNORM or ColorFormat.R32_UINT;

	/// <summary>
	/// The semantic as a vertex shader's attribute map names it (<c>SemanticUsageVulkan_t</c>), or null when it's
	/// one no shader reads.
	/// </summary>
	public VertexSemantic? Usage => Semantic.ToUpperInvariant() switch
	{
		"POSITION" => VertexSemantic.Position,
		"BLENDWEIGHT" or "BLENDWEIGHTS" => VertexSemantic.BlendWeight,
		"BLENDINDICES" => VertexSemantic.BlendIndices,
		"NORMAL" => VertexSemantic.Normal,
		"PSIZE" => VertexSemantic.PointSize,
		"TEXCOORD" => VertexSemantic.TexCoord,
		"TANGENT" => VertexSemantic.Tangent,
		"BINORMAL" => VertexSemantic.Binormal,
		"POSITIONT" => VertexSemantic.PositionT,
		"COLOR" => VertexSemantic.Color,
		_ => null,
	};

	/// <summary>The Borealis.Vulkan vertex format it's read as, or null for a format there isn't one for.</summary>
	public VertexFormat? VertexFormat => Format switch
	{
		ColorFormat.R32_FLOAT => Vulkan.VertexFormat.Float,
		ColorFormat.R32G32_FLOAT => Vulkan.VertexFormat.Float2,
		ColorFormat.R32G32B32_FLOAT => Vulkan.VertexFormat.Float3,
		ColorFormat.R32G32B32A32_FLOAT => Vulkan.VertexFormat.Float4,
		ColorFormat.R16G16_FLOAT => Vulkan.VertexFormat.Half2,
		ColorFormat.R16G16B16A16_FLOAT => Vulkan.VertexFormat.Half4,
		ColorFormat.R8G8B8A8_UNORM => Vulkan.VertexFormat.UByte4Norm,
		ColorFormat.R8G8B8A8_SNORM => Vulkan.VertexFormat.Byte4Norm,
		ColorFormat.R8G8B8A8_UINT => Vulkan.VertexFormat.UByte4,
		ColorFormat.R10G10B10A2_UNORM => Vulkan.VertexFormat.UInt1010102Norm,
		ColorFormat.R16G16_SNORM => Vulkan.VertexFormat.Short2Norm,
		ColorFormat.R16G16_UNORM => Vulkan.VertexFormat.UShort2Norm,
		ColorFormat.R32_UINT => Vulkan.VertexFormat.UInt,
		ColorFormat.R32G32_UINT => Vulkan.VertexFormat.UInt2,
		ColorFormat.R32G32B32_UINT => Vulkan.VertexFormat.UInt3,
		ColorFormat.R32G32B32A32_UINT => Vulkan.VertexFormat.UInt4,
		_ => null,
	};

	/// <summary>Read a float-valued field (float, half or unorm formats) from a vertex's bytes, widened to four.</summary>
	public Vector4 Read( ReadOnlySpan<byte> at )
	{
		return Format switch
		{
			ColorFormat.R32_FLOAT => new Vector4( F( at, 0 ), 0, 0, 0 ),
			ColorFormat.R32G32_FLOAT => new Vector4( F( at, 0 ), F( at, 1 ), 0, 0 ),
			ColorFormat.R32G32B32_FLOAT => new Vector4( F( at, 0 ), F( at, 1 ), F( at, 2 ), 0 ),
			ColorFormat.R32G32B32A32_FLOAT => new Vector4( F( at, 0 ), F( at, 1 ), F( at, 2 ), F( at, 3 ) ),
			ColorFormat.R16G16_UINT => new Vector4( BinaryPrimitives.ReadUInt16LittleEndian( at ), BinaryPrimitives.ReadUInt16LittleEndian( at[2..] ), 0, 0 ),
			ColorFormat.R16G16_SINT => new Vector4( BinaryPrimitives.ReadInt16LittleEndian( at ), BinaryPrimitives.ReadInt16LittleEndian( at[2..] ), 0, 0 ),
			ColorFormat.R32G32_UINT => new Vector4( BinaryPrimitives.ReadUInt32LittleEndian( at ), BinaryPrimitives.ReadUInt32LittleEndian( at[4..] ), 0, 0 ),
			ColorFormat.R32G32_SINT => new Vector4( BinaryPrimitives.ReadInt32LittleEndian( at ), BinaryPrimitives.ReadInt32LittleEndian( at[4..] ), 0, 0 ),
			ColorFormat.R16G16_UNORM => new Vector4( BinaryPrimitives.ReadUInt16LittleEndian( at ) / 65535f, BinaryPrimitives.ReadUInt16LittleEndian( at[2..] ) / 65535f, 0, 0 ),
			ColorFormat.R16G16_SNORM => new Vector4( Math.Max( -1, BinaryPrimitives.ReadInt16LittleEndian( at ) / 32767f ), Math.Max( -1, BinaryPrimitives.ReadInt16LittleEndian( at[2..] ) / 32767f ), 0, 0 ),
			ColorFormat.R16G16_FLOAT => new Vector4( H( at, 0 ), H( at, 1 ), 0, 0 ),
			ColorFormat.R16G16B16A16_FLOAT => new Vector4( H( at, 0 ), H( at, 1 ), H( at, 2 ), H( at, 3 ) ),
			ColorFormat.R8G8B8A8_UNORM => new Vector4( at[0], at[1], at[2], at[3] ) / 255f,
			ColorFormat.R8G8B8A8_SNORM => new Vector4( Snorm8( at[0] ), Snorm8( at[1] ), Snorm8( at[2] ), Snorm8( at[3] ) ),
			ColorFormat.R8G8B8A8_UINT => new Vector4( at[0], at[1], at[2], at[3] ),
			_ => throw new NotSupportedException( $"Reading {Format} on the CPU" ),
		};
	}

	static float Snorm8( byte value ) => Math.Max( -1f, unchecked((sbyte)value) / 127f );
	static float F( ReadOnlySpan<byte> at, int i ) => BinaryPrimitives.ReadSingleLittleEndian( at[(i * 4)..] );
	static float H( ReadOnlySpan<byte> at, int i ) => (float)BinaryPrimitives.ReadHalfLittleEndian( at[(i * 2)..] );

	/// <inheritdoc/>
	public override string ToString() => $"{Semantic}{SemanticIndex} {Format} @{Offset}";
}

/// <summary>
/// A draw call (<c>CMaterialDrawDescriptor</c>): a range of one index buffer drawn with a material over one or more
/// vertex buffers.
/// </summary>
public sealed record MeshDrawCall
{
	/// <summary>The scene object (<c>CSceneObjectData</c>) of its mesh it's in; almost always 0.</summary>
	public int SceneObject { get; init; }

	/// <summary>The primitive (<c>RenderPrimitiveType_t</c>): triangles for every compiled model.</summary>
	public PrimitiveKind Primitive { get; init; }

	/// <summary>Added to every index.</summary>
	public int BaseVertex { get; init; }

	/// <summary>Vertices the draw's indices reach.</summary>
	public int VertexCount { get; init; }

	/// <summary>The first index.</summary>
	public int StartIndex { get; init; }

	/// <summary>Indices drawn.</summary>
	public int IndexCount { get; init; }

	/// <summary>Instances (0: not instanced).</summary>
	public int InstanceCount { get; init; }

	/// <summary>Texels per unit, for texture streaming.</summary>
	public float UvDensity { get; init; }

	/// <summary>A linear colour multiplied in for static objects (<c>m_vTintColor</c>), (1, 1, 1) for none.</summary>
	public Vector3 Tint { get; init; }

	/// <summary>The material, <c>materials/dev/primary_white.vmat</c>.</summary>
	public string Material { get; init; }

	/// <summary>The mesh's vertex buffers the draw binds, by index, and the byte offset each is bound at.</summary>
	public IReadOnlyList<(int Buffer, int Offset)> VertexBuffers { get; init; }

	/// <summary>The mesh's index buffer the draw reads, and the byte offset it's bound at.</summary>
	public (int Buffer, int Offset) IndexBuffer { get; init; }

	/// <summary>Flags compiled into the draw (<c>RenderMeshDrawPrimitiveFlags_t</c>, from its <c>m_b*</c> keys).</summary>
	public MeshDrawFlags Flags { get; init; }

	/// <summary>
	/// Whether its bound normal field packs normals and tangents together, which is what native sets
	/// <c>UncompressedTangentFrame</c> from at load (<c>CRenderMesh::CreateBufferResources</c>), whatever the flag says.
	/// </summary>
	public bool CompressedTangentFrame { get; init; }

	/// <summary>Per-draw culling data's index (<c>m_CullDataIndex</c>), -1 for none.</summary>
	public int CullDataIndex { get; init; }

	/// <summary>
	/// The id the mesh compiler kept from the mesh the draw was made from (<c>m_nMeshID</c>), -1 where none is written. A
	/// world aggregate's fragment names its draw by this id (<see cref="ModelFile.AggregateDrawCall"/>).
	/// </summary>
	public int MeshId { get; init; } = -1;

	internal static MeshDrawCall Read( Dictionary<string, object> draw, MeshVertexBuffer[] vertexBuffers, string mesh )
	{
		var buffers = new List<(int, int)>();
		foreach ( var binding in Kv.Objects( draw.Get( "m_vertexBuffers" ) ) )
			buffers.Add( ((int)Kv.Number( binding.Get( "m_hBuffer" ) ), (int)Kv.Number( binding.Get( "m_nBindOffsetBytes" ) )) );

		var index = draw.Get( "m_indexBuffer" ) as Dictionary<string, object>;
		var flags = MeshDrawFlags.None;
		if ( draw.Get( "m_nFlags" ) is { } legacy )
		{
			flags = (MeshDrawFlags)(int)Kv.Number( legacy );
		}
		else
		{
			foreach ( var (key, flag) in FlagKeys )
			{
				if ( draw.Get( key ) is true ) flags |= flag;
			}
		}

		VertexField? normal = null;
		foreach ( var (buffer, _) in buffers )
		{
			if ( (uint)buffer >= (uint)vertexBuffers.Length ) throw new InvalidDataException( $"A draw in {mesh} binds vertex buffer {buffer} of {vertexBuffers.Length}" );
			normal ??= vertexBuffers[buffer].Find( "NORMAL" );
		}

		return new MeshDrawCall
		{
			Primitive = Kv.Primitive( draw.Get( "m_nPrimitiveType" ) ),
			BaseVertex = (int)Kv.Number( draw.Get( "m_nBaseVertex" ) ),
			VertexCount = (int)Kv.Number( draw.Get( "m_nVertexCount" ) ),
			StartIndex = (int)Kv.Number( draw.Get( "m_nStartIndex" ) ),
			IndexCount = (int)Kv.Number( draw.Get( "m_nIndexCount" ) ),
			InstanceCount = (int)Kv.Number( draw.Get( "m_nInstanceCount" ) ),
			UvDensity = (float)Kv.Number( draw.Get( "m_flUvDensity" ) ),
			Tint = draw.Get( "m_vTintColor" ) is null ? Vector3.One : Kv.Vector3( draw.Get( "m_vTintColor" ) ),
			Material = (draw.Get( "m_material" ) ?? draw.Get( "m_pMaterial" )) as string,
			VertexBuffers = buffers,
			IndexBuffer = index is null ? (0, 0) : ((int)Kv.Number( index.Get( "m_hBuffer" ) ), (int)Kv.Number( index.Get( "m_nBindOffsetBytes" ) )),
			Flags = flags,
			CompressedTangentFrame = normal?.PacksTangentFrame == true,
			CullDataIndex = (int)Kv.Number( draw.Get( "m_CullDataIndex" ), -1 ),
			MeshId = (int)Kv.Number( draw.Get( "m_nMeshID" ), -1 ),
		};
	}

	static readonly (string Key, MeshDrawFlags Flag)[] FlagKeys =
	[
		("m_bUseShadowFastPath", MeshDrawFlags.ShadowFastPath),
		("m_bUseCompressedNormalTangent", MeshDrawFlags.CompressedNormalTangent),
		("m_bIsNotMatchedToMaterial", MeshDrawFlags.NotMatchedToMaterial),
		("m_bHasBakedLightingFromVertexStream", MeshDrawFlags.BakedLightingFromVertexStream),
		("m_bHasBakedLightingFromLightMap", MeshDrawFlags.BakedLightingFromLightmap),
		("m_bCanBatchWithDynamicShaderConstants", MeshDrawFlags.CanBatchWithDynamicShaderConstants),
		("m_bDrawLast", MeshDrawFlags.DrawLast),
		("m_bHasCullingData", MeshDrawFlags.HasCullingData),
	];

	/// <inheritdoc/>
	public override string ToString() => $"{Material} [{StartIndex}, +{IndexCount}]";
}

/// <summary>A mesh bone: its name, its parent's name and its inverse bind pose in the model's space.</summary>
public readonly record struct MeshBone( string Name, string Parent, Matrix4x4 InverseBindPose );

/// <summary><c>RenderPrimitiveType_t</c>.</summary>
public enum PrimitiveKind
{
#pragma warning disable CS1591
	Points,
	Lines,
	LinesWithAdjacency,
	LineStrip,
	LineStripWithAdjacency,
	Triangles,
	TrianglesWithAdjacency,
	TriangleStrip,
	TriangleStripWithAdjacency,
	Instanced,
	Unknown = 255,
#pragma warning restore CS1591
}

/// <summary><c>RenderMeshDrawPrimitiveFlags_t</c>.</summary>
[Flags]
public enum MeshDrawFlags
{
#pragma warning disable CS1591
	None = 0,
	ShadowFastPath = 0x1,
	CompressedNormalTangent = 0x2,
	NotMatchedToMaterial = 0x8,
	BakedLightingFromVertexStream = 0x10,
	BakedLightingFromLightmap = 0x20,
	CanBatchWithDynamicShaderConstants = 0x40,
	DrawLast = 0x80,
	HasCullingData = 0x1000,
#pragma warning restore CS1591
}

/// <summary>The vertex field formats compiled meshes use (<c>ColorFormat_t</c>, DXGI's numbering).</summary>
public enum ColorFormat : uint
{
#pragma warning disable CS1591
	Unknown = 0,
	R32G32B32A32_FLOAT = 2,
	R32G32B32A32_UINT = 3,
	R32G32B32A32_SINT = 4,
	R32G32B32_FLOAT = 6,
	R32G32B32_UINT = 7,
	R32G32B32_SINT = 8,
	R16G16B16A16_FLOAT = 10,
	R16G16B16A16_UNORM = 11,
	R16G16B16A16_UINT = 12,
	R16G16B16A16_SNORM = 13,
	R16G16B16A16_SINT = 14,
	R32G32_FLOAT = 16,
	R32G32_UINT = 17,
	R32G32_SINT = 18,
	R10G10B10A2_UNORM = 24,
	R10G10B10A2_UINT = 25,
	R11G11B10_FLOAT = 26,
	R8G8B8A8_UNORM = 28,
	R8G8B8A8_UINT = 30,
	R8G8B8A8_SNORM = 31,
	R8G8B8A8_SINT = 32,
	R16G16_FLOAT = 34,
	R16G16_UNORM = 35,
	R16G16_UINT = 36,
	R16G16_SNORM = 37,
	R16G16_SINT = 38,
	R32_FLOAT = 41,
	R32_UINT = 42,
	R32_SINT = 43,
#pragma warning restore CS1591
}
