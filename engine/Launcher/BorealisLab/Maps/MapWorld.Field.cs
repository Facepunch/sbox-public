using Borealis;
using Borealis.Backend;
using Borealis.Content;
using Borealis.Source2.Models;
using System.Globalization;
using System.Runtime.InteropServices;
using NVector2 = System.Numerics.Vector2;
using NVector3 = System.Numerics.Vector3;
using System.IO;
using System.Text;

namespace Sandbox.BorealisLab.Maps;

/// <summary>
/// <c>-field N</c>: a geometry scaling field. N copies of one static model on a square grid, so the cost of geometry
/// can be timed against how much of it there is. <c>-field-model path</c> picks the model (by default the map's
/// densest static one), <c>-field-spacing S</c> the grid's step (default 1.5 times the model's width),
/// <c>-field-at x,y,z</c> its centre, and <c>-field-only</c> leaves the map's own objects out.
/// <c>-field-export file.gltf</c> writes the model's first LOD and the same grid as glTF, in metres with Y up, for
/// timing the same scene in another renderer.
/// </summary>
internal sealed partial class MapWorld
{
	/// <summary>The main level's models, by path, for the field to choose from.</summary>
	Dictionary<string, ModelFile> levelModels;

	/// <summary>Whether <c>-field-only</c> leaves the map's scene objects and aggregates out.</summary>
	static bool FieldOnly => Args.Has( "-field-only" ) && Args.Int( "-field", 0 ) > 0;

	/// <summary>Copies the field placed, and the triangles of one copy at its first LOD.</summary>
	public (int Copies, long Triangles, float Spacing, Vector3 Centre) Field { get; private set; }

	void AddField( ContentFiles content, bool castShadows )
	{
		var count = Args.Int( "-field", 0 );
		if ( count <= 0 ) return;

		ModelFile file;
		string path = Args.String( "-field-model" );
		if ( path is not null && path.StartsWith( "procedural:rock", StringComparison.OrdinalIgnoreCase ) )
		{
			// procedural:rock[:level]: a displaced icosphere subdivided level times (default 6: 81,920 triangles)
			var level = path.Split( ':' ) is { Length: 3 } parts && int.TryParse( parts[2], out var l ) ? Math.Clamp( l, 1, 9 ) : 6;
			file = ProceduralRock( level );
		}
		else if ( path is not null )
		{
			file = ModelFile.Load( content, path );
		}
		else
		{
			// The densest static prop the map places (world nodes are the map's own chunks, not models a game places)
			var props = (levelModels ?? new()).Where( m => !m.Value.IsSkinned && !m.Value.HasMorphs && !m.Key.Contains( "/worldnodes/", StringComparison.OrdinalIgnoreCase ) )
				.OrderByDescending( m => Lod0Triangles( m.Value ) ).ToArray();
			foreach ( var (name, model) in props.Take( 8 ) ) Console.WriteLine( $"  field candidate: {name} ({Lod0Triangles( model ):n0} triangles, {model.LodCount} LODs)" );
			(path, file) = props.Select( m => (m.Key, m.Value) ).FirstOrDefault();
			if ( file is null )
			{
				Problems.Add( "field: the map places no static model" );
				return;
			}
		}

		foreach ( var material in file.Meshes.SelectMany( m => m.DrawCalls.Select( d => d.Material ) ).Where( x => !string.IsNullOrEmpty( x ) ).Distinct( StringComparer.OrdinalIgnoreCase ) )
			Backend.LoadMaterial( material );

		var mesh = BackendModel.Create( Backend, file );
		var width = MathF.Max( file.Maxs.X - file.Mins.X, file.Maxs.Y - file.Mins.Y );
		var spacing = Args.Float( "-field-spacing", MathF.Max( width * 1.5f, 1 ) );
		var centre = Args.String( "-field-at" ) is { } at ? ParseVector( at ) : Vector3.Zero;
		var side = (int)MathF.Ceiling( MathF.Sqrt( count ) );
		var placements = Placements( count, side, spacing, centre, -file.Mins.Z );

		foreach ( var (position, yaw) in placements )
		{
			var obj = new MeshObject( mesh, new Transform( position, Rotation.FromYaw( yaw ) ) ) { CastShadows = castShadows };
			World.Add( obj );
			meshObjects.Add( obj );
			MeshObjects++;
		}

		var triangles = Lod0Triangles( file );
		Field = (count, triangles, spacing, centre);
		var half = side * spacing * 0.5f;
		Console.WriteLine( $"Field: {count} x {path} ({triangles:n0} triangles at LOD 0, {file.LodCount} LODs), {(long)count * triangles:n0} triangles in all, " +
			$"{side}x{side} every {spacing:0.#} units, {2 * half:0} units across, centred on {Format( centre )}" );

		// The field's view: standing a row back from its near edge, eyes at twice the model's height, looking across its
		// middle, so near copies hide some of those behind them
		var height = MathF.Max( file.Maxs.Z - file.Mins.Z, 1 );
		var eye = centre + new Vector3( -half - spacing, -spacing * 0.5f, height * 2 );
		var look = centre + new Vector3( 0, 0, height * 0.5f );
		FieldView = new MapView( "field", new( eye.x, eye.y, eye.z ), new( look.x, look.y, look.z ), Args.Float( "-camera-fov", 91.5f ), ZFar: MathF.Max( 30000, half * 4 ) );
		var (fe, fl) = (ToGltf( eye ), ToGltf( look ));
		var falconCamera = string.Create( CultureInfo.InvariantCulture, $"{fe.x:0.###},{fe.y:0.###},{fe.z:0.###},{fl.x:0.###},{fl.y:0.###},{fl.z:0.###}" );
		Console.WriteLine( $"Field view: from {Format( eye )} at {Format( look )}; Falcon --camera {falconCamera}" );

		if ( Args.String( "-field-export" ) is { } export )
		{
			ExportField( file, placements, export );
			File.WriteAllText( Path.ChangeExtension( export, ".camera" ), falconCamera );
		}
	}

