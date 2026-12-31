using HalfEdgeMesh;
using System.Runtime.InteropServices;

namespace Editor.MeshEditor;

partial class FaceTool
{
	enum AlignEdgeUV
	{
		None,
		U,
		V
	}

	static int ComputeHotspotUVsForFaces( PolygonMesh mesh, Transform transform, FaceHandle[] faces, Material material, RectEditor.RectAssetData layout, Vector2 mappingSize, bool perFace, bool useTiling, bool conforming, bool allowMirrorHorizontal, bool allowMirrorVertical )
	{
		var mapped = new List<FaceHandle>( faces.Length );
		List<List<FaceHandle>> faceIslands = [];
		if ( perFace )
		{
			for ( int iFace = 0; iFace < faces.Length; ++iFace )
			{
				faceIslands.Add( [faces[iFace]] );
			}
		}
		else
		{
			mesh.SplitFacesIntoIslandsForUVMapping( faces, out faceIslands );
		}

		foreach ( var island in faceIslands )
		{
			var align = FindBestAlignmentEdge( mesh, transform, island, out var edgeA, out var edgeB );

			if ( align == AlignEdgeUV.None ) continue;

			mesh.GenerateUVsForFaces( CollectionsMarshal.AsSpan( island ), conforming ? 2 : 0, (int)align, edgeA, edgeB, out var faceVertices, out var uvs );
			if ( uvs is not { Count: > 0 } || uvs.Any( uv => !uv.IsFinite ) ) continue;

			ScaleUVsToWorldSpace( mesh, transform, island, align, edgeA, edgeB, faceVertices, uvs );
			ComputeUVBounds( uvs, out var min, out var max );
			ComputeCurrentSubrectForVertices( mesh, faceVertices, out var subMin, out var subMax );
			if ( !layout.TryFindSubrect( max - min, mappingSize, subMin, subMax, useTiling, out var rect ) ) continue;

			if ( rect.Rotated )
			{
				for ( int i = 0; i < uvs.Count; i++ )
					uvs[i] = uvs[i].Perpendicular;

				ComputeUVBounds( uvs, out min, out max );
			}

			var scale = (rect.Max - rect.Min) / (max - min);
			var offset = rect.Min;
			if ( rect.TileU )
			{
				scale.x = scale.y * mappingSize.y / mappingSize.x;
				offset.x = Random.Shared.NextSingle();
			}
			else if ( rect.TileV )
			{
				scale.y = scale.x * mappingSize.x / mappingSize.y;
				offset.y = Random.Shared.NextSingle();
			}

			for ( int i = 0; i < uvs.Count; i++ )
				uvs[i] = offset + (uvs[i] - min) * scale;

			if ( allowMirrorHorizontal || allowMirrorVertical )
				RandomlyMirrorUVs( uvs, allowMirrorHorizontal, allowMirrorVertical );

			foreach ( var face in island )
				mesh.SetFaceMaterial( face, material );
			ApplyUVsToFaceVertices( mesh, faceVertices, uvs );
			mapped.AddRange( island );
		}

		if ( mapped.Count > 0 ) mesh.ComputeFaceTextureParametersFromCoordinates( mapped );
		return mapped.Count;
	}

	static void RandomlyMirrorUVs( List<Vector2> uvs, bool allowMirrorHorizontal, bool allowMirrorVertical )
	{
		var flipU = allowMirrorHorizontal && Random.Shared.Float( 0.0f, 1.0f ) >= 0.5f;
		var flipV = allowMirrorVertical && Random.Shared.Float( 0.0f, 1.0f ) >= 0.5f;
		if ( !flipU && !flipV ) return;

		ComputeUVBounds( uvs, out var min, out var max );

		for ( int i = 0; i < uvs.Count; ++i )
		{
			var uv = uvs[i];

			if ( flipU )
			{
				uv.x = max.x - (uv.x - min.x);
			}

			if ( flipV )
			{
				uv.y = max.y - (uv.y - min.y);
			}

			uvs[i] = uv;
		}
	}

