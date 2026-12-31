using System.Runtime.InteropServices;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelMeshes;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>
/// Leaves out triangles of a mesh. Corners it keeps have everything they had: only which of them make triangles changes.
/// </summary>
static class MeshSimplifier
{
	// How much each kind of data matters next to where the surface is
	const float NormalWeight = 0.5f;
	const float TexCoordWeight = 2;

	/// <summary>The normal, the texture coordinates, and the weights when it's skinned.</summary>
	const int PlainAttributes = 5, SkinnedAttributes = 9;

	/// <summary>Corners that have the same of all this are one vertex.</summary>
	/// <param name="Position">Where it is, and how the skin and morph targets move it.</param>
	readonly record struct VertexKey( int Position, int Normal, int TexCoord );

	readonly record struct PositionKey( (int, int, int) Bits, Vector4 Weights, (int, int, int, int) Joints, ulong Motion );

	public static ModelMesh Simplify( ModelMesh model, LodSimplification options, Action<string> warn, out float error )
	{
		var mesh = model.Mesh;
		var slots = Cull( mesh, options.MaterialCulls, warn );
		var (corners, faces) = Triangulate( mesh, slots );

		// Vertices are numbered as triangles use them
		var (normals, texCoords) = (mesh.FindStream( "normal" ), mesh.FindStream( "texcoord" ));
		var (positionIds, normalIds, texCoordIds) = (NumberPositions( mesh, out var weights ), NumberValues( normals ), NumberValues( texCoords ));
		var numbers = new Dictionary<VertexKey, int>( corners.Count / 4 );
		var representatives = new List<int>();
		var triangles = new int[corners.Count];
		for ( var i = 0; i < triangles.Length; i++ )
		{
			var corner = corners[i];
			ref var number = ref CollectionsMarshal.GetValueRefOrAddDefault( numbers, new( positionIds[mesh.Corners[corner]], IdOf( normals, normalIds, corner ), IdOf( texCoords, texCoordIds, corner ) ), out var isKnown );
			if ( !isKnown )
			{
				number = representatives.Count;
				representatives.Add( corner );
			}
			triangles[i] = number;
			representatives[number] = Math.Max( representatives[number], corner );
		}

		var points = new Vector3[representatives.Count];
		var seams = options.KeepTexCoordSeams && texCoords is not null ? new Vector2[points.Length] : null;
		var size = weights is null ? PlainAttributes : SkinnedAttributes;
		var attributes = new float[points.Length * size];
		for ( var i = 0; i < points.Length; i++ )
		{
			var corner = representatives[i];
			var values = attributes.AsSpan( i * size, size );
			points[i] = mesh.Positions[mesh.Corners[corner]];
			Read( normals, corner, values[..3], NormalWeight );
			Read( texCoords, corner, values[3..5], TexCoordWeight );
			if ( seams is not null ) seams[i] = new( values[3], values[4] );
			weights?[mesh.Corners[corner]].CopyTo( values[5..] );
		}

		var rules = new EdgeCollapser.Rules( options.CrossSeams, options.LockBorders, options.PruneParts, options.Regularity switch { <= 0 => 1e-7f, 1 => 1e-2f, _ => 1e-1f } );
		var collapser = new EdgeCollapser( points, attributes, triangles, seams, rules );
		error = collapser.Run( Math.Max( 3, (int)(triangles.Length * options.Reduction) ), options.MaxError );

		var kept = new int[collapser.Corners.Length];
		for ( var i = 0; i < kept.Length; i++ ) kept[i] = representatives[collapser.Corners[i]];
		var materials = new int[kept.Length / 3];
		for ( var i = 0; i < materials.Length; i++ ) materials[i] = slots[mesh.FaceMaterials[faces[collapser.Numbers[i]]]];
		return model.With( Pick( mesh, kept, materials, options.RemoveColors ) );
	}

