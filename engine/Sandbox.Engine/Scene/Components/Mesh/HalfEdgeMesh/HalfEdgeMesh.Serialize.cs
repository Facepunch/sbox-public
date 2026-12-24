using Sandbox;
using Sandbox.Hashing;
using System.IO;
using System.Runtime.CompilerServices;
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

	// Deleted slots are removed on persistent saves, so their original bytes can't stand in for the saved mesh.
	internal static bool IsCompact( ReadOnlySpan<byte> topology, out int vertices, out int edges, out int faces )
	{
		var counts = MemoryMarshal.Cast<byte, int>( topology );
		vertices = counts[0];
		edges = counts[1];
		faces = counts[2];
		if ( vertices < 0 || edges < 0 || faces < 0 ||
			topology.Length != 3 * sizeof( int ) + (long)vertices * Unsafe.SizeOf<Vertex>()
				+ (long)edges * Unsafe.SizeOf<HalfEdge>() + (long)faces * Unsafe.SizeOf<Face>() )
			throw new InvalidDataException( "Invalid mesh topology size" );

		var data = topology[(3 * sizeof( int ))..];
		foreach ( var vertex in MemoryMarshal.Cast<byte, Vertex>( data )[..vertices] )
			if ( vertex.Edge < 0 ) return false;

		data = data[(vertices * Unsafe.SizeOf<Vertex>())..];
		foreach ( var edge in MemoryMarshal.Cast<byte, HalfEdge>( data )[..edges] )
			if ( edge.Vertex < 0 ) return false;

		data = data[(edges * Unsafe.SizeOf<HalfEdge>())..];
		foreach ( var face in MemoryMarshal.Cast<byte, Face>( data ) )
			if ( face.Edge < 0 ) return false;

		return true;
	}

	// A null map keeps the original indices. Otherwise deleted slots map to -1.
	internal readonly record struct Slots( int Count, int[] Map )
	{
		public int this[int index] => Map is null || (uint)index >= (uint)Map.Length ? index : Map[index];
	}

	static Slots GetSlots<T>( ComponentList<T> list, bool compact )
	{
		if ( !compact ) return new( list.Count, null );

		int first = 0;
		while ( first < list.Count && list.IsAllocated( first ) ) first++;
		if ( first == list.Count ) return new( list.Count, null );

		var map = new int[list.Count];
		for ( int i = 0; i < first; i++ ) map[i] = i;
		int count = first;
		for ( int i = first; i < map.Length; i++ )
			map[i] = list.IsAllocated( i ) ? count++ : -1;
		return new( count, map );
	}

	internal (Slots, Slots, Slots) GetSlots( bool compact ) =>
		(GetSlots( VertexList, compact ), GetSlots( HalfEdgeList, compact ), GetSlots( FaceList, compact ));

	/// <summary>Write the section length and topology, remapping references in the original order.</summary>
	internal void Serialize( ref ByteStream stream, Slots vertices, Slots edges, Slots faces )
	{
		stream.Write( 3 * sizeof( int ) + vertices.Count * Unsafe.SizeOf<Vertex>()
			+ edges.Count * Unsafe.SizeOf<HalfEdge>() + faces.Count * Unsafe.SizeOf<Face>() );
		stream.Write( vertices.Count );
		stream.Write( edges.Count );
		stream.Write( faces.Count );

		if ( vertices.Map is null && edges.Map is null && faces.Map is null )
		{
			stream.Write( VertexList.AsSpan() );
			stream.Write( HalfEdgeList.AsSpan() );
			stream.Write( FaceList.AsSpan() );
			return;
		}

		for ( int i = 0; i < VertexCount; i++ )
			if ( vertices[i] >= 0 ) stream.Write( new Vertex { Edge = edges[VertexList[i].Edge] } );

		for ( int i = 0; i < HalfEdgeCount; i++ )
		{
			if ( edges[i] < 0 ) continue;
			var edge = HalfEdgeList[i];
			stream.Write( new HalfEdge
			{
				Vertex = vertices[edge.Vertex],
				OppositeEdge = edges[edge.OppositeEdge],
				NextEdge = edges[edge.NextEdge],
				Face = faces[edge.Face]
			} );
		}

		for ( int i = 0; i < FaceCount; i++ )
			if ( faces[i] >= 0 ) stream.Write( new Face { Edge = edges[FaceList[i].Edge] } );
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
