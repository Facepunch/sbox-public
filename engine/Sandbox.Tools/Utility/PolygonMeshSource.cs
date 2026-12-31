using System;
using HalfEdgeMesh;
using Sandbox.AssetCompiler.Sources;

namespace Editor;

/// <summary>Turns the meshes made in the editor into what model files hold, and back.</summary>
internal static class PolygonMeshSource
{
	/// <summary>What faces nobody gave a material are drawn with.</summary>
	public const string Unpainted = "materials/dev/reflectivity_30.vmat";

	/// <summary>
	/// A mesh's polygons, with a normal, texture coordinates and a colour at each corner, moved by a transform and then
	/// made relative to an origin. A transform that mirrors it turns its faces around, so they aren't inside out.
	/// </summary>
	public static SourceMesh ToSource( PolygonMesh mesh, string name, Transform transform, Vector3 origin, Func<Material, string> material )
	{
		var scale = transform.Scale;
		var isMirrored = scale.x * scale.y * scale.z < 0;

		// Normals stay at right angles to a surface that's stretched
		var normalScale = new Vector3( scale.y * scale.z, scale.z * scale.x, scale.x * scale.y ) * (isMirrored ? -1 : 1);

		var positions = new List<Vector3>();
		var numbers = new Dictionary<int, int>();
		foreach ( var vertex in mesh.VertexHandles )
		{
			numbers.Add( vertex.Index, positions.Count );
			positions.Add( transform.PointToWorld( mesh.GetVertexPosition( vertex ) ) - origin );
		}

		var corners = new List<int>();
		var order = new List<int>();
		var sizes = new List<int>();
		var slots = new List<int>();
		var coordinates = new List<float>();
		var colors = new List<float>();
		foreach ( var face in mesh.FaceHandles )
		{
			mesh.GetFaceVerticesConnectedToFace( face, out var edges );
			var first = corners.Count;
			for ( var i = 0; i < edges.Length; i++ ) order.Add( first + (isMirrored ? edges.Length - 1 - i : i) );
			foreach ( var edge in edges )
			{
				corners.Add( numbers[edge.Vertex.Index] );
				var coordinate = mesh.GetTextureCoord( edge );
				coordinates.AddRange( coordinate.x, coordinate.y );
				var color = mesh.GetVertexColor( edge );
				colors.AddRange( color.r / 255f, color.g / 255f, color.b / 255f, color.a / 255f );
			}
			sizes.Add( edges.Length );
			slots.Add( mesh.GetFaceMaterialIndex( face ) );
		}

		// Games find a model's materials by number, so they stay in order, with faces that have none last
		var used = slots.Distinct().OrderBy( x => (uint)x ).ToArray();
		var materials = mesh.Materials.ToArray();
		int[] indices = [.. order];
		var source = new SourceMesh
		{
			Name = name,
			Positions = [.. positions],
			Corners = Array.ConvertAll( indices, x => corners[x] ),
			FaceSizes = [.. sizes],
			FaceMaterials = [.. slots.Select( x => Array.IndexOf( used, x ) )],
		};
		foreach ( var slot in used )
		{
			var path = (uint)slot < materials.Length ? material( materials[slot] ) : Unpainted;
			source.Materials.Add( new() { Name = path, Path = path } );
		}

		var normals = mesh.GetFaceVertexNormals().Select( x => transform.Rotation * (x * normalScale).Normal );
		source.Streams.Add( new( "normal", 0, 3 ) { Name = "normal$0", Values = [.. normals.SelectMany( x => new[] { x.x, x.y, x.z } )], Corners = indices } );
		source.Streams.Add( new( "texcoord", 0, 2 ) { Name = "texcoord$0", Values = [.. coordinates], Corners = indices } );
		source.Streams.Add( new( "color", 0, 4 ) { Name = "color$0", Type = SourceStreamType.Color, Values = [.. colors], Corners = indices } );
		return source;
	}

	/// <summary>
	/// An editable mesh, or null if it has polygons that can't be one. Faces whose material isn't found are left without.
	/// </summary>
	public static PolygonMesh FromSource( SourceMesh source, Func<SourceMaterial, Material> material )
	{
		var materials = source.Materials.ConvertAll( x => material( x ) );
		var coordinates = source.Streams.Find( x => x.Semantic == "texcoord" && x.Components >= 2 );
		var normals = source.Streams.Find( x => x.Semantic == "normal" && x.Components == 3 );
		var colors = source.Streams.Find( x => x.Semantic == "color" && x.Components == 4 );

		var mesh = new PolygonMesh();
		var vertices = mesh.AddVertices( source.Positions );
		var edgeNormals = new Dictionary<HalfEdgeHandle, (Vector3 Start, Vector3 End)>();
		VertexHandle[] loop = [];
		var first = 0;
		for ( var i = 0; i < source.FaceSizes.Length; first += source.FaceSizes[i++] )
		{
			if ( loop.Length != source.FaceSizes[i] ) loop = new VertexHandle[source.FaceSizes[i]];
			for ( var j = 0; j < loop.Length; j++ ) loop[j] = vertices[source.Corners[first + j]];

			var face = mesh.AddFace( loop );
			if ( !face.IsValid )
			{
				// Only two faces can share an edge here, so any more get vertices of their own
				for ( var j = 0; j < loop.Length; j++ ) loop[j] = mesh.AddVertex( source.Positions[source.Corners[first + j]] );
				face = mesh.AddFace( loop );
				if ( !face.IsValid ) return null;
			}

			if ( materials[source.FaceMaterials[i]] is { } painted ) mesh.SetFaceMaterial( face, painted );

			var edge = face.Edge;
			for ( var j = 0; j < loop.Length; j++, edge = edge.NextEdge )
			{
				if ( coordinates is not null )
				{
					var value = Value( coordinates, first + j );
					mesh.SetTextureCoord( edge, new( value[0], value[1] ) );
				}
				if ( colors is not null )
				{
					var value = Value( colors, first + j );
					mesh.SetVertexColor( edge, new Color( value[0], value[1], value[2], value[3] ).ToColor32() );
				}
				if ( normals is null ) continue;

				// An edge is smooth where the faces on both sides have the same normals at its ends
				var (start, end) = (Normal( first + (j + loop.Length - 1) % loop.Length ), Normal( first + j ));
				if ( !edgeNormals.Remove( edge.OppositeEdge, out var other ) )
				{
					edgeNormals.Add( edge, (start, end) );
					continue;
				}
				var isSmooth = start.AlmostEqual( other.End ) && end.AlmostEqual( other.Start );
				var mode = isSmooth ? PolygonMesh.EdgeSmoothMode.Soft : PolygonMesh.EdgeSmoothMode.Hard;
				mesh.SetEdgeSmoothing( edge, mode );
				mesh.SetEdgeSmoothing( edge.OppositeEdge, mode );
			}
		}

		if ( coordinates is not null ) mesh.ComputeFaceTextureParametersFromCoordinates();
		else mesh.TextureAlignToGrid( mesh.Transform );
		return mesh;

		static ReadOnlySpan<float> Value( SourceStream stream, int corner ) => stream.Values.AsSpan( stream.Corners[corner] * stream.Components, stream.Components );

		Vector3 Normal( int corner )
		{
			var value = Value( normals, corner );
			return new( value[0], value[1], value[2] );
		}
	}
}