	static void ApplyUVsToFaceVertices( PolygonMesh pMesh, List<HalfEdgeHandle> faceVertices, List<Vector2> uvs )
	{
		for ( var i = 0; i < faceVertices.Count; ++i )
			pMesh.SetTextureCoord( faceVertices[i], uvs[i] );
	}

	static void ScaleUVs( List<Vector2> uvs, Vector2 scale )
	{
		for ( int i = 0; i < uvs.Count; ++i )
			uvs[i] *= scale;
	}

	static void ComputeCurrentSubrectForVertices( PolygonMesh mesh, List<HalfEdgeHandle> faceVertices, out Vector2 min, out Vector2 max )
	{
		min = max = mesh.GetTextureCoord( faceVertices[0] );
		foreach ( var vertex in faceVertices )
		{
			var uv = mesh.GetTextureCoord( vertex );
			min = Vector2.Min( min, uv );
			max = Vector2.Max( max, uv );
		}

		var offset = new Vector2( MathF.Floor( min.x ), MathF.Floor( min.y ) );
		min -= offset;
		max -= offset;
	}

	static void ComputeUVBounds( List<Vector2> uvs, out Vector2 min, out Vector2 max )
	{
		min = new( float.MaxValue, float.MaxValue );
		max = new( -float.MaxValue, -float.MaxValue );

		for ( var i = 0; i < uvs.Count; ++i )
		{
			var uv = uvs[i];
			min = new( uv.x < min.x ? uv.x : min.x, uv.y < min.y ? uv.y : min.y );
			max = new( uv.x > max.x ? uv.x : max.x, uv.y > max.y ? uv.y : max.y );
		}
	}

	static bool ScaleUVsOnAxisToMatchWorldSpace( AlignEdgeUV axis, int a, int b, List<Vector3> positions, List<Vector2> uvs )
	{
		if ( axis == AlignEdgeUV.None ) return false;

		if ( (uint)a >= (uint)positions.Count || (uint)b >= (uint)positions.Count ||
			 (uint)a >= (uint)uvs.Count || (uint)b >= (uint)uvs.Count )
			return false;

		var desiredLenSq = positions[a].DistanceSquared( positions[b] );

		var d = uvs[a] - uvs[b];
		const float eps = 1e-8f;

		if ( axis == AlignEdgeUV.U )
		{
			var denom = MathF.Abs( d.x );
			if ( denom < eps ) return false;

			var scale = MathF.Sqrt( MathF.Max( 0f, desiredLenSq - d.y * d.y ) ) / denom;
			ScaleUVs( uvs, new Vector2( scale, 1f ) );
			return true;
		}

		if ( axis == AlignEdgeUV.V )
		{
			var denom = MathF.Abs( d.y );
			if ( denom < eps ) return false;

			var scale = MathF.Sqrt( MathF.Max( 0f, desiredLenSq - d.x * d.x ) ) / denom;
			ScaleUVs( uvs, new Vector2( 1f, scale ) );
			return true;
		}

		return false;
	}

	static bool ScaleUVsToWorldSpace( PolygonMesh mesh, Transform transform, List<FaceHandle> faces, AlignEdgeUV axis, HalfEdgeHandle alignedA, HalfEdgeHandle alignedB, List<HalfEdgeHandle> faceVertices, List<Vector2> uvs )
	{
		if ( axis == AlignEdgeUV.None ) return false;

		var positions = new List<Vector3>( faceVertices.Count );
		var faceVertexToUv = new Dictionary<HalfEdgeHandle, int>( faceVertices.Count );

		for ( var i = 0; i < faceVertices.Count; ++i )
		{
			var vert = mesh.GetVertexConnectedToFaceVertex( faceVertices[i] );
			mesh.GetVertexPosition( vert, transform, out var pos );
			positions.Add( pos );
			faceVertexToUv[faceVertices[i]] = i;
		}

		var iA = faceVertexToUv.TryGetValue( alignedA, out var a ) ? a : -1;
		var iB = faceVertexToUv.TryGetValue( alignedB, out var b ) ? b : -1;
		if ( !ScaleUVsOnAxisToMatchWorldSpace( axis, iA, iB, positions, uvs ) ) return false;

		var ortho = axis == AlignEdgeUV.U ? AlignEdgeUV.V : AlignEdgeUV.U;
		var best = 0.01f;
		var bestA = -1;
		var bestB = -1;

		for ( var i = 0; i < faces.Count; ++i )
		{
			mesh.GetFaceVerticesConnectedToFace( faces[i], out var verts );

			for ( var j = 0; j < verts.Length; ++j )
			{
				var fa = verts[j];
				var fb = verts[(j + 1) % verts.Length];

				var ua = faceVertexToUv.TryGetValue( fa, out a ) ? a : -1;
				var ub = faceVertexToUv.TryGetValue( fb, out b ) ? b : -1;
				if ( ua < 0 || ub < 0 ) continue;

				var dir = (uvs[ub] - uvs[ua]).Normal;
				var align = MathF.Abs( ortho == AlignEdgeUV.U ? dir.x : dir.y );

				if ( align <= best ) continue;
				best = align;
				bestA = ua;
				bestB = ub;
			}
		}

		return ScaleUVsOnAxisToMatchWorldSpace( ortho, bestA, bestB, positions, uvs );
	}

