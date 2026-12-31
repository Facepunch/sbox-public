using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>Which side of what a mesh takes up is moved to the origin.</summary>
enum MeshAlignment
{
	None,
	Min,
	Center,
	Max,
}

/// <summary>How a model file's meshes are brought into a model.</summary>
readonly record struct MeshPlacement()
{
	public float Scale { get; init; } = 1;
	public Rotation Rotation { get; init; } = Rotation.Identity;

	/// <summary>In the file's units.</summary>
	public Vector3 Offset { get; init; }

	public (MeshAlignment X, MeshAlignment Y, MeshAlignment Z) Align { get; init; }
}

/// <summary>Makes one mesh in a model's space of several on the nodes of a file.</summary>
static class MeshMerge
{
	/// <summary>
	/// Merges meshes, each following the last. The result's skin has the scene's nodes as its joints, so those are the
	/// <see cref="MeshDescription.Joints"/> to go with it.
	/// </summary>
	/// <param name="material">The .vmat each material is.</param>
	public static SourceMesh Merge( SourceScene scene, IReadOnlyList<SourceMesh> meshes, in MeshPlacement placement, Func<SourceMaterial, string> material )
	{
		var positions = new List<Vector3>();
		var corners = new List<int>();
		var faceSizes = new List<int>();
		var faceMaterials = new List<int>();
		var materials = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var shapes = new Dictionary<string, List<SourceShape>>( StringComparer.OrdinalIgnoreCase );
		var streams = new Streams( meshes );
		var skin = meshes.Any( x => x.Skin is not null ) ? new Skin() : null;
		foreach ( var mesh in meshes )
		{
			var world = scene.WorldOf( mesh.Node );
			var (firstPosition, firstCorner) = (positions.Count, corners.Count);
			foreach ( var position in mesh.Positions ) positions.Add( world.PointToWorld( position ) );
			foreach ( var corner in mesh.Corners ) corners.Add( firstPosition + corner );
			faceSizes.AddRange( mesh.FaceSizes );

			var slots = mesh.Materials.ConvertAll( x => Number( materials, material( x ) ) );
			if ( slots.Count == 0 ) slots.Add( Number( materials, SourceMaterial.Error ) );
			for ( var i = 0; i < mesh.FaceSizes.Length; i++ ) faceMaterials.Add( slots[i < mesh.FaceMaterials.Length ? mesh.FaceMaterials[i] : 0] );

			streams.Add( mesh, world.Rotation );
			skin?.Add( mesh );
			foreach ( var shape in mesh.Shapes )
			{
				if ( !shapes.TryGetValue( shape.Name, out var parts ) ) shapes[shape.Name] = parts = [];
				parts.Add( new SourceShape
				{
					Name = shape.Name,
					Vertices = Array.ConvertAll( shape.Vertices, x => firstPosition + x ),
					Positions = Array.ConvertAll( shape.Positions, x => world.Rotation * x ),
					NormalCorners = Array.ConvertAll( shape.NormalCorners, x => firstCorner + x ),
					Normals = Array.ConvertAll( shape.Normals, x => world.Rotation * x ),
				} );
			}
		}

		var merged = new SourceMesh
		{
			Name = meshes.Count > 0 ? meshes[0].Name : "",
			Positions = [.. positions],
			Corners = [.. corners],
			FaceSizes = [.. faceSizes],
			FaceMaterials = [.. faceMaterials],
			Skin = skin?.ToSkin( scene.Nodes.Count ),
		};
		merged.Materials.AddRange( materials.OrderBy( x => x.Value ).Select( x => new SourceMaterial { Name = x.Key, Path = x.Key } ) );
		merged.Streams.AddRange( streams.ToStreams() );
		merged.Shapes.AddRange( shapes.Values.Select( Join ) );
		Place( merged, placement );
		return merged;
	}

	/// <summary>
	/// Gives a mesh other materials. Slots that end up with the same one stay apart, so do this after merging rather than
	/// while: it decides the order they're drawn in.
	/// </summary>
	public static void Rename( SourceMesh mesh, Func<string, string> material )
	{
		for ( var i = 0; i < mesh.Materials.Count; i++ )
		{
			var name = material( mesh.Materials[i].ToString() );
			mesh.Materials[i] = new() { Name = name, Path = name };
		}
	}