	/// <summary>Finds which material slot the faces of each go to, or -1 when they're left out.</summary>
	static int[] Cull( SourceMesh mesh, IReadOnlyList<LodSimplification.MaterialCull> culls, Action<string> warn )
	{
		var same = Enumerable.Range( 0, mesh.Materials.Count ).ToArray();
		if ( culls.Count == 0 ) return same;

		var names = mesh.Materials.ConvertAll( x => MaterialNames.Fix( x.ToString() ) );
		var slots = same.ToArray();
		for ( var i = 0; i < slots.Length; i++ )
		{
			var cull = culls.FirstOrDefault( x => IsSlot( i, x.Material ) );
			if ( cull is null ) continue;
			slots[i] = cull.Replacement is null ? -1 : Array.FindIndex( same, x => x != i && IsSlot( x, cull.Replacement ) );
			if ( slots[i] >= 0 || cull.Replacement is null ) continue;
			warn( $"{cull.Material} can't be replaced by {cull.Replacement}, since the mesh doesn't have that" );
			slots[i] = i;
		}
		if ( mesh.FaceMaterials.All( x => slots[x] < 0 ) )
		{
			warn( "Every material of the mesh is to be left out, so they all stay" );
			return same;
		}
		return slots;

		bool IsSlot( int slot, string material ) => names[slot].Equals( MaterialNames.Fix( material ), StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>Splits faces into triangles, those of each material together.</summary>
	/// <returns>Three corners of the mesh for each triangle, and the face each is of.</returns>
	static (List<int> Corners, List<int> Faces) Triangulate( SourceMesh mesh, int[] slots )
	{
		var starts = new int[mesh.FaceSizes.Length];
		for ( var i = 1; i < starts.Length; i++ ) starts[i] = starts[i - 1] + mesh.FaceSizes[i - 1];

		var (corners, faces) = (new List<int>( mesh.Corners.Length ), new List<int>( mesh.FaceSizes.Length ));
		var (polygon, split) = (new List<global::Vector3>(), new List<int>());
		foreach ( var face in Enumerable.Range( 0, starts.Length ).Where( x => slots[mesh.FaceMaterials[x]] >= 0 ).OrderBy( x => slots[mesh.FaceMaterials[x]] ) )
		{
			polygon.Clear();
			split.Clear();
			foreach ( var corner in mesh.Corners.AsSpan( starts[face], mesh.FaceSizes[face] ) ) polygon.Add( mesh.Positions[corner] );
			if ( !Triangulation.Add( CollectionsMarshal.AsSpan( polygon ), split ) ) continue;
			foreach ( var index in split ) corners.Add( starts[face] + index );
			for ( var i = 0; i < split.Count; i += 3 ) faces.Add( face );
		}
		return (corners, faces);
	}

	/// <summary>Numbers positions so that those in the same place that move alike have the same.</summary>
	/// <param name="weights">Gets the weights of each, or null when the mesh isn't skinned.</param>
	static int[] NumberPositions( SourceMesh mesh, out Vector4[] weights )
	{
		var count = mesh.Positions.Length;
		var joints = new (int, int, int, int)[count];
		weights = mesh.Skin is null ? null : ReadSkin( mesh.Skin, joints );
		var motions = MotionsOf( mesh );
		var (ids, numbers) = (new int[count], new Dictionary<PositionKey, int>( count ));
		for ( var i = 0; i < count; i++ )
		{
			var key = new PositionKey( BitsOf( mesh.Positions[i] ), weights is null ? default : weights[i], joints[i], motions is null ? 0 : motions[i] );
			ids[i] = numbers.GetValueOrDefault( key, i );
			if ( ids[i] == i ) numbers.Add( key, i );
		}
		return ids;
	}

	/// <summary>The four heaviest influences of each vertex, lightest first. Those with fewer have zeros in front.</summary>
	static Vector4[] ReadSkin( SourceSkin skin, (int, int, int, int)[] joints )
	{
		var weights = new Vector4[joints.Length];
		Span<int> bones = stackalloc int[4];
		for ( var i = 0; i < weights.Length; i++ )
		{
			var influences = skin.Influences.AsSpan( skin.Starts[i]..skin.Starts[i + 1] );
			bones.Clear();
			for ( var k = 1; k <= Math.Min( influences.Length, 4 ); k++ ) (bones[^k], weights[i][4 - k]) = influences[^k];
			joints[i] = (bones[0], bones[1], bones[2], bones[3]);
		}
		return weights;
	}

	/// <summary>
	/// A number for each position that's the same for those that every morph target moves alike, or null without any. Lips
	/// that touch are in the same place, but only until the mouth opens.
	/// </summary>
	static ulong[] MotionsOf( SourceMesh mesh )
	{
		if ( mesh.Shapes.Count == 0 ) return null;
		var motions = new ulong[mesh.Positions.Length];
		foreach ( var (index, shape) in mesh.Shapes.Index() )
		{
			for ( var i = 0; i < shape.Vertices.Length; i++ )
			{
				ref var motion = ref motions[shape.Vertices[i]];
				motion = (motion ^ (ulong)HashCode.Combine( index, BitsOf( shape.Positions[i] ) )) * 0x100000001B3;
			}
		}
		return motions;
	}

	/// <summary>Numbers the values of a stream so that equal ones have the same.</summary>
	static int[] NumberValues( SourceStream stream )
	{
		if ( stream is null ) return null;
		var ids = new int[stream.Values.Length / stream.Components];
		var numbers = new Dictionary<(int, int, int), int>( ids.Length );
		Span<float> value = stackalloc float[3];
		for ( var i = 0; i < ids.Length; i++ )
		{
			Read( stream, value, i );
			ids[i] = numbers.GetValueOrDefault( BitsOf( new Vector3( value ) ), i );
			if ( ids[i] == i ) numbers.Add( BitsOf( new Vector3( value ) ), i );
		}
		return ids;
	}

	static int IdOf( SourceStream stream, int[] ids, int corner ) => stream is null ? 0 : ids[stream.Corners[corner]];

	/// <summary>Reads the value a corner has in a stream, or 0 when there's none.</summary>
	static void Read( SourceStream stream, int corner, Span<float> value, float weight )
	{
		if ( stream is null ) return;
		Read( stream, value, stream.Corners[corner] );
		foreach ( ref var component in value ) component *= weight;
	}

	static void Read( SourceStream stream, Span<float> value, int index )
	{
		value.Clear();
		var count = Math.Min( stream.Components, value.Length );
		stream.Values.AsSpan( index * stream.Components, count ).CopyTo( value );
	}

	static (int, int, int) BitsOf( Vector3 value ) => (BitConverter.SingleToInt32Bits( value.X ), BitConverter.SingleToInt32Bits( value.Y ), BitConverter.SingleToInt32Bits( value.Z ));

	/// <summary>Makes a mesh of some of the corners of another, three for each triangle. It shares nothing with that one that can change.</summary>
	static SourceMesh Pick( SourceMesh mesh, int[] corners, int[] materials, bool removeColors )
	{
		var sizes = new int[materials.Length];
		sizes.AsSpan().Fill( 3 );
		var picked = new SourceMesh
		{
			Name = mesh.Name,
			Node = mesh.Node,
			Positions = [.. mesh.Positions],
			Corners = Array.ConvertAll( corners, x => mesh.Corners[x] ),
			FaceSizes = sizes,
			FaceMaterials = materials,
			Skin = mesh.Skin,
		};
		picked.Materials.AddRange( mesh.Materials );
		foreach ( var stream in mesh.Streams )
		{
			if ( removeColors && stream.Index == 0 && stream.Semantic.Equals( "color", StringComparison.OrdinalIgnoreCase ) ) continue;
			picked.Streams.Add( stream with { Values = [.. stream.Values], Corners = Array.ConvertAll( corners, x => stream.Corners[x] ) } );
		}

		// Shapes say which corners' normals they change, and each may be several now or none
		var numbers = mesh.Shapes.Exists( x => x.NormalCorners.Length > 0 ) ? new int[mesh.Corners.Length] : [];
		foreach ( var shape in mesh.Shapes )
		{
			for ( var i = 0; i < shape.NormalCorners.Length; i++ ) numbers[shape.NormalCorners[i]] = i + 1;
			var changed = Enumerable.Range( 0, numbers.Length > 0 ? corners.Length : 0 ).Where( x => numbers[corners[x]] > 0 ).ToArray();
			picked.Shapes.Add( new()
			{
				Name = shape.Name,
				Vertices = [.. shape.Vertices],
				Positions = [.. shape.Positions],
				NormalCorners = changed,
				Normals = Array.ConvertAll( changed, x => shape.Normals[numbers[corners[x]] - 1] ),
			} );
			foreach ( var corner in shape.NormalCorners ) numbers[corner] = 0;
		}
		return picked;
	}
}