	static AlignEdgeUV FindBestAlignmentEdge( PolygonMesh mesh, Transform transform, List<FaceHandle> faces, out HalfEdgeHandle faceVertexA, out HalfEdgeHandle faceVertexB )
	{
		mesh.FindBoundaryEdgesConnectedToFaces( faces, out var boundaryEdges );

		var bestValue = 0f;
		var bestAxis = 0;
		var bestEdge = HalfEdgeHandle.Invalid;
		var axisWeights = new Vector3( 1f, 1f, 1.01f );

		for ( var i = 0; i < boundaryEdges.Count; ++i )
		{
			var edge = boundaryEdges[i];
			mesh.GetVerticesConnectedToEdge( edge, out var a, out var b );
			mesh.GetVertexPosition( a, transform, out var posA );
			mesh.GetVertexPosition( b, transform, out var posB );

			var dir = (posB - posA).Normal * axisWeights;
			var axis = MathF.Abs( dir.x ) > MathF.Abs( dir.y )
				? (MathF.Abs( dir.x ) > MathF.Abs( dir.z ) ? 0 : 2)
				: (MathF.Abs( dir.y ) > MathF.Abs( dir.z ) ? 1 : 2);

			var value = MathF.Abs( dir[axis] );
			if ( value <= bestValue ) continue;

			bestValue = value;
			bestEdge = edge;
			bestAxis = axis;
		}

		faceVertexA = faceVertexB = HalfEdgeHandle.Invalid;
		if ( bestEdge == HalfEdgeHandle.Invalid ) return AlignEdgeUV.None;

		mesh.GetFacesConnectedToEdge( bestEdge, out var faceA, out var faceB );
		var face = faces.Contains( faceA ) ? faceA : faceB;

		mesh.GetVerticesConnectedToEdge( bestEdge, face, out var vertA, out var vertB );
		mesh.GetVertexPosition( vertA, transform, out var pos1 );
		mesh.GetVertexPosition( vertB, transform, out var pos2 );

		var dir2 = (pos2 - pos1).Normal;
		var axis2 = MathF.Abs( dir2.x ) > MathF.Abs( dir2.y )
			? (MathF.Abs( dir2.x ) > MathF.Abs( dir2.z ) ? 0 : 2)
			: (MathF.Abs( dir2.y ) > MathF.Abs( dir2.z ) ? 1 : 2);

		if ( (axis2 == 0 && dir2[axis2] < 0) || (axis2 != 0 && dir2[axis2] > 0) )
			(vertA, vertB) = (vertB, vertA);

		faceVertexA = mesh.FindFaceVertexConnectedToVertex( vertA, face );
		faceVertexB = mesh.FindFaceVertexConnectedToVertex( vertB, face );
		return faceVertexA == HalfEdgeHandle.Invalid || faceVertexB == HalfEdgeHandle.Invalid
			? AlignEdgeUV.None
			: bestAxis == 0 ? AlignEdgeUV.U : AlignEdgeUV.V;
	}
}
