using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>Triangles with one material, whose vertices have everything as floats.</summary>
sealed class VertexMesh
{
	public string Material { get; set; }

	/// <summary>What the source mesh calls the material.</summary>
	public string SourceMaterial { get; set; }

	public Vector3[] Positions { get; set; }

	/// <summary>Everything else a vertex has, in the order it's stored.</summary>
	public List<VertexStream> Streams { get; init; } = [];

	/// <summary>How many bones each vertex has room for, 0 when it isn't skinned.</summary>
	public int Influences { get; init; }

	/// <summary><see cref="Influences"/> bones for each vertex, the lightest first.</summary>
	public int[] Joints { get; set; } = [];

	public float[] Weights { get; set; } = [];

	public uint[] Indices { get; set; }

	/// <summary>A corner of the source mesh each vertex came from.</summary>
	public int[] Corners { get; set; }

	public int VertexCount => Positions.Length;

	public VertexStream Find( string semantic, int index = 0 ) =>
		Streams.Find( x => x.Index == index && string.Equals( x.Semantic, semantic, StringComparison.OrdinalIgnoreCase ) );

	public void Move( Transform to )
	{
		for ( var i = 0; i < Positions.Length; i++ ) Positions[i] = to.PointToWorld( Positions[i] );
		foreach ( var stream in Streams )
		{
			if ( stream.Components < 3 || !stream.IsDirection ) continue;
			for ( var i = 0; i < stream.Values.Length; i += stream.Components )
			{
				var turned = to.Rotation * new Vector3( stream.Values[i], stream.Values[i + 1], stream.Values[i + 2] );
				(stream.Values[i], stream.Values[i + 1], stream.Values[i + 2]) = (turned.x, turned.y, turned.z);
			}
		}
	}

	/// <summary>Keeps these vertices, in this order.</summary>
	public void Keep( ReadOnlySpan<int> vertices )
	{
		Positions = Gather( Positions, vertices, 1 );
		Corners = Gather( Corners, vertices, 1 );
		Joints = Gather( Joints, vertices, Influences );
		Weights = Gather( Weights, vertices, Influences );
		foreach ( var stream in Streams ) stream.Values = Gather( stream.Values, vertices, stream.Components );
	}

	static T[] Gather<T>( T[] values, ReadOnlySpan<int> vertices, int size )
	{
		var kept = new T[vertices.Length * size];
		if ( size == 1 )
		{
			for ( var i = 0; i < vertices.Length; i++ ) kept[i] = values[vertices[i]];
			return kept;
		}
		for ( var i = 0; i < vertices.Length; i++ ) values.AsSpan( vertices[i] * size, size ).CopyTo( kept.AsSpan( i * size ) );
		return kept;
	}
}

/// <param name="Semantic">What it's for, as model files name them ("normal", "texcoord").</param>
/// <param name="Components">Floats each vertex has.</param>
sealed record VertexStream( string Semantic, int Index, int Components, SourceStreamType Type = SourceStreamType.Float )
{
	public float[] Values { get; set; }

	/// <summary>It turns with the mesh.</summary>
	public bool IsDirection => Semantic.ToLowerInvariant() is "normal" or "tangent" or "bentnormal";

	/// <summary>Its values are too large for the smaller format it would be stored in.</summary>
	public bool FullPrecision { get; init; }

	public Vector2 Vector2( int vertex ) => new( Values[vertex * Components], Values[vertex * Components + 1] );

	public Vector3 Vector3( int vertex ) => new( Values[vertex * Components], Values[vertex * Components + 1], Values[vertex * Components + 2] );
}
