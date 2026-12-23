using System.Linq;

namespace Borealis.Source2.Models;

/// <summary>
/// What a vertex buffer that isn't stored is made of (<see cref="MeshVertexBuffer.Shared"/>): draws of the same geometry in
/// different places, which a map compiler stores once, numbered as though each had vertices of its own. Each
/// <see cref="Copy"/> reads its vertices from the buffers it shares, side by side.
/// </summary>
public sealed class SharedVertices
{
	/// <summary>
	/// <paramref name="Count"/> vertices numbered from <paramref name="First"/>, and the byte each of the
	/// <see cref="Buffers"/> has the first of them at.
	/// </summary>
	public readonly record struct Copy( int First, int Count, int[] Offsets );

	/// <summary>The mesh's stored buffers the copies read, by index, in the order their fields are laid out.</summary>
	public int[] Buffers { get; }

	/// <summary>The copies, in the order of their vertices, which follow on from each other.</summary>
	public Copy[] Copies { get; }

	readonly MeshVertexBuffer[] sources;

	internal SharedVertices( int[] buffers, MeshVertexBuffer[] sources, Copy[] copies )
	{
		Buffers = buffers;
		this.sources = sources;
		Copies = copies;
	}

	/// <summary>The index of the copy that has a vertex: the last one that starts at or before it.</summary>
	public int CopyOf( int vertex )
	{
		int low = 0, high = Copies.Length - 1;
		while ( low < high )
		{
			var middle = (low + high + 1) / 2;
			if ( Copies[middle].First <= vertex ) low = middle;
			else high = middle - 1;
		}

		return low;
	}

	/// <summary>The stored buffer with the first of the vertices' fields (their positions), and where a vertex is in it.</summary>
	public (int Index, MeshVertexBuffer Buffer, int Vertex) Stored( int vertex )
	{
		var copy = Copies[CopyOf( vertex )];
		return (Buffers[0], sources[0], copy.Offsets[0] / sources[0].Stride + vertex - copy.First);
	}

	/// <summary>Every copy's vertices written out, laid out as the buffer they stand for.</summary>
	internal byte[] Expand( int stride )
	{
		var data = new byte[(long)Copies.Sum( x => (long)x.Count ) * stride];
		var at = 0;
		for ( int s = 0; s < sources.Length; s++ )
		{
			var size = sources[s].Stride;
			var from = sources[s].Data;
			foreach ( var copy in Copies )
			{
				for ( int v = 0; v < copy.Count; v++ )
					from.AsSpan( copy.Offsets[s] + v * size, size ).CopyTo( data.AsSpan( (copy.First + v) * stride + at ) );
			}

			at += size;
		}

		return data;
	}
}