	/// <summary>Resizes and mirrors a mesh about the model's origin. Faces that would be inside out are turned around.</summary>
	/// <param name="scale">How many times as big it is along each axis, less than 0 to mirror it.</param>
	public static void Resize( SourceMesh mesh, Vector3 scale )
	{
		Move( mesh, x => x * scale, x => x / scale, scale.x * scale.y * scale.z < 0 ? -1 : 1 );
		if ( scale.x * scale.y * scale.z >= 0 ) return;

		// Each face keeps its first corner. What its corners have moves with them, so shapes' corners stay right too.
		var swaps = Enumerable.Range( 0, mesh.Corners.Length ).ToArray();
		for ( var (face, first) = (0, 0); face < mesh.FaceSizes.Length; first += mesh.FaceSizes[face++] ) Array.Reverse( swaps, first + 1, mesh.FaceSizes[face] - 1 );
		mesh.Corners = Array.ConvertAll( swaps, x => mesh.Corners[x] );
		for ( var i = 0; i < mesh.Streams.Count; i++ )
		{
			var corners = mesh.Streams[i].Corners;
			mesh.Streams[i] = mesh.Streams[i] with { Corners = Array.ConvertAll( swaps, x => corners[x] ) };
		}
		for ( var i = 0; i < mesh.Shapes.Count; i++ )
		{
			var shape = mesh.Shapes[i];
			mesh.Shapes[i] = new()
			{
				Name = shape.Name,
				Vertices = shape.Vertices,
				Positions = shape.Positions,
				NormalCorners = Array.ConvertAll( shape.NormalCorners, x => swaps[x] ),
				Normals = shape.Normals,
			};
		}
	}

	static void Place( SourceMesh mesh, MeshPlacement placement )
	{
		var bounds = mesh.Positions.Length > 0 ? BBox.FromPoints( mesh.Positions ) : default;
		var align = new Vector3( Side( placement.Align.X, bounds.Mins.x, bounds.Maxs.x ), Side( placement.Align.Y, bounds.Mins.y, bounds.Maxs.y ), Side( placement.Align.Z, bounds.Mins.z, bounds.Maxs.z ) );
		var (scale, rotation, offset) = (placement.Scale, placement.Rotation, (placement.Offset - align) * placement.Scale);
		Move( mesh, x => rotation * x * scale, x => rotation * x * MathF.Sign( scale ), 1 );
		for ( var i = 0; i < mesh.Positions.Length; i++ ) mesh.Positions[i] += offset;

		static float Side( MeshAlignment side, float min, float max ) => side switch
		{
			MeshAlignment.Min => min,
			MeshAlignment.Center => (min + max) * 0.5f,
			MeshAlignment.Max => max,
			_ => 0,
		};
	}

	/// <summary>Changes everything that has a direction.</summary>
	/// <param name="vector">What happens to a position, or the difference between two.</param>
	/// <param name="normal">What happens to something at a right angle to the surface, apart from its length.</param>
	/// <param name="handedness">-1 when that turns a mesh into its mirror image.</param>
	static void Move( SourceMesh mesh, Func<Vector3, Vector3> vector, Func<Vector3, Vector3> normal, int handedness )
	{
		for ( var i = 0; i < mesh.Positions.Length; i++ ) mesh.Positions[i] = vector( mesh.Positions[i] );
		foreach ( var stream in mesh.Streams )
		{
			var values = stream.Values;
			var isTangent = Is( stream, "tangent" );
			if ( stream.Components < 3 || !(isTangent || Is( stream, "normal" ) || Is( stream, "bentnormal" )) ) continue;
			for ( var i = 0; i + 2 < values.Length; i += stream.Components )
			{
				var value = new Vector3( values[i], values[i + 1], values[i + 2] );
				value = (isTangent ? vector( value ) : normal( value )).Normal;
				(values[i], values[i + 1], values[i + 2]) = (value.x, value.y, value.z);
				if ( isTangent && stream.Components == 4 ) values[i + 3] *= handedness;
			}
		}
		foreach ( var shape in mesh.Shapes )
		{
			for ( var i = 0; i < shape.Positions.Length; i++ ) shape.Positions[i] = vector( shape.Positions[i] );

			// How long these are matters, as they're added to normals that are 1 long
			for ( var i = 0; i < shape.Normals.Length; i++ ) shape.Normals[i] = normal( shape.Normals[i] ).Normal * shape.Normals[i].Length;
		}
	}

