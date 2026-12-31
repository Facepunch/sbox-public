using System.Runtime.InteropServices;
using System.Text;
using Borealis.Source2.Models;
using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>What's drawn with one material.</summary>
/// <param name="Buffer">The vertex and index buffer it's in.</param>
/// <param name="Start">Its first index.</param>
/// <param name="Culling">Where it can't be seen from, or null.</param>
/// <param name="TexCoordDensity">How far over the surface texture coordinates take to grow by 1, which decides how much of its textures to stream.</param>
sealed record MeshDraw( string Material, int Buffer, int Start, int Count, float TexCoordDensity, DrawCulling? Culling, VertexLayout Layout );

/// <summary>A mesh's vertex and index buffers as its file has them, and what's drawn from each.</summary>
sealed class MeshBuffers
{
	/// <summary>How much more often vertices can be transformed to have triangles that hide others drawn first.</summary>
	const float OverdrawThreshold = 1.05f;

	/// <summary>
	/// Nearly all triangles have their texture coordinates closer together than this part of them do, or further for one that
	/// prefers those. A few are always stretched.
	/// </summary>
	const int DensityPercentile = 20;
	const int DensePercentile = 95;

	/// <summary>The bytes of a buffer, encoded if that's smaller.</summary>
	sealed record Buffer( int Count, int Stride, byte[] Data, VertexLayout Layout );

	readonly List<Buffer> vertices = [];
	readonly List<Buffer> indices = [];

	public List<MeshDraw> Draws { get; } = [];

	public Vector3 Min { get; private set; } = new( float.MaxValue );

	public Vector3 Max { get; private set; } = new( float.MinValue );

	public int VertexCount => vertices.Sum( x => x.Count );

	public int VertexCountOf( MeshDraw draw ) => vertices[draw.Buffer].Count;

	/// <param name="keepVertices">
	/// Leaves vertices numbered as they are, and each mesh in buffers of its own: morph targets find them by number.
	/// </param>
	public static MeshBuffers Create( MeshDescription description, List<(VertexMesh Mesh, VertexLayout Layout)> meshes, bool keepVertices )
	{
		var buffers = new MeshBuffers();
		var groups = new List<List<(VertexMesh Mesh, VertexLayout Layout)>>();
		foreach ( var each in meshes )
		{
			var group = keepVertices ? null : groups.Find( x => x[0].Layout.Equals( each.Layout ) );
			if ( group is null ) groups.Add( group = [] );
			group.Add( each );
		}
		foreach ( var group in groups ) buffers.Add( description, group, keepVertices );
		return buffers;
	}

	void Add( MeshDescription description, List<(VertexMesh Mesh, VertexLayout Layout)> meshes, bool keepVertices )
	{
		var layout = meshes[0].Layout;
		var count = meshes.Sum( x => x.Mesh.VertexCount );
		var packed = new byte[count * layout.Stride];
		var positions = new Vector3[count];
		var all = new List<uint>();
		var first = 0;
		foreach ( var (mesh, own) in meshes )
		{
			mesh.Positions.CopyTo( positions, first );
			VertexPacker.Pack( mesh, own, packed.AsSpan( first * layout.Stride ) );
			var offset = (uint)first;
			first += mesh.VertexCount;

			var order = Array.ConvertAll( mesh.Indices, x => x + offset );
			if ( description.InsideOut.TryGetValue( mesh.SourceMaterial, out var sort ) ) order = InsideOutOrder.Sort( order, positions, sort.TwoSided );
			else if ( !description.KeepOrder )
			{
				order = TriangleOrder.ForVertexCache( order, first );
				order = TriangleOrder.ForOverdraw( order, positions.AsSpan( 0, first ), OverdrawThreshold );
			}

			var density = TexCoordDensity( mesh, description.PreferDenseTexCoords ? DensePercentile : DensityPercentile );
			Draws.Add( new( mesh.Material, vertices.Count, all.Count, order.Length, density, DrawCulling.Create( order, positions ), own ) );
			all.AddRange( order );
		}
		foreach ( var position in positions )
		{
			Min = Vector3.Min( Min, position );
			Max = Vector3.Max( Max, position );
		}

		var indexed = CollectionsMarshal.AsSpan( all );
		if ( !keepVertices && !description.KeepOrder ) packed = InFetchOrder( packed, layout.Stride, indexed );
		vertices.Add( new( count, layout.Stride, keepVertices ? packed : Smaller( packed, VertexCodec.Encode( packed, layout.Stride ) ), layout ) );
		indices.Add( IndexBuffer( indexed, keepVertices ) );
	}