	/// <summary>The field's own view (<c>-field-view</c> times it in place of the run's views), once a field is placed.</summary>
	public MapView? FieldView { get; private set; }

	static long Lod0Triangles( ModelFile file )
	{
		long triangles = 0;
		for ( int m = 0; m < file.Meshes.Count; m++ )
		{
			if ( file.DrawsAtLod( m, 0 ) && (file.Meshes[m].MeshGroupMask & file.DefaultMeshGroupMask) != 0 ) triangles += file.Meshes[m].TriangleCount;
		}

		return triangles;
	}

	/// <summary>
	/// A rock a metre and a half across: an icosphere subdivided <paramref name="level"/> times, each vertex pushed out by
	/// a sum of sines of its direction, as a compiled model with one LOD (so the device generates its levels, as it does
	/// for any model without authored ones). Positions, float normals, uvs and tangents.
	/// </summary>
	static ModelFile ProceduralRock( int level )
	{
		var positions = new List<NVector3>();
		var triangles = new List<int>();
		float t = (1 + MathF.Sqrt( 5 )) / 2;
		foreach ( var v in new (float, float, float)[] { (-1, t, 0), (1, t, 0), (-1, -t, 0), (1, -t, 0), (0, -1, t), (0, 1, t), (0, -1, -t), (0, 1, -t), (t, 0, -1), (t, 0, 1), (-t, 0, -1), (-t, 0, 1) } )
			positions.Add( NVector3.Normalize( new( v.Item1, v.Item2, v.Item3 ) ) );
		triangles.AddRange( [0, 11, 5, 0, 5, 1, 0, 1, 7, 0, 7, 10, 0, 10, 11, 1, 5, 9, 5, 11, 4, 11, 10, 2, 10, 7, 6, 7, 1, 8, 3, 9, 4, 3, 4, 2, 3, 2, 6, 3, 6, 8, 3, 8, 9, 4, 9, 5, 2, 4, 11, 6, 2, 10, 8, 6, 7, 9, 8, 1] );

		for ( int s = 0; s < level; s++ )
		{
			var middles = new Dictionary<long, int>();
			int Middle( int a, int b )
			{
				var key = ((long)Math.Min( a, b ) << 32) | (uint)Math.Max( a, b );
				if ( middles.TryGetValue( key, out var at ) ) return at;
				positions.Add( NVector3.Normalize( positions[a] + positions[b] ) );
				return middles[key] = positions.Count - 1;
			}

			var next = new List<int>( triangles.Count * 4 );
			for ( int i = 0; i < triangles.Count; i += 3 )
			{
				int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
				int ab = Middle( a, b ), bc = Middle( b, c ), ca = Middle( c, a );
				next.AddRange( [a, ab, ca, b, bc, ab, c, ca, bc, ab, bc, ca] );
			}

			triangles = next;
		}

		// Displaced: a few octaves of sines of the direction, a lumpy rock 30 units in radius on average
		const float radius = 30;
		for ( int i = 0; i < positions.Count; i++ )
		{
			var d = positions[i];
			float h = 0, f = 1.7f, a = 0.18f;
			for ( int o = 0; o < 5; o++ )
			{
				h += a * MathF.Sin( f * d.X + 1.3f * o ) * MathF.Sin( f * d.Y + 2.1f * o ) * MathF.Sin( f * d.Z + 0.7f * o );
				f *= 2.3f;
				a *= 0.5f;
			}

			positions[i] = d * radius * (1 + h);
		}

		// Flat-ish rock: squashed in z and sitting on its base
		for ( int i = 0; i < positions.Count; i++ ) positions[i] = positions[i] * new NVector3( 1, 1, 0.7f );

		var normals = new NVector3[positions.Count];
		for ( int i = 0; i < triangles.Count; i += 3 )
		{
			var (a, b, c) = (triangles[i], triangles[i + 1], triangles[i + 2]);
			var n = NVector3.Cross( positions[b] - positions[a], positions[c] - positions[a] );
			normals[a] += n;
			normals[b] += n;
			normals[c] += n;
		}

		const int stride = 48;
		var data = new byte[positions.Count * stride];
		var mins = new NVector3( float.MaxValue );
		var maxs = new NVector3( float.MinValue );
		for ( int i = 0; i < positions.Count; i++ )
		{
			var p = positions[i];
			var n = NVector3.Normalize( normals[i] );
			var tangent = NVector3.Normalize( MathF.Abs( n.Z ) < 0.9f ? NVector3.Cross( NVector3.UnitZ, n ) : NVector3.UnitX );
			var dir = NVector3.Normalize( p );
			var uv = new NVector2( MathF.Atan2( dir.Y, dir.X ) / MathF.Tau + 0.5f, MathF.Acos( Math.Clamp( dir.Z, -1, 1 ) ) / MathF.PI );
			var span = MemoryMarshal.Cast<byte, float>( data.AsSpan( i * stride, stride ) );
			(span[0], span[1], span[2]) = (p.X, p.Y, p.Z);
			(span[3], span[4], span[5]) = (n.X, n.Y, n.Z);
			(span[6], span[7]) = (uv.X, uv.Y);
			(span[8], span[9], span[10], span[11]) = (tangent.X, tangent.Y, tangent.Z, 1);
			mins = NVector3.Min( mins, p );
			maxs = NVector3.Max( maxs, p );
		}

		var indices = triangles.Select( x => (uint)x ).ToArray();
		Borealis.Source2.Models.VertexField[] fields =
		[
			new( "POSITION", 0, ColorFormat.R32G32B32_FLOAT, 0, 0, false, 0 ),
			new( "NORMAL", 0, ColorFormat.R32G32B32_FLOAT, 12, 0, false, 0 ),
			new( "TEXCOORD", 0, ColorFormat.R32G32_FLOAT, 24, 0, false, 0 ),
			new( "TANGENT", 0, ColorFormat.R32G32B32A32_FLOAT, 32, 0, false, 0 ),
		];

		var draw = new MeshDrawCall
		{
			Primitive = PrimitiveKind.Triangles,
			VertexCount = positions.Count,
			IndexCount = indices.Length,
			Material = "materials/dev/primary_white.vmat",
			Tint = NVector3.One,
			VertexBuffers = [(0, 0)],
			IndexBuffer = (0, 0),
			CullDataIndex = -1,
		};

		var mesh = new ModelMesh
		{
			Name = "rock",
			MeshGroupMask = 1,
			LodMask = 1,
			Mins = mins,
			Maxs = maxs,
			VertexBuffers = [new MeshVertexBuffer( positions.Count, stride, fields, data )],
			IndexBuffers = [new MeshIndexBuffer( indices.Length, 4, MemoryMarshal.AsBytes( indices.AsSpan() ).ToArray() )],
			DrawCalls = [draw],
			Bones = [],
		};

		return ModelFile.Static( $"procedural/rock_{level}", [mesh], mins, maxs );
	}

