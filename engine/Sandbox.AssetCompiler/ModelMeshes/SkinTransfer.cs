using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelMeshes;

/// <summary>
/// Skins a mesh like another. Each vertex moves like the other's nearest one. Where several are as near, as on both sides
/// of a texture seam, it's the one whose texture coordinates are most alike, and then whose normal is.
/// </summary>
static class SkinTransfer
{
	public static void Copy( ModelMesh from, ModelMesh to )
	{
		if ( to.ParentBone is not null ) return;

		var (source, target) = (from.Mesh, to.Mesh);
		if ( from.ParentBone is { } parent )
		{
			var bone = from.Bones.Find( x => x.Name.Equals( parent, StringComparison.OrdinalIgnoreCase ) );
			var count = target.Positions.Length;
			to.SetSkin( new() { Joints = [0], Starts = [.. Enumerable.Range( 0, count + 1 )], Influences = [.. Enumerable.Repeat( (0, 1f), count )] }, [new MeshBone( parent, -1, bone?.Bind ?? Transform.Zero )] );
			return;
		}
		if ( source.Skin is not { } skin || source.Corners.Length == 0 ) return;

		var nearest = new int[target.Positions.Length];
		var (sourceCorners, targetCorners) = (new VertexCorners( source ), new VertexCorners( target ));
		var points = new PointTree( source.Positions, [.. source.Corners.Distinct()] );
		Parallel.For( 0, nearest.Length, () => new List<int>(), ( vertex, _, found ) =>
		{
			points.FindNearest( target.Positions[vertex], found );
			nearest[vertex] = found.Count == 1 ? found[0] : MostAlike( vertex, found );
			return found;
		}, _ => { } );

		var starts = new int[nearest.Length + 1];
		var influences = new List<(int, float)>( nearest.Length * 4 );
		for ( var i = 0; i < nearest.Length; i++ )
		{
			influences.AddRange( skin.Influences.AsSpan( skin.Starts[nearest[i]]..skin.Starts[nearest[i] + 1] ) );
			starts[i + 1] = influences.Count;
		}
		to.SetSkin( new() { Joints = skin.Joints, Starts = starts, Influences = [.. influences] }, from.Bones );

		int MostAlike( int vertex, List<int> candidates )
		{
			candidates.Sort();
			var (best, bestCoordinate, bestNormal) = (candidates[0], float.MaxValue, float.MaxValue);
			foreach ( var corner in targetCorners.Of( vertex ) )
			{
				var (coordinate, normal) = (targetCorners.Coordinate( corner ), targetCorners.Normal( corner ));
				foreach ( var candidate in candidates )
				{
					foreach ( var other in sourceCorners.Of( candidate ) )
					{
						var coordinates = (sourceCorners.Coordinate( other ) - coordinate).LengthSquared;
						if ( coordinates > bestCoordinate ) continue;
						var normals = 1 - Vector3.Dot( sourceCorners.Normal( other ), normal );
						if ( coordinates < bestCoordinate || normals < bestNormal ) (best, bestCoordinate, bestNormal) = (candidate, coordinates, normals);
					}
				}
			}
			return best;
		}
	}

	/// <summary>What the corners at each vertex of a mesh have.</summary>
	sealed class VertexCorners
	{
		readonly int[] starts;
		readonly int[] corners;
		readonly SourceStream coordinates;
		readonly SourceStream normals;

		public VertexCorners( SourceMesh mesh )
		{
			coordinates = mesh.Streams.Find( x => x.Components == 2 && x.Index == 0 && x.Semantic.Equals( "texcoord", StringComparison.OrdinalIgnoreCase ) );
			normals = mesh.Streams.Find( x => x.Components == 3 && x.Index == 0 && x.Semantic.Equals( "normal", StringComparison.OrdinalIgnoreCase ) );

			starts = new int[mesh.Positions.Length + 1];
			foreach ( var vertex in mesh.Corners ) starts[vertex + 1]++;
			for ( var i = 1; i < starts.Length; i++ ) starts[i] += starts[i - 1];
			var next = starts.AsSpan().ToArray();
			corners = new int[mesh.Corners.Length];
			for ( var i = 0; i < corners.Length; i++ ) corners[next[mesh.Corners[i]]++] = i;
		}

		public ReadOnlySpan<int> Of( int vertex ) => corners.AsSpan( starts[vertex]..starts[vertex + 1] );

		public Vector2 Coordinate( int corner )
		{
			if ( coordinates is null ) return default;
			var at = coordinates.Corners[corner] * 2;
			return new( coordinates.Values[at], coordinates.Values[at + 1] );
		}

		public Vector3 Normal( int corner )
		{
			if ( normals is null ) return default;
			var at = normals.Corners[corner] * 3;
			return new Vector3( normals.Values[at], normals.Values[at + 1], normals.Values[at + 2] ).Normal;
		}
	}
}
