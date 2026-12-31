using System.Runtime.InteropServices;

namespace Sandbox.AssetCompiler.Sources.Dmx;

/// <summary>
/// Reads a mesh. Its faces are of vertices that have an index into each kind of data they're made of, but weights go with
/// positions.
/// </summary>
/// <param name="joints">What the numbers in its weights are, as nodes: -1 for ones that aren't joints.</param>
sealed class DmxMeshBuilder( DmxElement element, int[] joints )
{
	const string Position = "position$0", Weights = "blendweights$0", WeightJoints = "blendindices$0";

	/// <summary>Names from before version 16.</summary>
	static readonly Dictionary<string, string> oldNames = new( StringComparer.OrdinalIgnoreCase )
	{
		["positions"] = Position,
		["normals"] = "normal$0",
		["tangents"] = "tangent$0",
		["textureCoordinates"] = "texcoord$0",
		["colors"] = "color$0",
		["jointWeights"] = Weights,
		["jointIndices"] = WeightJoints,
		["balance"] = "balance$0",
		["speed"] = "speed$0",
		["wrinkle"] = "wrinkle$0",
		["weight"] = "weight$0",
	};

	/// <param name="Indices">Into the values, for each vertex. Null for weights.</param>
	sealed record Field( string Name, object Values, int[] Indices );

	readonly List<string> duplicates = [];

	/// <summary>Null if there's nothing in it.</summary>
	/// <param name="node">What it's on, or -1 if that's the model itself.</param>
	/// <param name="space">Where its vertices go when it isn't on a node.</param>
	public SourceMesh Build( int node, DoubleTransform space, SourceScene scene )
	{
		var data = element.Elements( "baseStates" ).FirstOrDefault( x => x.Name.Equals( "bind", StringComparison.OrdinalIgnoreCase ) )
			?? throw new InvalidDataException( $"The mesh {element.Name} has no vertices" );
		var fields = FieldsOf( data );
		if ( fields.Find( x => x.Name.Equals( Position, StringComparison.OrdinalIgnoreCase ) ) is not { Values: Vector3[] positions } position )
			throw new InvalidDataException( $"The mesh {element.Name} has no positions" );

		var mesh = new SourceMesh { Name = element.Name.Length > 0 ? element.Name : "unnamed_mesh", Node = node };
		var vertices = AddFaces( mesh, position.Indices );
		if ( vertices.Length == 0 ) return null;

		mesh.Positions = positions;
		mesh.Corners = Array.ConvertAll( vertices, x => position.Indices[x] );
		if ( Array.Exists( mesh.Corners, x => (uint)x >= (uint)positions.Length ) ) throw new InvalidDataException( $"The mesh {element.Name} has faces with vertices it doesn't have" );

		mesh.Skin = SkinOf( data.Get<int>( "jointCount" ), fields, positions.Length );
		foreach ( var field in fields )
		{
			if ( field != position && field.Indices is not null && StreamOf( field, vertices, data.Get<bool>( "flipVCoordinates" ) ) is { } stream ) mesh.Streams.Add( stream );
		}
		foreach ( var state in element.Elements( "deltaStates" ) )
		{
			if ( mesh.Shapes.Exists( x => x.Name.Equals( state.Name, StringComparison.OrdinalIgnoreCase ) ) ) continue;
			mesh.Shapes.Add( ShapeOf( state, positions.Length, mesh.FindStream( "normal" ) ) );
		}

		if ( node < 0 ) MoveTo( mesh, space );
		if ( duplicates.Count > 0 )
		{
			lock ( scene ) scene.Warnings.Add( $"The mesh {element.Name} has more than one {string.Join( ", ", duplicates )}, of which the last is used" );
		}
		return mesh;
	}

