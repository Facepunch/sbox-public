using System;
using System.Collections.Generic;
using Editor;
using Sandbox.AssetCompiler.Sources;

namespace EditorTests;

[TestClass]
public class PolygonMeshSourceTests
{
	/// <summary>A quad and a triangle that share an edge.</summary>
	static SourceMesh Shape()
	{
		int[] each = [0, 1, 2, 3, 4, 5, 6];
		var mesh = new SourceMesh
		{
			Name = "shape",
			Positions = [new( 0, 0, 0 ), new( 8, 0, 0 ), new( 8, 8, 0 ), new( 0, 8, 0 ), new( 4, -6, 0 )],
			Corners = [0, 1, 2, 3, 1, 0, 4],
			FaceSizes = [4, 3],
			FaceMaterials = [0, 0],
		};
		mesh.Materials.Add( new() { Name = "a.vmat", Path = "a.vmat" } );
		mesh.Streams.Add( new( "texcoord", 0, 2 ) { Values = [.. each.SelectMany( x => new[] { x * 0.125f, x * 0.5f } )], Corners = each } );
		mesh.Streams.Add( new( "color", 0, 4 ) { Values = [1, 0, 0, 1, 0, 0, 1, 1], Corners = [0, 0, 0, 0, 1, 1, 1] } );
		return mesh;
	}

	static PolygonMesh Make( SourceMesh source ) => PolygonMeshSource.FromSource( source, _ => null );

	static SourceMesh Read( PolygonMesh mesh, Transform transform, Vector3 origin = default ) => PolygonMeshSource.ToSource( mesh, "shape", transform, origin, _ => "b.vmat" );

	/// <summary>Each face's positions, from its lowest corner, as faces can start at any.</summary>
	static string[] Faces( SourceMesh mesh )
	{
		var faces = new List<string>();
		for ( var (face, first) = (0, 0); face < mesh.FaceSizes.Length; first += mesh.FaceSizes[face++] )
		{
			var corners = Enumerable.Range( first, mesh.FaceSizes[face] ).Select( x =>
			{
				var position = mesh.Positions[mesh.Corners[x]];
				var uv = mesh.FindStream( "texcoord" );
				var color = mesh.FindStream( "color" );
				return $"{MathF.Round( position.x, 3 ) + 0f} {MathF.Round( position.y, 3 ) + 0f} {MathF.Round( position.z, 3 ) + 0f} uv {MathF.Round( uv.Values[uv.Corners[x] * 2], 3 )} {MathF.Round( uv.Values[uv.Corners[x] * 2 + 1], 3 )} red {color.Values[color.Corners[x] * 4]}";
			} ).ToArray();
			var start = Array.IndexOf( corners, corners.Min( StringComparer.Ordinal ) );
			faces.Add( string.Join( ", ", corners[start..].Concat( corners[..start] ) ) );
		}
		return [.. faces.Order( StringComparer.Ordinal )];
	}

	[TestMethod]
	public void PolygonsComeBackAsTheyWere()
	{
		var source = Shape();
		var read = Read( Make( source ), Transform.Zero );
		CollectionAssert.AreEqual( Faces( source ), Faces( read ) );
		CollectionAssert.AreEquivalent( new[] { 4, 3 }, read.FaceSizes );
		Assert.AreEqual( PolygonMeshSource.Unpainted, read.Materials.Single().Path );
	}

	[TestMethod]
	public void NormalsPointOutOfTheFaces()
	{
		foreach ( var scale in new Vector3[] { 1, new( 1, 3, 2 ), new( -1, 1, 1 ), new( -2, -1, -1 ) } )
		{
			var read = Read( Make( Shape() ), new( new Vector3( 1, 2, 3 ), Rotation.From( 30, 40, 50 ), scale ) );
			var normals = read.FindStream( "normal" );
			for ( var (face, first) = (0, 0); face < read.FaceSizes.Length; first += read.FaceSizes[face++] )
			{
				var (a, b, c) = (read.Positions[read.Corners[first]], read.Positions[read.Corners[first + 1]], read.Positions[read.Corners[first + 2]]);
				var at = normals.Corners[first] * 3;
				Assert.AreEqual( 1, Vector3.Dot( Vector3.Cross( b - a, c - a ).Normal, new( normals.Values[at], normals.Values[at + 1], normals.Values[at + 2] ) ), 0.001f, $"{scale}" );
			}
		}
	}

	[TestMethod]
	public void MeshesAreRelativeToTheOrigin()
	{
		var read = Read( Make( Shape() ), new( new Vector3( 100, 0, 0 ) ), new( 100, 0, 0 ) );
		CollectionAssert.AreEqual( Faces( Shape() ), Faces( read ) );
	}

	[TestMethod]
	public void FacesThatShareAnEdgeWithTwoOthersAreKept()
	{
		var source = Shape();
		source.Positions = [.. source.Positions, new( 4, 0, 9 )];
		source.Corners = [.. source.Corners, 0, 1, 5];
		source.FaceSizes = [4, 3, 3];
		source.FaceMaterials = [0, 0, 0];
		source.Streams.Clear();
		Assert.AreEqual( 3, Make( source ).FaceHandles.Count() );
	}
}