	/// <summary>Moves vertices to where they're first used, and has the indices follow.</summary>
	static byte[] InFetchOrder( byte[] vertices, int stride, Span<uint> indices )
	{
		var (numbers, count) = TriangleOrder.ForVertexFetch( indices, vertices.Length / stride );
		foreach ( ref var index in indices ) index = numbers[index];
		var ordered = new byte[count * stride];
		for ( var i = 0; i < numbers.Length; i++ )
		{
			if ( numbers[i] < count ) vertices.AsSpan( i * stride, stride ).CopyTo( ordered.AsSpan( (int)numbers[i] * stride ) );
		}
		return ordered;
	}

	static Buffer IndexBuffer( Span<uint> indices, bool plain )
	{
		var most = 0u;
		foreach ( var index in indices ) most = Math.Max( most, index );

		byte[] data;
		var size = most > ushort.MaxValue ? sizeof( uint ) : sizeof( ushort );
		if ( size == sizeof( uint ) ) data = MemoryMarshal.AsBytes( indices ).ToArray();
		else
		{
			data = new byte[indices.Length * sizeof( ushort )];
			var small = MemoryMarshal.Cast<byte, ushort>( data );
			for ( var i = 0; i < indices.Length; i++ ) small[i] = (ushort)indices[i];
		}
		return new( indices.Length, size, plain ? data : Smaller( data, IndexCodec.Encode( indices ) ), null );
	}

	static byte[] Smaller( byte[] plain, byte[] encoded ) => encoded.Length < plain.Length ? encoded : plain;

	static float TexCoordDensity( VertexMesh mesh, int percentile )
	{
		var stream = mesh.Streams.Find( x => x.Components == 2 && x.Semantic.StartsWith( "tex", StringComparison.OrdinalIgnoreCase ) );
		if ( stream is null ) return 0;

		var ratios = new List<float>( mesh.Indices.Length / 3 );
		for ( var i = 0; i < mesh.Indices.Length; i += 3 )
		{
			var (a, b, c) = ((int)mesh.Indices[i], (int)mesh.Indices[i + 1], (int)mesh.Indices[i + 2]);
			var (ta, tb, tc) = (stream.Vector2( a ), stream.Vector2( b ), stream.Vector2( c ));
			var covered = Math.Abs( -tb.x * ta.y + tc.x * ta.y + ta.x * tb.y - tc.x * tb.y - ta.x * tc.y + tb.x * tc.y );
			if ( covered > 0 ) ratios.Add( MathF.Sqrt( Vector3.Cross( mesh.Positions[b] - mesh.Positions[a], mesh.Positions[a] - mesh.Positions[c] ).Length / covered ) );
		}
		if ( ratios.Count == 0 ) return 0;
		ratios.Sort();
		return ratios[percentile * (ratios.Count - 1) / 100];
	}

	const int BufferSize = 24;
	const int FieldSize = 56;
	const int NameSize = 32;

	/// <summary>The contents of the MBUF block.</summary>
	public byte[] ToBlock()
	{
		var stream = new ResourceStream();
		stream.Allocate( 16 );
		Write( stream, 0, vertices );
		Write( stream, 8, indices );
		return stream.ToArray();
	}

	static void Write( ResourceStream stream, int header, List<Buffer> buffers )
	{
		var table = stream.Allocate( buffers.Count * BufferSize, 4 );
		stream.SetArray( header, table, buffers.Count );
		for ( var i = 0; i < buffers.Count; i++ )
		{
			var buffer = buffers[i];
			var at = table + i * BufferSize;
			stream.Set( at, buffer.Count );
			stream.Set( at + 4, buffer.Stride );
			if ( buffer.Layout is { } layout ) WriteFields( stream, at + 8, layout );
			stream.SetArray( at + 16, stream.WriteArray<byte>( buffer.Data, 16 ), buffer.Data.Length );
		}
	}

	static void WriteFields( ResourceStream stream, int header, VertexLayout layout )
	{
		var table = stream.Allocate( layout.Fields.Count * FieldSize, 4 );
		stream.SetArray( header, table, layout.Fields.Count );
		var offset = 0;
		for ( var i = 0; i < layout.Fields.Count; i++ )
		{
			var field = layout.Fields[i];
			var at = table + i * FieldSize;
			var name = Encoding.ASCII.GetBytes( field.Semantic );
			for ( var k = 0; k < Math.Min( name.Length, NameSize - 1 ); k++ ) stream.Set( at + k, name[k] );
			stream.Set( at + NameSize, field.Index );
			stream.Set( at + NameSize + 4, (uint)field.Format );
			stream.Set( at + NameSize + 8, offset );
			offset += field.Size;
		}
	}
}