	/// <summary>The kinds of data its format lists that are really there.</summary>
	List<Field> FieldsOf( DmxElement data )
	{
		var fields = new List<Field>();
		foreach ( var written in data.Array<string>( "vertexFormat" ) )
		{
			var name = oldNames.GetValueOrDefault( written, written );
			var values = data[written] ?? data[name];
			if ( values is not Array ) continue;

			var isWeight = name.Equals( Weights, StringComparison.OrdinalIgnoreCase ) || name.Equals( WeightJoints, StringComparison.OrdinalIgnoreCase );
			var indices = isWeight ? null : (data[$"{written}Indices"] ?? data[$"{name}Indices"]) as int[];
			if ( indices is null && !isWeight ) continue;

			var field = new Field( name, values, indices );
			var existing = fields.FindIndex( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) );
			if ( existing < 0 )
			{
				fields.Add( field );
				continue;
			}
			fields[existing] = field;
			duplicates.Add( name );
		}
		return fields;
	}

	/// <summary>Adds the faces and their materials, and gives which vertex each corner is.</summary>
	int[] AddFaces( SourceMesh mesh, int[] positionOf )
	{
		var vertices = new List<int>();
		var sizes = new List<int>();
		var materials = new List<int>();
		foreach ( var set in element.Elements( "faceSets" ) )
		{
			var name = set.Element( "material" ) is { } given ? given.Get( "mtlName", "" ) : SourceMaterial.Error;
			var material = mesh.Materials.FindIndex( x => x.Name == name );
			if ( material < 0 )
			{
				material = mesh.Materials.Count;
				mesh.Materials.Add( new() { Name = name, Path = SourceMaterial.PathOf( name ) } );
			}

			// Each face ends with -1
			var rest = set.Array<int>( "faces" ).AsSpan();
			while ( rest.Length > 0 )
			{
				var size = rest.IndexOf( -1 );
				if ( size < 0 ) size = rest.Length;
				if ( size > 2 )
				{
					vertices.AddRange( rest[..size] );
					sizes.Add( size );
					materials.Add( material );
				}
				rest = rest[Math.Min( size + 1, rest.Length )..];
			}
		}
		if ( vertices.Exists( x => (uint)x >= (uint)positionOf.Length ) ) throw new InvalidDataException( $"The mesh {element.Name} has faces with vertices it doesn't have" );

		mesh.FaceSizes = [.. sizes];
		mesh.FaceMaterials = [.. materials];
		return [.. vertices];
	}

	SourceSkin SkinOf( int most, List<Field> fields, int positionCount )
	{
		if ( most <= 0 ) return null;

		var weights = Values<float>( Weights );
		var numbers = Values<int>( WeightJoints );
		if ( weights is null && numbers is null ) return null;
		if ( weights is null || numbers is null ) throw new InvalidDataException( $"The mesh {element.Name} has joint {(weights is null ? "numbers but no weights" : "weights but doesn't say of which joints")}" );
		if ( weights.Length != (long)positionCount * most || numbers.Length != weights.Length ) throw new InvalidDataException( $"The mesh {element.Name} doesn't have as many joint weights as positions" );

		var skin = new SkinBuilder();
		for ( var i = 0; i < positionCount; i++ )
		{
			for ( var k = i * most; k < (i + 1) * most; k++ )
			{
				if ( weights[k] > 0 && (uint)numbers[k] < (uint)joints.Length && joints[numbers[k]] is >= 0 and var node ) skin.Add( node, weights[k] );
			}
			skin.EndVertex();
		}
		return skin.ToSkin();

		T[] Values<T>( string name ) => fields.Find( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) )?.Values as T[];
	}

	static SourceStream StreamOf( Field field, int[] vertices, bool isFlipped )
	{
		var (semantic, index) = SourceStreams.Split( field.Name );
		var type = SourceStreamType.Float;
		float[] values;
		int components;
		switch ( field.Values )
		{
			case float[] floats:
				(values, components) = (floats, 1);
				break;
			case Vector2[] vectors:
				(values, components) = (MemoryMarshal.Cast<Vector2, float>( vectors ).ToArray(), 2);
				if ( isFlipped && semantic.Equals( "texcoord", StringComparison.OrdinalIgnoreCase ) )
				{
					for ( var i = 1; i < values.Length; i += 2 ) values[i] = 1 - values[i];
				}
				break;
			case Vector3[] vectors:
				(values, components) = (MemoryMarshal.Cast<Vector3, float>( vectors ).ToArray(), 3);
				break;
			case Vector4[] vectors:
				(values, components) = (MemoryMarshal.Cast<Vector4, float>( vectors ).ToArray(), 4);
				break;
			case int[] integers:
				(values, components, type) = (Array.ConvertAll( integers, x => (float)x ), 1, SourceStreamType.Integer);
				break;
			case Color32[] colors:
				values = new float[colors.Length * 4];
				for ( var i = 0; i < colors.Length; i++ ) (values[i * 4], values[i * 4 + 1], values[i * 4 + 2], values[i * 4 + 3]) = (colors[i].r / 255f, colors[i].g / 255f, colors[i].b / 255f, colors[i].a / 255f);
				(components, type) = (4, SourceStreamType.Color);
				break;
			default:
				return null;
		}
		var count = values.Length / components;
		if ( count == 0 ) return null;

		var corners = new int[vertices.Length];
		for ( var i = 0; i < corners.Length; i++ )
		{
			// One that's out of range has the first value
			var at = vertices[i] < field.Indices.Length ? field.Indices[vertices[i]] : 0;
			corners[i] = (uint)at < (uint)count ? at : 0;
		}
		return new( semantic.ToLowerInvariant(), index, components ) { Name = field.Name, Type = type, Values = values, Corners = corners };
	}

	/// <summary>What a morph target changes. It has only the positions and normals that do.</summary>
	SourceShape ShapeOf( DmxElement state, int positionCount, SourceStream normals )
	{
		var fields = FieldsOf( state );
		var (moved, moves) = Changes( Position );
		var (turned, turns) = Changes( "normal$0" );
		if ( Array.Exists( moved, x => (uint)x >= (uint)positionCount ) ) throw new InvalidDataException( $"The morph target {state.Name} moves vertices that {element.Name} doesn't have" );

		var corners = new List<int>();
		var changes = new List<Vector3>();
		if ( normals is not null && turned.Length > 0 )
		{
			// It turns a normal, which any number of corners can have
			var turnOf = new Dictionary<int, Vector3>( turned.Length );
			for ( var i = 0; i < turned.Length; i++ ) turnOf[turned[i]] = turns[i];
			for ( var i = 0; i < normals.Corners.Length; i++ )
			{
				if ( !turnOf.TryGetValue( normals.Corners[i], out var turn ) ) continue;
				corners.Add( i );
				changes.Add( turn );
			}
		}
		return new() { Name = state.Name, Vertices = moved, Positions = moves, NormalCorners = [.. corners], Normals = [.. changes] };

		(int[] Of, Vector3[] By) Changes( string name ) =>
			fields.Find( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) ) is { Values: Vector3[] by, Indices: { } of } && of.Length == by.Length ? (of, by) : ([], []);
	}

	static void MoveTo( SourceMesh mesh, DoubleTransform space )
	{
		var rotation = space.Rotation.ToRotation();
		mesh.Positions = Array.ConvertAll( mesh.Positions, x => (space.Position + space.Rotation * DmxReader.ToDouble( x )).ToVector3() );
		foreach ( var stream in mesh.Streams )
		{
			if ( stream.Semantic is not ("normal" or "tangent" or "bentnormal" or "velocity") || stream.Components < 3 ) continue;
			for ( var i = 0; i + 2 < stream.Values.Length; i += stream.Components )
			{
				var turned = rotation * new Vector3( stream.Values[i], stream.Values[i + 1], stream.Values[i + 2] );
				(stream.Values[i], stream.Values[i + 1], stream.Values[i + 2]) = (turned.x, turned.y, turned.z);
			}
		}
		foreach ( var shape in mesh.Shapes )
		{
			foreach ( ref var move in shape.Positions.AsSpan() ) move = rotation * move;
			foreach ( ref var turn in shape.Normals.AsSpan() ) turn = rotation * turn;
		}
	}
}
