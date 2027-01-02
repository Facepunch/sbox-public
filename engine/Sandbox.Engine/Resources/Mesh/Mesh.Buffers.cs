using System.Runtime.InteropServices;
using Borealis.Source2.Models;

namespace Sandbox;

/// <summary>
/// A mesh's vertex and index buffers and its morphs. A model made in code (<see cref="ModelBuilder"/>) keeps these, not the
/// mesh: a mesh the game lets go is collected, and the geometry stays for the model's later reads (drawing it again,
/// traces, <see cref="Model.GetVertices"/>, saving). A mesh the game keeps shares them, so writes to it reach its models as
/// before. The bytes are in native memory (<see cref="NativeBytes"/>).
/// </summary>
internal sealed class MeshBuffers
{
	public VertexBufferHandle Vertices;
	public List<VertexBufferHandle> AdditionalStreams;

	/// <summary>
	/// The first vertex each draw reads from the additional streams, where draws share the first stream's vertices but not
	/// theirs. Null when a draw reads the same range of every stream.
	/// </summary>
	public int[] DrawStreamStarts;
	public IndexBufferHandle Indices;
	public Dictionary<string, MorphDelta[]> Morphs;
	public MorphSet CompiledMorphs;

	/// <summary>
	/// Each draw's material, in the native mesh's order. The native mesh only refers to a material's native side, and values set
	/// in code are on the managed one, so it's kept as long as a model draws the mesh.
	/// </summary>
	public readonly List<Material> Materials = [];

	// Set under lock ( this ) once a model gave the mesh its native morph set, which is never replaced: Morphs stop changing
	public bool MorphsPublished;

	// Authored skinning count when the mesh was imported with an explicit vertex layout.
	public int? BoneWeightCount
	{
		get => field ?? (Vertices.Fields is { } fields && Array.Exists( fields, static f =>
			f.Format == ColorFormat.R16G16B16A16_UNORM && f.Usage == Borealis.Shaders.VertexSemantic.BlendWeight ) ? 8 : null);
		set;
	}
	// Model bone index for each mesh-local index stored in the vertex streams.
	public int[] BonePalette;

	public int VertexCount => Vertices.IsValid ? Vertices.ElementCount : 0;
	public int IndexCount => Indices.IsValid ? Indices.ElementCount : 0;

	/// <summary>The fields each vertex carries, or null without a vertex buffer.</summary>
	public VertexField[] Fields => AdditionalStreams is null ? Vertices.Fields
		: [.. Vertices.Fields, .. AdditionalStreams.Where( stream => !stream.Fields.Any( f => f.PerInstance ) ).SelectMany( stream => stream.Fields )];

	/// <summary>
	/// Decode vertices <paramref name="first"/> + <paramref name="which"/>[v] (or + v) into <paramref name="vertices"/>, using the mesh's per-vertex layout.
	/// False without a vertex buffer.
	/// </summary>
	public bool ReadVertices( Span<Vertex> vertices, int first = 0, ReadOnlySpan<uint> which = default, bool asDrawn = false )
	{
		var vb = Vertices;
		if ( !vb.IsValid ) return false;

		(VertexField?, VertexField?)? layoutUvs = AdditionalStreams is null ? null : ModelFileGeometry.TextureCoordinates( Fields, asDrawn );
		var data = vb.Data;
		ModelFileGeometry.Read( data.Span, vb.ElementSize, vb.Fields, vertices, first, which, asDrawn, layoutUvs: layoutUvs );
		GC.KeepAlive( data );
		if ( AdditionalStreams is not null )
		{
			foreach ( var stream in AdditionalStreams )
			{
				if ( stream.Fields.Any( f => f.PerInstance ) ) continue;
				var bytes = stream.Data;
				ModelFileGeometry.Read( bytes.Span, stream.ElementSize, stream.Fields, vertices, first, which, asDrawn, initializeColor: false, layoutUvs: layoutUvs );
				GC.KeepAlive( bytes );
			}
		}
		return true;
	}

	/// <summary>Copy indices from <paramref name="start"/> into <paramref name="into"/>. False without an index buffer or past its end.</summary>
	public bool CopyIndices( int start, Span<int> into )
	{
		var ib = Indices;
		if ( !ib.IsValid || start < 0 || (long)start + into.Length > ib.ElementCount ) return false;

		var data = ib.Data;
		MemoryMarshal.Cast<byte, int>( data.Span ).Slice( start, into.Length ).CopyTo( into );
		GC.KeepAlive( data );
		return true;
	}

	/// <summary>Geometry for a renderer model, independent of later writes to these buffers.</summary>
	public (MeshVertexBuffer[] Vertices, MeshIndexBuffer[] Indices) SnapshotRenderBuffers()
	{
		// The source is mutable, so the renderer must keep this snapshot rather than reloading from the mesh.
		var vb = Vertices;
		var ib = Indices;
		MeshVertexBuffer[] streams = vb.IsValid ? new MeshVertexBuffer[1 + (AdditionalStreams?.Count ?? 0)] : [];
		for ( int i = 0; i < streams.Length; i++ )
		{
			var stream = i == 0 ? vb : AdditionalStreams[i - 1];
			streams[i] = new( stream.ElementCount, stream.ElementSize, stream.Fields, stream.Data.ToArray() );
		}
		return (
			streams,
			ib.IsValid ? [new( ib.ElementCount, sizeof( int ), ib.Data.ToArray() )] : []
		);
	}

	/// <summary>
	/// The morphs the renderer draws the mesh with, made from its deltas as <see cref="ModelBuilder"/> gives Source 2 their
	/// layout; null when it has none, or ModelBuilder skipped them.
	/// </summary>
	public MorphSet RenderMorphs()
	{
		if ( CompiledMorphs is not null ) return CompiledMorphs;
		var vertexCount = VertexCount;
		if ( Morphs is not { Count: > 0 } targets || !Mesh.MorphsFit( vertexCount, targets ) ) return null;

		var morphs = new (string Name, MorphVertexDelta[] Deltas)[targets.Count];
		var index = 0;
		foreach ( var (name, deltas) in targets )
			morphs[index++] = (name, MemoryMarshal.Cast<MorphDelta, MorphVertexDelta>( deltas ).ToArray());

		return MorphSet.FromDeltas( vertexCount, morphs );
	}
}

public partial class Mesh
{
	/// <summary>This mesh's buffers and morphs, which the models built from it keep.</summary>
	internal MeshBuffers Buffers { get; } = new();
}