	/// <summary>A square grid, filled row by row from one corner, each copy turned by a yaw from its index's hash.</summary>
	static List<(Vector3 Position, float Yaw)> Placements( int count, int side, float spacing, Vector3 centre, float lift )
	{
		var list = new List<(Vector3, float)>( count );
		var origin = centre - new Vector3( (side - 1) * spacing * 0.5f, (side - 1) * spacing * 0.5f, 0 );
		for ( int i = 0; i < count; i++ )
		{
			uint h = (uint)i * 2654435761u;
			h ^= h >> 15;
			h *= 2246822519u;
			h ^= h >> 13;
			var yaw = (h % 360u) * 1.0f;
			list.Add( (origin + new Vector3( (i % side) * spacing, (i / side) * spacing, lift ), yaw) );
		}

		return list;
	}

	/// <summary>
	/// The model's first LOD (default mesh groups) as one glTF mesh, and a node per copy under a root that turns s&amp;box's
	/// Z-up inches into glTF's Y-up metres. Normals are the faces' area-weighted averages.
	/// </summary>
	void ExportField( ModelFile file, List<(Vector3 Position, float Yaw)> placements, string path )
	{
		var positions = new List<float>();
		var indices = new List<uint>();
		for ( int m = 0; m < file.Meshes.Count; m++ )
		{
			var mesh = file.Meshes[m];
			if ( !file.DrawsAtLod( m, 0 ) || (mesh.MeshGroupMask & file.DefaultMeshGroupMask) == 0 ) continue;
			foreach ( var draw in mesh.DrawCalls )
			{
				if ( draw.IndexCount <= 0 || draw.VertexBuffers.Count == 0 ) continue;
				var (vb, vbOffset) = draw.VertexBuffers[0];
				var vertices = mesh.VertexBuffers[vb];
				if ( vertices.Find( "POSITION" ) is not { } field ) continue;
				var (ib, ibOffset) = draw.IndexBuffer;
				var source = mesh.IndexBuffers[ib];
				var firstVertex = vbOffset / vertices.Stride + draw.BaseVertex;
				var firstIndex = ibOffset / source.Size + draw.StartIndex;

				// The draw's vertices, remapped densely
				var remap = new Dictionary<uint, uint>();
				for ( int i = 0; i < draw.IndexCount; i++ )
				{
					var v = (uint)firstVertex + source[firstIndex + i];
					if ( !remap.TryGetValue( v, out var at ) )
					{
						at = (uint)(positions.Count / 3);
						var p = vertices.Read( field, (int)v );
						positions.Add( p.X );
						positions.Add( p.Y );
						positions.Add( p.Z );
						remap[v] = at;
					}

					indices.Add( at );
				}
			}
		}

		var normals = new float[positions.Count];
		for ( int t = 0; t + 2 < indices.Count; t += 3 )
		{
			Vector3 P( uint i ) => new( positions[(int)i * 3], positions[(int)i * 3 + 1], positions[(int)i * 3 + 2] );
			var (a, b, c) = (indices[t], indices[t + 1], indices[t + 2]);
			var n = Vector3.Cross( P( b ) - P( a ), P( c ) - P( a ) );
			foreach ( var i in (ReadOnlySpan<uint>)[a, b, c] )
			{
				normals[i * 3] += n.x;
				normals[i * 3 + 1] += n.y;
				normals[i * 3 + 2] += n.z;
			}
		}

		for ( int i = 0; i < normals.Length; i += 3 )
		{
			var n = new Vector3( normals[i], normals[i + 1], normals[i + 2] );
			n = n.Length > 0 ? n.Normal : Vector3.Up;
			(normals[i], normals[i + 1], normals[i + 2]) = (n.x, n.y, n.z);
		}

		var min = new float[] { float.MaxValue, float.MaxValue, float.MaxValue };
		var max = new float[] { float.MinValue, float.MinValue, float.MinValue };
		for ( int i = 0; i < positions.Count; i++ )
		{
			min[i % 3] = MathF.Min( min[i % 3], positions[i] );
			max[i % 3] = MathF.Max( max[i % 3], positions[i] );
		}

		var bytes = new byte[positions.Count * 4 * 2 + indices.Count * 4];
		Buffer.BlockCopy( positions.ToArray(), 0, bytes, 0, positions.Count * 4 );
		Buffer.BlockCopy( normals, 0, bytes, positions.Count * 4, normals.Length * 4 );
		Buffer.BlockCopy( indices.ToArray(), 0, bytes, positions.Count * 8, indices.Count * 4 );

		static string F( float v ) => v.ToString( "R", CultureInfo.InvariantCulture );
		var json = new StringBuilder();
		json.Append( "{\"asset\":{\"version\":\"2.0\",\"generator\":\"BorealisLab -field-export\"}," );
		json.Append( "\"scene\":0,\"scenes\":[{\"nodes\":[0]}]," );
		json.Append( "\"nodes\":[{\"name\":\"field\",\"rotation\":[-0.70710678,0,0,0.70710678],\"scale\":[0.0254,0.0254,0.0254],\"children\":[" );
		json.Append( string.Join( ",", Enumerable.Range( 1, placements.Count ) ) );
		json.Append( "]}" );
		foreach ( var (p, yaw) in placements )
		{
			var half = yaw * MathF.PI / 360;
			json.Append( $",{{\"mesh\":0,\"translation\":[{F( p.x )},{F( p.y )},{F( p.z )}],\"rotation\":[0,0,{F( MathF.Sin( half ) )},{F( MathF.Cos( half ) )}]}}" );
		}

		json.Append( "],\"meshes\":[{\"name\":\"" + Path.GetFileNameWithoutExtension( file.Name ?? "model" ) + "\",\"primitives\":[{\"attributes\":{\"POSITION\":0,\"NORMAL\":1},\"indices\":2,\"material\":0}]}]," );
		json.Append( "\"materials\":[{\"name\":\"field\",\"pbrMetallicRoughness\":{\"baseColorFactor\":[0.8,0.8,0.8,1],\"metallicFactor\":0,\"roughnessFactor\":0.8}}]," );
		var vertexCount = positions.Count / 3;
		json.Append( $"\"accessors\":[{{\"bufferView\":0,\"componentType\":5126,\"count\":{vertexCount},\"type\":\"VEC3\",\"min\":[{F( min[0] )},{F( min[1] )},{F( min[2] )}],\"max\":[{F( max[0] )},{F( max[1] )},{F( max[2] )}]}}," );
		json.Append( $"{{\"bufferView\":1,\"componentType\":5126,\"count\":{vertexCount},\"type\":\"VEC3\"}}," );
		json.Append( $"{{\"bufferView\":2,\"componentType\":5125,\"count\":{indices.Count},\"type\":\"SCALAR\"}}]," );
		json.Append( $"\"bufferViews\":[{{\"buffer\":0,\"byteOffset\":0,\"byteLength\":{positions.Count * 4},\"target\":34962}}," );
		json.Append( $"{{\"buffer\":0,\"byteOffset\":{positions.Count * 4},\"byteLength\":{positions.Count * 4},\"target\":34962}}," );
		json.Append( $"{{\"buffer\":0,\"byteOffset\":{positions.Count * 8},\"byteLength\":{indices.Count * 4},\"target\":34963}}]," );
		var bin = Path.ChangeExtension( Path.GetFileName( path ), ".bin" );
		json.Append( $"\"buffers\":[{{\"uri\":\"{bin}\",\"byteLength\":{bytes.Length}}}]}}" );

		Directory.CreateDirectory( Path.GetDirectoryName( Path.GetFullPath( path ) ) );
		File.WriteAllBytes( Path.ChangeExtension( path, ".bin" ), bytes );
		File.WriteAllText( path, json.ToString() );
		Console.WriteLine( $"Field exported to {Path.GetFullPath( path )}: {vertexCount:n0} vertices, {indices.Count / 3:n0} triangles a copy, {placements.Count} copies" );
	}

	/// <summary>A point in s&amp;box's space as glTF's (Y up, metres), for another renderer's camera.</summary>
	public static Vector3 ToGltf( Vector3 p ) => new Vector3( p.x, p.z, -p.y ) * 0.0254f;

	static Vector3 ParseVector( string text )
	{
		var v = text.Split( ',' ).Select( x => float.Parse( x, CultureInfo.InvariantCulture ) ).ToArray();
		return new Vector3( v[0], v[1], v[2] );
	}

	static string Format( Vector3 v ) => string.Create( CultureInfo.InvariantCulture, $"{v.x:0.#},{v.y:0.#},{v.z:0.#}" );
}
