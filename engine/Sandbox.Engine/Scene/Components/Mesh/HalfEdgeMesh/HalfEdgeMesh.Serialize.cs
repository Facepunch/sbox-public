using Sandbox;
using Sandbox.Hashing;
using System.IO;
using System.Runtime.InteropServices;

namespace HalfEdgeMesh;

partial class Mesh
{
	internal ulong HashTopology()
	{
		var hash = XxHash3.HashToUInt64( MemoryMarshal.AsBytes( VertexList.AsSpan() ) );
		hash = XxHash3.HashToUInt64( MemoryMarshal.AsBytes( HalfEdgeList.AsSpan() ), (long)hash );
		return XxHash3.HashToUInt64( MemoryMarshal.AsBytes( FaceList.AsSpan() ), (long)hash );
	}

	/// <summary>
	/// Size in bytes of what <see cref="Serialize"/> writes.
	/// </summary>
	internal int SerializedSize => 3 * sizeof( int ) + MemoryMarshal.AsBytes( VertexList.AsSpan() ).Length
		+ MemoryMarshal.AsBytes( HalfEdgeList.AsSpan() ).Length + MemoryMarshal.AsBytes( FaceList.AsSpan() ).Length;

	/// <summary>
	/// The counts, then every vertex's edge, every half edge's vertex, opposite, next and face, and every face's edge, as ints.
	/// The structs are exactly those ints in that order, so each list is written as it is in memory.
	/// </summary>
	internal void Serialize( ref ByteStream stream )
	{
		stream.Write( VertexCount );
		stream.Write( HalfEdgeCount );
		stream.Write( FaceCount );
		stream.Write( VertexList.AsSpan() );
		stream.Write( HalfEdgeList.AsSpan() );
		stream.Write( FaceList.AsSpan() );
	}

	public void Deserialize( BinaryReader reader )
	{
		var vertexCount = reader.ReadInt32();
		var edgeCount = reader.ReadInt32();
		var faceCount = reader.ReadInt32();

		VertexList.Reserve( vertexCount );
		HalfEdgeList.Reserve( edgeCount );
		FaceList.Reserve( faceCount );

		for ( int i = 0; i < vertexCount; ++i )
		{
			var hVertex = AllocateVertex( new Vertex()
			{
				Edge = reader.ReadInt32(),
			} );

			if ( this[hVertex].Edge < 0 )
			{
				FreeVertex( hVertex );
			}
		}

		for ( int i = 0; i < edgeCount; ++i )
		{
			var hEdge = AllocateHalfEdge( new HalfEdge()
			{
				Vertex = reader.ReadInt32(),
				OppositeEdge = reader.ReadInt32(),
				NextEdge = reader.ReadInt32(),
				Face = reader.ReadInt32(),
			} );

			if ( this[hEdge].Vertex < 0 )
			{
				FreeHalfEdge( hEdge );
			}
		}

		for ( int i = 0; i < faceCount; ++i )
		{
			var hFace = AllocateFace( new Face()
			{
				Edge = reader.ReadInt32(),
			} );

			if ( this[hFace].Edge < 0 )
			{
				FreeFace( hFace );
			}
		}
	}
}
