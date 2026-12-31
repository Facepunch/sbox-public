using System.Buffers.Text;
using System.Globalization;
using System.Text;

namespace Sandbox.AssetCompiler.Sources;

/// <summary>
/// Makes a <see cref="SourceScene"/> of an OBJ file. These have no transforms or axes: Y is up, as everything that writes them
/// has it. A mesh ends where the material changes or more vertices follow its faces.
/// </summary>
sealed class ObjReader
{
	/// <summary>Turns Y up and Z forward to the engine's axes.</summary>
	static readonly DoubleTransform space = new( default, new DoubleMatrix( new( 0, 1, 0 ), new( 0, 0, 1 ), new( 1, 0, 0 ), default ).Decompose().Rotation );

	readonly SourceScene scene = new();
	readonly string path;
	readonly Func<string, byte[]> open;
	readonly List<Vector3> positions = [];
	readonly List<Vector3> normals = [];
	readonly List<Vector2> coordinates = [];

	readonly List<(int Position, int Coordinate, int Normal)> corners = [];
	readonly List<int> sizes = [];
	string meshName, materialName;
	string item = "", group = "", material = "", library;

	ObjReader( string path, Func<string, byte[]> open )
	{
		this.path = path;
		this.open = open;
	}

	/// <param name="open">Reads the material library beside it, or gives null.</param>
	public static SourceScene Read( byte[] data, string path, Func<string, byte[]> open )
	{
		var reader = new ObjReader( path, open );
		var rest = data.AsSpan();
		var line = 0;
		while ( rest.Length > 0 )
		{
			var end = rest.IndexOfAny( (byte)'\n', (byte)'\r' );
			if ( rest[..(end < 0 ? rest.Length : end)].Contains( (byte)0 ) ) throw new InvalidDataException( "It isn't an OBJ file" );
			line++;
			if ( !reader.ReadLine( end < 0 ? rest : rest[..end] ) ) throw new InvalidDataException( $"Line {line} has a face with corners the file doesn't have" );
			rest = end < 0 ? default : rest[(end + 1)..];
			if ( end >= 0 && rest.Length > 0 && rest[0] == '\n' && data[^(rest.Length + 1)] == '\r' ) rest = rest[1..];
		}
		reader.EndMesh();
		if ( reader.scene.Meshes.Count == 0 ) throw new InvalidDataException( "It has no faces" );
		return reader.scene;
	}

	/// <summary>False if it's a face that isn't right.</summary>
	bool ReadLine( ReadOnlySpan<byte> line )
	{
		var word = Next( ref line );
		if ( word.SequenceEqual( "v"u8 ) )
		{
			if ( TryNumber( ref line, out var x ) && TryNumber( ref line, out var y ) && TryNumber( ref line, out var z ) )
			{
				EndMesh();
				positions.Add( new( x, y, z ) );
			}
		}
		else if ( word.SequenceEqual( "vn"u8 ) )
		{
			if ( TryNumber( ref line, out var x ) && TryNumber( ref line, out var y ) && TryNumber( ref line, out var z ) ) normals.Add( new( x, y, z ) );
		}
		else if ( word.SequenceEqual( "vt"u8 ) )
		{
			if ( TryNumber( ref line, out var u ) && TryNumber( ref line, out var v ) ) coordinates.Add( new( u, v ) );
		}
		else if ( word.SequenceEqual( "f"u8 ) ) return ReadFace( line );
		else if ( word.SequenceEqual( "g"u8 ) ) group = Text( Next( ref line ), group );
		else if ( word.SequenceEqual( "o"u8 ) ) item = Text( Next( ref line ), item );
		else if ( word.SequenceEqual( "usemtl"u8 ) )
		{
			EndMesh();
			material = WithoutSuffix( Text( Next( ref line ), material ) );
		}
		else if ( word.SequenceEqual( "mtllib"u8 ) ) library ??= Encoding.UTF8.GetString( line ).Trim();
		return true;
	}

	static string Text( ReadOnlySpan<byte> word, string otherwise ) => word.Length > 0 ? Encoding.UTF8.GetString( word ) : otherwise;

	/// <summary>Maya's names are of shading groups, which have this added to the material's.</summary>
	static string WithoutSuffix( string name ) => name.Length > 2 && name.EndsWith( "SG", StringComparison.Ordinal ) ? name[..^2] : name;

	static ReadOnlySpan<byte> Next( ref ReadOnlySpan<byte> line )
	{
		line = line.TrimStart( " \t"u8 );
		var end = line.IndexOfAny( (byte)' ', (byte)'\t' );
		var word = end < 0 ? line : line[..end];
		line = line[word.Length..];
		return word;
	}

	static bool TryNumber( ref ReadOnlySpan<byte> line, out float value ) => float.TryParse( Next( ref line ), NumberStyles.Float, CultureInfo.InvariantCulture, out value );

	bool ReadFace( ReadOnlySpan<byte> line )
	{
		var first = corners.Count;
		while ( Next( ref line ) is { Length: > 0 } corner )
		{
			if ( corner[0] == '#' ) break;
			if ( !TryIndex( ref corner, positions.Count, out var position ) || position < 0 ) return false;
			if ( !TryIndex( ref corner, coordinates.Count, out var coordinate ) || !TryIndex( ref corner, normals.Count, out var normal ) ) return false;
			corners.Add( (position, coordinate, normal) );
		}

		var size = corners.Count - first;
		if ( size < 3 )
		{
			corners.RemoveRange( first, size );
			return true;
		}
		if ( sizes.Count == 0 )
		{
			if ( material.Length == 0 ) material = FirstMaterial();
			materialName = material.Length > 0 ? material : group.Length > 0 ? group : "default";
			meshName = item.Length > 0 ? item : group.Length > 0 ? group : material.Length > 0 ? material : Path.GetFileNameWithoutExtension( path );
		}
		sizes.Add( size );
		return true;
	}

