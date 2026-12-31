using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>Which vertices a target moves, going by the mesh's "balance", which is 1 where only the right half of one moves it.</summary>
enum MorphSide
{
	Both,
	Left,
	Right,
}

/// <summary>What the morph targets of a source mesh add to the vertices made from it.</summary>
sealed class MorphDeltas
{
	readonly MeshDescription description;

	/// <summary>The corner of the source mesh each vertex is from.</summary>
	readonly int[] corners;

	readonly Dictionary<string, SourceShape> shapes = new( StringComparer.OrdinalIgnoreCase );
	readonly Transform place;
	readonly float[] speed;
	readonly float[] balance;

	/// <summary>The grid whose texels the vertices are, row by row: about as wide as it's high, in multiples of 4.</summary>
	public int Width { get; }

	public int Height { get; }

	public MorphDeltas( MeshDescription description, IReadOnlyList<VertexMesh> meshes )
	{
		this.description = description;
		corners = [.. meshes.SelectMany( x => x.Corners )];
		foreach ( var shape in description.Mesh.Shapes ) shapes.TryAdd( shape.Name, shape );
		place = MeshSkeleton.PlaceOf( description ) ?? Transform.Zero;
		if ( description.Morphs.IncludeSpeed ) speed = Gather( "speed" );
		balance = Gather( "balance" );

		Height = ((int)Math.Ceiling( Math.Sqrt( corners.Length ) ) + 3) & ~3;
		Width = ((corners.Length + Height - 1) / Height + 3) & ~3;
	}

	float[] Gather( string semantic ) =>
		description.Mesh.FindStream( semantic ) is { } stream ? Array.ConvertAll( corners, x => stream.Values[stream.Corners[x] * stream.Components] ) : null;

	/// <summary>
	/// Each channel of a morph target for each vertex, where channels that are 0 throughout can be null. Null when there's no
	/// such target.
	/// </summary>
	public float[][] Of( string name, MorphSide side )
	{
		if ( !shapes.TryGetValue( name, out var shape ) || (side == MorphSide.Right && balance is null) ) return null;

		var mesh = description.Mesh;
		var moved = new Vector3[mesh.Positions.Length];
		var isMoved = new bool[mesh.Positions.Length];
		for ( var i = 0; i < shape.Vertices.Length; i++ ) (moved[shape.Vertices[i]], isMoved[shape.Vertices[i]]) = (shape.Positions[i] * place.Scale, true);
		var turned = new Vector3[mesh.Corners.Length];
		for ( var i = 0; i < shape.NormalCorners.Length; i++ ) turned[shape.NormalCorners[i]] = shape.Normals[i];

		var channels = new float[MorphTarget.Channels][];
		foreach ( var channel in (int[])[0, 1, 2, 4, 5, 6] ) channels[channel] = new float[corners.Length];
		if ( speed is not null ) channels[3] = new float[corners.Length];
		if ( description.Morphs.IncludeWrinkle && WrinklesOf( name ) is { } wrinkles ) channels[7] = Array.ConvertAll( corners, x => wrinkles[mesh.Corners[x]] );

		for ( var i = 0; i < corners.Length; i++ )
		{
			var position = mesh.Corners[corners[i]];
			var part = side switch
			{
				MorphSide.Right => Math.Clamp( balance[i], 0, 1 ),
				MorphSide.Left when balance is not null => Math.Clamp( 1 - balance[i], 0, 1 ),
				_ => 1,
			};
			Set( 0, i, place.Rotation * moved[position] * part );
			Set( 4, i, place.Rotation * turned[corners[i]] * part );
			if ( channels[3] is { } speeds && isMoved[position] ) speeds[i] = speed[i] * part;
			if ( channels[7] is { } wrinkled ) wrinkled[i] *= part;
		}
		return channels;

		void Set( int first, int vertex, Vector3 value )
		{
			for ( var i = 0; i < 3; i++ ) channels[first + i][vertex] = value[i];
		}
	}

	float[] WrinklesOf( string name )
	{
		if ( !description.Wrinkles.TryGetValue( name, out var found ) ) return null;
		var values = new float[description.Mesh.Positions.Length];
		for ( var i = 0; i < found.Vertices.Length; i++ ) values[found.Vertices[i]] = found.Values[i];
		return values;
	}
}