	static bool Is( SourceStream stream, string semantic ) => string.Equals( stream.Semantic, semantic, StringComparison.OrdinalIgnoreCase );

	static int Number( Dictionary<string, int> numbers, string name )
	{
		if ( !numbers.TryGetValue( name, out var number ) ) numbers.Add( name, number = numbers.Count );
		return number;
	}

	static SourceShape Join( List<SourceShape> parts ) => parts.Count == 1 ? parts[0] : new()
	{
		Name = parts[0].Name,
		Vertices = [.. parts.SelectMany( x => x.Vertices )],
		Positions = [.. parts.SelectMany( x => x.Positions )],
		NormalCorners = [.. parts.SelectMany( x => x.NormalCorners )],
		Normals = [.. parts.SelectMany( x => x.Normals )],
	};

	/// <summary>Every stream any of the meshes has. Those a mesh lacks are 0 on it.</summary>
	sealed class Streams
	{
		readonly List<(SourceStream Stream, List<float> Values, List<int> Corners)> all = [];

		public Streams( IReadOnlyList<SourceMesh> meshes )
		{
			foreach ( var stream in meshes.SelectMany( x => x.Streams ) )
			{
				var known = all.FindIndex( x => x.Stream.Index == stream.Index && Is( x.Stream, stream.Semantic ) );
				if ( known < 0 ) all.Add( (stream, [], []) );
				else if ( all[known].Stream.Components < stream.Components ) all[known] = (stream, [], []);
			}
		}

		public void Add( SourceMesh mesh, Rotation rotation )
		{
			foreach ( var (stream, values, corners) in all )
			{
				var first = values.Count / stream.Components;
				if ( mesh.FindStream( stream.Semantic, stream.Index ) is not { } own )
				{
					corners.AddRange( Enumerable.Repeat( first, mesh.Corners.Length ) );
					values.AddRange( new float[stream.Components] );
					continue;
				}

				foreach ( var corner in own.Corners ) corners.Add( first + corner );
				var turns = own.Components >= 3 && (Is( own, "normal" ) || Is( own, "tangent" ) || Is( own, "bentnormal" ));
				for ( var i = 0; i + own.Components <= own.Values.Length; i += own.Components )
				{
					var value = own.Values.AsSpan( i, own.Components );
					if ( turns )
					{
						var turned = rotation * new Vector3( value[0], value[1], value[2] );
						values.AddRange( turned.x, turned.y, turned.z );
						values.AddRange( value[3..] );
					}
					else values.AddRange( value );
					for ( var missing = own.Components; missing < stream.Components; missing++ ) values.Add( 0 );
				}
			}
		}

		public IEnumerable<SourceStream> ToStreams() => all.Select( x => x.Stream with { Values = [.. x.Values], Corners = [.. x.Corners] } );
	}

	/// <summary>
	/// The skins of all the meshes. Vertices of a mesh without one have no influences, and ones without weights in a mesh with
	/// one move with its first joint.
	/// </summary>
	sealed class Skin
	{
		readonly List<int> starts = [0];
		readonly List<(int, float)> influences = [];

		public void Add( SourceMesh mesh )
		{
			if ( mesh.Skin is not { } skin )
			{
				starts.AddRange( Enumerable.Repeat( influences.Count, mesh.Positions.Length ) );
				return;
			}
			for ( var i = 0; i < mesh.Positions.Length; i++ )
			{
				for ( var k = skin.Starts[i]; k < skin.Starts[i + 1]; k++ ) influences.Add( (skin.Joints[skin.Influences[k].Joint], skin.Influences[k].Weight) );
				if ( skin.IsLoose( i ) && skin.Joints.Length > 0 ) influences.Add( (skin.Joints[0], 1) );
				starts.Add( influences.Count );
			}
		}

		public SourceSkin ToSkin( int nodes ) => new() { Joints = [.. Enumerable.Range( 0, nodes )], Starts = [.. starts], Influences = [.. influences] };
	}
}