	/// <summary>Numbers are from 1, or back from the last one when they're negative. Gives -1 if there isn't one.</summary>
	static bool TryIndex( ref ReadOnlySpan<byte> corner, int count, out int index )
	{
		index = -1;
		var end = corner.IndexOf( (byte)'/' );
		var text = end < 0 ? corner : corner[..end];
		corner = end < 0 ? default : corner[(end + 1)..];
		if ( text.Length == 0 ) return true;
		if ( !Utf8Parser.TryParse( text, out int number, out var used ) || used != text.Length ) return false;
		if ( number == 0 ) return true;

		index = number > 0 ? number - 1 : count + number;
		return (uint)index < (uint)count;
	}

	/// <summary>Some exporters leave out which material is used when there's only one.</summary>
	string FirstMaterial()
	{
		if ( string.IsNullOrEmpty( library ) ) return "";
		if ( open?.Invoke( SourcePath.Join( Path.GetDirectoryName( path ) ?? "", library ) ) is not { } data )
		{
			scene.Warnings.Add( $"Its material library isn't there: {library}" );
			return "";
		}

		foreach ( var line in Encoding.UTF8.GetString( data ).Split( '\n' ) )
		{
			var text = line.Trim();
			if ( text.StartsWith( "newmtl", StringComparison.Ordinal ) ) return WithoutSuffix( text[6..].Trim() );
			if ( text.StartsWith( "map_Kd", StringComparison.Ordinal ) || text.StartsWith( "map_d", StringComparison.Ordinal ) ) return Path.GetFileNameWithoutExtension( library );
		}
		return "";
	}

	void EndMesh()
	{
		if ( sizes.Count == 0 ) return;

		// Only the vertices it uses, as many meshes can be spread over the same ones
		var vertices = corners.Select( x => x.Position ).Distinct().Order().ToArray();
		var places = new Dictionary<int, int>( vertices.Length );
		foreach ( var vertex in vertices ) places.Add( vertex, places.Count );
		var mesh = new SourceMesh
		{
			Name = meshName,
			Node = scene.Nodes.Count,
			Positions = [.. vertices.Select( x => positions[x] )],
			Corners = [.. corners.Select( x => places[x.Position] )],
			FaceSizes = [.. sizes],
			FaceMaterials = new int[sizes.Count],
		};
		mesh.Materials.Add( new() { Name = materialName, Path = SourceMaterial.PathOf( Path.ChangeExtension( materialName, ".vmat" ) ) } );
		scene.Nodes.Add( new() { Name = meshName, Local = space.ToTransform() } );
		scene.Meshes.Add( mesh );

		if ( corners.Exists( x => x.Coordinate >= 0 ) )
		{
			var used = Used( corners.Select( x => x.Coordinate ), out var indices );
			mesh.Streams.Add( new( "texcoord", 0, 2 ) { Name = "texcoord$0", Values = [.. used.SelectMany( x => (float[])[coordinates[x].x, 1 - coordinates[x].y] )], Corners = indices } );
		}
		if ( corners.TrueForAll( x => x.Normal >= 0 ) )
		{
			var used = Used( corners.Select( x => x.Normal ), out var indices );
			mesh.Streams.Add( new( "normal", 0, 3 ) { Name = "normal$0", Values = [.. used.SelectMany( x => (float[])[normals[x].x, normals[x].y, normals[x].z] )], Corners = indices } );
		}
		else
		{
			mesh.Streams.Add( SmoothNormals( mesh ) );
		}
		corners.Clear();
		sizes.Clear();
	}

	/// <summary>The values that are used, and each corner's index into those. A corner without one gets the first.</summary>
	static List<int> Used( IEnumerable<int> all, out int[] indices )
	{
		var used = new List<int>();
		var places = new Dictionary<int, int>();
		indices = [.. all.Select( x =>
		{
			if ( x < 0 ) return 0;
			if ( places.TryGetValue( x, out var place ) ) return place;
			places[x] = used.Count;
			used.Add( x );
			return used.Count - 1;
		} )];
		return used;
	}

	/// <summary>Every triangle at a vertex counts the same, whatever its size.</summary>
	static SourceStream SmoothNormals( SourceMesh mesh )
	{
		var sums = new Vector3[mesh.Positions.Length];
		var polygon = new List<Vector3>();
		var triangles = new List<int>();
		var start = 0;
		foreach ( var size in mesh.FaceSizes )
		{
			polygon.Clear();
			triangles.Clear();
			for ( var i = 0; i < size; i++ ) polygon.Add( mesh.Positions[mesh.Corners[start + i]] );
			Triangulation.Add( System.Runtime.InteropServices.CollectionsMarshal.AsSpan( polygon ), triangles );
			for ( var i = 0; i < triangles.Count; i += 3 )
			{
				var normal = Vector3.Cross( polygon[triangles[i + 1]] - polygon[triangles[i]], polygon[triangles[i + 2]] - polygon[triangles[i]] ).Normal;
				for ( var k = 0; k < 3; k++ ) sums[mesh.Corners[start + triangles[i + k]]] += normal;
			}
			start += size;
		}

		var values = new float[sums.Length * 3];
		for ( var i = 0; i < sums.Length; i++ )
		{
			var normal = sums[i].LengthSquared > 0 ? sums[i].Normal : new Vector3( 0, 1, 0 );
			(values[i * 3], values[i * 3 + 1], values[i * 3 + 2]) = (normal.x, normal.y, normal.z);
		}
		return new( "normal", 0, 3 ) { Name = "normal$0", Values = values, Corners = mesh.Corners };
	}
}
