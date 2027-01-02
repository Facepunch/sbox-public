using System;
using Editor.MapEditor;
using Editor.MeshEditor;
using HalfEdgeMesh;
using Element = Editor.MapEditor.MapSceneImporter.Element;
using N = System.Numerics;

namespace SceneTests.Components;

[TestClass]
public class PolygonMeshSubdivisionTests
{
	static FaceHandle Quad( PolygonMesh mesh )
	{
		var face = mesh.AddFace( mesh.AddVertex( new( 0, 0, 0 ) ), mesh.AddVertex( new( 64, 0, 0 ) ),
			mesh.AddVertex( new( 64, 64, 0 ) ), mesh.AddVertex( new( 0, 64, 0 ) ) );
		mesh.GetFaceVerticesConnectedToFace( face, out var corners );
		foreach ( var corner in corners )
		{
			var p = mesh.GetVertexPosition( corner.Vertex );
			mesh.SetTextureCoord( corner, new( p.x / 64, p.y / 64 ) );
			mesh.SetVertexColor( corner, new( (byte)(p.x * 2), (byte)(p.y * 2), 0 ) );
		}

		return face;
	}

	[TestMethod]
	public void NoiseSpaceAndDirection()
	{
		var layer = new NoiseDeformer { Pattern = NoisePattern.Sine, Direction = NoiseDeformer.Axis.X, Strength = 32 };
		var world = new Transform( Vector3.Zero, Rotation.FromYaw( 90 ), new Vector3( 2, 3, 1 ) );
		var result = new[] { Vector3.Zero };
		Assert.IsTrue( layer.Prepare().Apply( result, world ) );
		var offset = layer.Prepare().Map( Vector3.Zero );
		Assert.IsTrue( offset.x != 0 && offset.y == 0 && offset.z == 0 );
		Assert.IsTrue( world.PointToWorld( result[0] ).AlmostEqual( offset, 0.001f ) );

		layer.Direction = NoiseDeformer.Axis.XYZ;
		var xyz = layer.Prepare().Map( Vector3.Zero );
		Assert.AreEqual( offset.x, xyz.x );
		Assert.AreNotEqual( xyz.x, xyz.y );
		Assert.AreNotEqual( xyz.x, xyz.z );
	}

	[TestMethod]
	[DataRow( NoisePattern.Fbm )]
	[DataRow( NoisePattern.Sine )]
	[DataRow( NoisePattern.Voronoi )]
	[DataRow( NoisePattern.Clouds )]
	public void NoiseDeformsAlongTheIncomingSurfaceAndRestoresIt( NoisePattern pattern )
	{
		var mesh = new PolygonMesh();
		var unused = mesh.AddVertex( Vector3.Zero );
		var face = Quad( mesh );
		mesh.RemoveVertex( unused, false ); // Saved positions are packed, handles need not be.
		mesh.SetSubdivisionLevel( face, 2 );
		var component = new MeshComponent { Mesh = mesh };
		var surface = new DeformationSurface( component );
		var layer = new NoiseDeformer { Pattern = pattern, Direction = NoiseDeformer.Axis.VertexNormals, Seed = 12 };
		var normal = layer.Prepare();
		var vertical = (layer with { Direction = NoiseDeformer.Axis.Z }).Prepare();
		var expected = surface.Source.Select( vertical.Map ).ToArray();
		var result = surface.Source.ToArray();
		Assert.IsTrue( surface.Apply( normal, result, Transform.Zero ) );
		Assert.IsTrue( expected.SequenceEqual( result ) );
		Assert.IsFalse( result.SequenceEqual( surface.Source ) );

		surface.Write( result );
		component.SetDeformation( [layer], true, surface );
		var reopened = new DeformationSurface( component );
		Assert.IsTrue( reopened.Matches( result ) );
		reopened.Write( reopened.Source );
		Assert.IsTrue( mesh.GetSubdivisionOffsets( face ).IsEmpty );

		// An earlier layer can rotate the entire surface away from the stored mesh normal.
		var tilted = surface.Source.Select( p => new Vector3( 0, p.x, p.y ) ).ToArray();
		var horizontal = (layer with { Direction = NoiseDeformer.Axis.X }).Prepare();
		expected = tilted.Select( horizontal.Map ).ToArray();
		Assert.IsTrue( surface.Apply( normal, tilted, Transform.Zero ) );
		Assert.IsTrue( expected.SequenceEqual( tilted ) );
	}

	[TestMethod]
	[DataRow( 2 )]
	[DataRow( 3 )]
	public void NoiseSharesNormalsAcrossACrease( int level )
	{
		var mesh = new PolygonMesh();
		var a = Quad( mesh );
		var b = mesh.AddFace( mesh.VertexHandleFromIndex( 2 ), mesh.VertexHandleFromIndex( 1 ),
			mesh.AddVertex( new( 64, 0, -64 ) ), mesh.AddVertex( new( 64, 64, -64 ) ) );
		mesh.SetSubdivisionLevel( a, 2 );
		mesh.SetSubdivisionLevel( b, level );
		var surface = new DeformationSurface( new MeshComponent { Mesh = mesh } );
		var layer = new NoiseDeformer { Pattern = NoisePattern.Sine, Direction = NoiseDeformer.Axis.VertexNormals };
		var vertical = (layer with { Direction = NoiseDeformer.Axis.Z }).Prepare();
		var result = surface.Source.ToArray();
		Assert.IsTrue( surface.Apply( layer.Prepare(), result, Transform.Zero ) );

		// The next layer sees both copies of each edge sample and the control vertices at the ends.
		for ( int y = 0; y <= 64; y += 16 )
		{
			var point = new Vector3( 64, y, 0 );
			var expected = point + (Vector3.Forward + Vector3.Up).Normal * vertical.Map( point ).z;
			var indices = Enumerable.Range( 0, result.Length ).Where( i => surface.Source[i] == point ).ToArray();
			Assert.AreEqual( y is 0 or 64 ? 3 : 2, indices.Length );
			foreach ( int i in indices )
				Assert.IsTrue( result[i].AlmostEqual( expected, 0.001f ), $"At {point} expected {expected}, got {result[i]}" );
		}
	}

	[TestMethod]
	[DataRow( 0 )]
	[DataRow( 4 )]
	public void LatticeMovesInteriorWithoutBakingAndRestoresSculpt( int sculpt )
	{
		var mesh = new PolygonMesh();
		var face = Quad( mesh );
		mesh.SetSubdivisionLevel( face, 2 );
		if ( sculpt != 0 ) mesh.EditSubdivisionOffsets( face )[^1] = Vector3.Up * sculpt;
		var paint = new Color32( 40, 60, 80 );
		mesh.EditSubdivisionPaint( face, false )[^1] = paint;

		var component = new MeshComponent { Mesh = mesh };
		var surface = new DeformationSurface( component );
		var layer = new LatticeDeformer { MeshToVolume = new Transform( new Vector3( -32, -32, -sculpt ) ) };
		layer.Fit( new Vector3( 64 ) );
		layer.Offsets[13] = Vector3.Up * 16;
		var result = surface.Source.ToArray();
		Assert.IsTrue( layer.Apply( result, layer.MeshToVolume ) );
		surface.Write( result );
		component.SetDeformation( [layer], true, surface );

		Assert.AreEqual( 4, mesh.VertexHandles.Count() );
		Assert.AreEqual( 2, mesh.GetSubdivisionLevel( face ) );
		Assert.IsTrue( mesh.GetVertexPositions().All( p => p.z == 0 ) );
		Assert.AreEqual( new Vector3( 32, 32, sculpt + 16 ), mesh.Triangulate().Single().Vertices[^1].Position );

		var reopened = new DeformationSurface( component );
		Assert.IsTrue( reopened.Matches( result ) );
		mesh.EditSubdivisionOffsets( face )[^1] += Vector3.Up;
		Assert.IsFalse( reopened.Matches( result ) );
		reopened.Write( reopened.Source );
		Assert.AreEqual( new Vector3( 32, 32, sculpt ), mesh.Triangulate().Single().Vertices[^1].Position );
		Assert.AreEqual( paint, mesh.GetSubdivisionPaint( face, false )[^1] );
	}

	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	[DataRow( 5 )]
	public void LevelPreservesCageAndInterpolatesCorners( int level )
	{
		var mesh = new PolygonMesh();
		var face = Quad( mesh );
		mesh.SetSubdivisionLevel( face, level );
		var surface = mesh.Triangulate().Single();
		int side = 1 << level;
		Assert.AreEqual( (side + 1) * (side + 1), surface.Vertices.Length );
		Assert.AreEqual( side * side * 6, surface.Indices.Length );

		foreach ( var point in surface.Vertices )
		{
			Assert.AreEqual( point.Position.x / 64, point.Texcoord.x, 0.0001f );
			Assert.AreEqual( point.Position.y / 64, point.Texcoord.y, 0.0001f );
			Assert.AreEqual( (byte)(point.Position.x * 2), point.Color.r );
			Assert.AreEqual( (byte)(point.Position.y * 2), point.Color.g );
		}

		mesh.Rebuild( MeshComponent.CollisionType.Mesh );
		Assert.AreEqual( face, mesh.TriangleToFace( side * side * 2 - 1 ) );
		Assert.IsFalse( mesh.TriangleToFace( side * side * 2 ).IsValid );
		Assert.AreEqual( face, mesh.FaceHandles.Single() );
		Assert.AreEqual( 4, mesh.VertexHandles.Count() );
		mesh.SetSubdivisionLevel( face, 0 );
		Assert.AreEqual( 6, mesh.Triangulate().Single().Indices.Length );
	}

	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	[DataRow( 5 )]
	public void BakeProducesConnectedEditableQuads( int level )
	{
		var mesh = new PolygonMesh();
		var face = Quad( mesh );
		mesh.SetSubdivisionLevel( face, level );
		mesh.BakeSubdivision( [face] );
		int n = 1 << level;
		Assert.AreEqual( n * n, mesh.FaceHandles.Count() );
		Assert.AreEqual( (n + 1) * (n + 1), mesh.VertexHandles.Count() );
		Assert.AreEqual( 4 * n, mesh.HalfEdgeHandles.Count( edge => !edge.Face.IsValid ) );
		foreach ( var quad in mesh.FaceHandles )
		{
			Assert.AreEqual( 0, mesh.GetSubdivisionLevel( quad ) );
			var e = quad.Edge;
			for ( int i = 0; i < 4; i++, e = e.NextEdge )
			{
				Assert.AreEqual( quad, e.Face );
				Assert.AreEqual( e.Vertex, e.NextEdge.OppositeEdge.Vertex );
				Assert.AreEqual( e.Vertex, e.Vertex.Edge.OppositeEdge.Vertex );
				Assert.AreEqual( mesh.GetVertexPosition( e.Vertex ).x / 64, mesh.GetTextureCoord( e ).x, 0.001f );
			}
			Assert.AreEqual( quad.Edge, e );
		}
		Assert.AreEqual( n * n * 6, mesh.Triangulate().Single().Indices.Length );
	}

	[TestMethod]
	public void NeighboringLevelsShareBakedEdges()
	{
		var mesh = new PolygonMesh();
		var a = Quad( mesh );
		var b = mesh.AddFace( mesh.VertexHandleFromIndex( 2 ), mesh.VertexHandleFromIndex( 1 ),
			mesh.AddVertex( new( 128, 0, 0 ) ), mesh.AddVertex( new( 128, 64, 0 ) ) );
		Assert.IsTrue( b.IsValid );
		mesh.SetSubdivisionLevel( a, 3 );
		mesh.SetSubdivisionLevel( b, 2 );
		mesh.BakeSubdivision( [a, b] );
		Assert.AreEqual( 80, mesh.FaceHandles.Count() );
		Assert.AreEqual( 81 + 25 - 5, mesh.VertexHandles.Count() );
		Assert.AreEqual( 36, mesh.HalfEdgeHandles.Count( edge => !edge.Face.IsValid ) );
		Assert.AreEqual( 8, mesh.HalfEdgeHandles.Count( e => e.Face.IsValid && e.OppositeEdge.Face.IsValid &&
			mesh.GetVertexPosition( e.Vertex ).x == 64 && mesh.GetVertexPosition( e.OppositeEdge.Vertex ).x == 64 ) / 2 );
	}

	[TestMethod]
	public void EditedCenterSurvivesResolutionChangesSerializationAndBake()
	{
		var mesh = new PolygonMesh();
		var face = Quad( mesh );
		mesh.SetSubdivisionLevel( face, 3 );
		mesh.EditSubdivisionOffsets( face )[^1] = Vector3.Up * 12;
		mesh.EditSubdivisionPaint( face, false )[^1] = new Color32( 40, 60, 80 );
		mesh.EditSubdivisionPaint( face, true )[^1] = new Color32( 11, 22, 33 );
		mesh.SetSubdivisionLevel( face, 4 );
		mesh.SetSubdivisionLevel( face, 2 );
		mesh = Json.Deserialize<PolygonMesh>( Json.Serialize( mesh ) );
		face = mesh.FaceHandles.Single();
		mesh.Rebuild();
		Assert.AreEqual( new Vector3( 32, 32, 12 ), mesh.GetSubdivisionSurface( face ).Positions[^1] );
		mesh.BakeSubdivision( [face] );
		var center = mesh.VertexHandles.Single( v => mesh.GetVertexPosition( v ).z == 12 );
		mesh.GetFaceVerticesConnectedToVertex( center, out var edges );
		foreach ( var e in edges )
		{
			Assert.AreEqual( new Color32( 40, 60, 80 ), mesh.GetVertexColor( e ) );
			Assert.AreEqual( new Color32( 11, 22, 33 ), mesh.GetVertexBlend( e ) );
		}
	}

	[TestMethod]
	public void LatticeUsesSharedSculptAcrossDifferentLevels()
	{
		var mesh = new PolygonMesh();
		var a = Quad( mesh );
		var b = mesh.AddFace( mesh.VertexHandleFromIndex( 2 ), mesh.VertexHandleFromIndex( 1 ),
			mesh.AddVertex( new( 128, 0, 0 ) ), mesh.AddVertex( new( 128, 64, 0 ) ) );
		mesh.SetSubdivisionLevel( a, 3 );
		mesh.SetSubdivisionLevel( b, 2 );
		var component = new MeshComponent { Mesh = mesh };
		var flat = new DeformationSurface( component );
		var middle = Array.IndexOf( flat.Source, new Vector3( 64, 32, 0 ) ) - mesh.VertexHandles.Count();
		mesh.EditSubdivisionOffsets( a )[middle] = Vector3.Up * 10;

		var surface = new DeformationSurface( component );
		var layer = new LatticeDeformer { MeshToVolume = new Transform( new Vector3( -64, -32, 0 ) ) };
		layer.Fit( new Vector3( 128, 64, 64 ) );
		layer.Offsets[13] = Vector3.Up * 12;
		var result = surface.Source.ToArray();
		Assert.IsTrue( layer.Apply( result, layer.MeshToVolume ) );
		var preview = surface.GetPreview();
		using ( var stroke = new PolygonMesh.DisplacementStroke( preview ) )
			surface.Write( result, stroke );
		surface.Write( result );

		var expected = layer.Map( Vector3.Up * 10 ).z;
		Assert.AreEqual( expected, preview.Triangulate().Single().Vertices.Max( v => v.Position.z ), 0.001f );
		Assert.AreEqual( expected, mesh.Triangulate().Single().Vertices.Max( v => v.Position.z ), 0.001f );
	}

	[TestMethod]
	public void MixedResolutionDisplacementStaysWelded()
	{
		var mesh = new PolygonMesh();
		var a = Quad( mesh );
		var b = mesh.AddFace( mesh.VertexHandleFromIndex( 2 ), mesh.VertexHandleFromIndex( 1 ),
			mesh.AddVertex( new( 128, 0, 0 ) ), mesh.AddVertex( new( 128, 64, 0 ) ) );
		mesh.SetSubdivisionLevel( a, 3 );
		mesh.SetSubdivisionLevel( b, 2 );
		mesh.Rebuild();
		int middle = mesh.GetSubdivisionSurface( a ).Positions.IndexOf( new Vector3( 64, 32, 0 ) );
		mesh.EditSubdivisionOffsets( a )[middle] = Vector3.Up * 10;
		mesh.Rebuild();
		Assert.IsTrue( mesh.GetSubdivisionSurface( a ).Positions.Contains( new Vector3( 64, 24, 5 ) ) );
		Assert.IsTrue( mesh.GetSubdivisionSurface( b ).Positions.Contains( new Vector3( 64, 32, 10 ) ) );
		mesh.BakeSubdivision( [a, b] );
		Assert.AreEqual( 1, mesh.VertexHandles.Count( v => mesh.GetVertexPosition( v ) == new Vector3( 64, 32, 10 ) ) );
	}

	[TestMethod]
	[DataRow( 3 )]
	[DataRow( 5 )]
	[DataRow( 8 )]
	public void NgonsUseOnePatchPerCorner( int count )
	{
		var mesh = new PolygonMesh();
		var corners = Enumerable.Range( 0, count ).Select( i => mesh.AddVertex( Rotation.FromYaw( 360f * i / count ) * Vector3.Forward * 64 ) ).ToArray();
		var face = mesh.AddFace( corners );
		mesh.SetSubdivisionLevel( face, 3 );
		mesh.Rebuild();
		var points = mesh.GetSubdivisionSurface( face ).Positions;
		Assert.AreEqual( 20 * count + 1, points.Length );
		Assert.IsTrue( points[^1].Length < 0.0001f );
		var edge = face.Edge;
		do
		{
			Assert.AreEqual( mesh.GetVertexPosition( edge.Vertex ), points[mesh.GetSubdivisionCornerIndex( edge )] );
			edge = edge.NextEdge;
		}
		while ( edge != face.Edge );
		mesh.BakeSubdivision( [face] );
		Assert.AreEqual( 16 * count, mesh.FaceHandles.Count() );
		Assert.AreEqual( 20 * count + 1, mesh.VertexHandles.Count() );
		Assert.AreEqual( 8 * count, mesh.HalfEdgeHandles.Count( e => !e.Face.IsValid ) );
	}

	[TestMethod]
	public void BevelKeepsSculptAndPaintOnEndCapAfterSave()
	{
		var mesh = PolygonMeshUvTests.CreateBox( new Vector3( -64 ), new Vector3( 64 ) );
		var top = mesh.FaceHandles.Single( f => mesh.GetFaceCenter( f ).z == 64 );
		mesh.SetSubdivisionLevel( top, 3 );
		mesh.EditSubdivisionOffsets( top ).Fill( Vector3.Up * 16 );
		mesh.EditSubdivisionPaint( top, false ).Fill( new Color32( 44, 55, 66 ) );

		var edge = mesh.HalfEdgeHandles.First( e => mesh.GetVertexPosition( e.Vertex ).z > mesh.GetVertexPosition( e.OppositeEdge.Vertex ).z );
		Assert.IsTrue( mesh.BevelEdges( [edge], PolygonMesh.BevelEdgesMode.RemoveOriginalEdges, 1, 8, 0.5f ) );

		mesh = Json.Deserialize<PolygonMesh>( Json.Serialize( mesh ) );
		mesh.Rebuild();
		top = mesh.FaceHandles.Single( f => mesh.GetSubdivisionLevel( f ) > 0 );
		Assert.AreEqual( 5, mesh.GetFaceVertices( top ).Length );
		Assert.AreEqual( 80f, mesh.GetSubdivisionSurface( top ).Positions[^1].z, 0.001f );
		Assert.AreEqual( new Color32( 44, 55, 66 ), mesh.GetSubdivisionPaint( top, false )[^1] );
	}

	[TestMethod]
	public void SplittingASeamKeepsPaintOnTheSameCorner()
	{
		var mesh = PolygonMeshUvTests.CreateBox( new Vector3( -64 ), new Vector3( 64 ) );
		var top = mesh.FaceHandles.Single( f => mesh.GetFaceCenter( f ).z == 64 );
		mesh.SetSubdivisionLevel( top, 2 );
		var position = mesh.GetVertexPosition( top.Edge.Vertex );
		var color = new Color32( 10, 20, 30 );
		mesh.EditSubdivisionPaint( top, false )[0] = color;

		Assert.IsTrue( mesh.SplitEdges( [top.Edge.NextEdge.NextEdge], out _, out _ ) );
		var corner = mesh.HalfEdgeHandles.Single( e => e.Face == top && mesh.GetVertexPosition( e.Vertex ) == position );
		Assert.AreEqual( color, mesh.GetSubdivisionPaint( top, false )[mesh.GetSubdivisionCornerIndex( corner )] );
	}

	[TestMethod]
	public void FlipKeepsEachSampleAtItsOriginalPosition()
	{
		var mesh = new PolygonMesh();
		var face = Quad( mesh );
		mesh.SetSubdivisionLevel( face, 3 );
		var offsets = mesh.EditSubdivisionOffsets( face );
		var colors = mesh.EditSubdivisionPaint( face, false );
		var blends = mesh.EditSubdivisionPaint( face, true );
		for ( int i = 0; i < offsets.Length; i++ )
		{
			offsets[i] = Vector3.Up * i;
			colors[i] = new Color32( (byte)i, 2, 3 );
			blends[i] = new Color32( 4, (byte)i, 6 );
		}
		mesh.Rebuild();
		var before = mesh.GetSubdivisionSurface( face ).Positions.ToArray();

		mesh.FlipAllFaces();
		mesh.Rebuild();
		var flipped = mesh.GetSubdivisionSurface( face ).Positions;
		CollectionAssert.AreEquivalent( before, flipped.ToArray() );
		for ( int i = 0; i < flipped.Length; i++ )
		{
			int original = Array.IndexOf( before, flipped[i] );
			Assert.AreEqual( new Color32( (byte)original, 2, 3 ), mesh.GetSubdivisionPaint( face, false )[i] );
			Assert.AreEqual( new Color32( 4, (byte)original, 6 ), mesh.GetSubdivisionPaint( face, true )[i] );
		}

		mesh.FlipAllFaces();
		mesh.Rebuild();
		CollectionAssert.AreEqual( before, mesh.GetSubdivisionSurface( face ).Positions.ToArray() );
	}

	[TestMethod]
	public void FailedDissolveLeavesUnpaintedGridIntact()
	{
		var mesh = new PolygonMesh();
		var face = Quad( mesh );
		mesh.SetSubdivisionLevel( face, 2 );
		// Drag a corner inward after subdivision. An open edge cannot be dissolved.
		mesh.SetVertexPosition( mesh.VertexHandleFromIndex( 2 ), new Vector3( 16, 16, 0 ) );
		mesh.Rebuild();
		mesh.DissolveEdge( face.Edge );

		Assert.AreEqual( 1, mesh.FaceHandles.Count() );
		Assert.IsFalse( mesh.IsDirty );
		Assert.AreEqual( 2, mesh.GetSubdivisionLevel( face ) );
	}

	[TestMethod]
	public void BrushCullsUsingTransformedSurfaceBounds()
	{
		var mesh = new PolygonMesh { Transform = new Transform( new( 40, 60, 10 ), Rotation.FromYaw( 45 ), new Vector3( 2, 1, 3 ) ) };
		var face = Quad( mesh );
		mesh.SetSubdivisionLevel( face, 3 );
		mesh.EditSubdivisionOffsets( face )[^1] = Vector3.Up * 12;
		mesh.Rebuild();
		var center = mesh.Transform.PointToWorld( new( 32, 32, 12 ) );
		Assert.AreEqual( 81, mesh.GetSubdivisionSurface( face, new Sphere( center, 2 ) ).Positions.Length );
		Assert.IsTrue( mesh.GetSubdivisionSurface( face, new Sphere( center + Vector3.Up * 3, 2 ) ).Positions.IsEmpty );
		mesh.EditSubdivisionOffsets( face )[^1] = default;
		mesh.Rebuild();
		Assert.IsTrue( mesh.GetSubdivisionSurface( face, new Sphere( center, 2 ) ).Positions.IsEmpty );
	}

	[TestMethod]
	public void LiveGridMatchesImportedHammerPatches()
	{
		var imported = new PolygonMesh();
		var face = Quad( imported );
		var indices = new int[8];
		var offsets = new N.Vector3[36];
		var tint = new N.Vector4[36];
		Array.Fill( tint, N.Vector4.One );

		// Hammer stores four 3x3 patches for a level two quad. All four share the center.
		var edge = face.Edge;
		for ( int i = 0; i < 4; i++, edge = edge.NextEdge )
		{
			indices[edge.Index] = i;
			offsets[i * 9 + 8] = new( 0, 0, 12 );
			tint[i * 9 + 8] = new( 1, 0, 0, 1 );
		}

		var data = new Element( "CDmePolygonMesh", "" )
		{
			["edgeVertexDataIndices"] = indices,
			["subdivisionData"] = new Element( "CDmePolygonMeshSubdivisionData", "" )
			{
				["subdivisionLevels"] = new int[] { 2, 2, 2, 2 },
				["streams"] = new Element[]
				{
					new( "", "" ) { ["semanticName"] = "displacement", ["semanticIndex"] = 0, ["data"] = offsets },
					new( "", "" ) { ["semanticName"] = "VertexPaintTintColor", ["semanticIndex"] = 0, ["data"] = tint }
				}
			}
		};
		MapSceneImporter.BakeSubdivision( imported, data, default, default, default, null );

		var mesh = new PolygonMesh();
		face = Quad( mesh );
		mesh.SetSubdivisionLevel( face, 2 );
		mesh.EditSubdivisionOffsets( face )[^1] = Vector3.Up * 12;
		var colors = mesh.EditSubdivisionPaint( face, false );
		colors.Fill( new Color32( 255, 255, 255 ) );
		colors[^1] = new Color32( 255, 0, 0 );
		var expected = mesh.Triangulate().Single().Vertices.ToDictionary( v => v.Position );
		Assert.AreEqual( 16, imported.FaceHandles.Count() );
		Assert.AreEqual( expected.Count, imported.VertexHandles.Count() );
		foreach ( var v in imported.Triangulate().Single().Vertices )
		{
			var sample = expected[v.Position];
			Assert.AreEqual( sample.Texcoord, v.Texcoord );
			Assert.AreEqual( sample.Color, v.Color );
		}
	}

	[TestMethod]
	public void CollisionAndPickingFollowDisplacedCenter()
	{
		var mesh = new PolygonMesh();
		var face = Quad( mesh );
		mesh.SetSubdivisionLevel( face, 2 );
		mesh.EditSubdivisionOffsets( face )[^1] = Vector3.Up * 32;
		Assert.AreEqual( 32f, mesh.CalculateBounds().Maxs.z, 0.001f );
		var model = mesh.Rebuild( MeshComponent.CollisionType.Mesh );
		Assert.AreEqual( 32f, mesh.CalculateBounds().Maxs.z, 0.001f );
		var hit = model.Trace.Ray( new Vector3( 32, 32, 64 ), new Vector3( 32, 32, -64 ) ).Run();
		Assert.IsTrue( hit.Hit );
		Assert.AreEqual( 32f, hit.HitPosition.z, 0.001f );
		Assert.AreEqual( face, mesh.TriangleToFace( hit.HitTriangle ) );
	}

	[TestMethod]
	[DataRow( 2, 2 )]
	[DataRow( 2, 4 )]
	[DataRow( 4, 2 )]
	public void PartialBakeProtectsNeighboringDetail( int first, int second )
	{
		var mesh = new PolygonMesh();
		var a = Quad( mesh );
		var b = mesh.AddFace( mesh.VertexHandleFromIndex( 2 ), mesh.VertexHandleFromIndex( 1 ),
			mesh.AddVertex( new( 128, 0, 0 ) ), mesh.AddVertex( new( 128, 64, 0 ) ) );
		mesh.SetSubdivisionLevel( a, first );
		mesh.SetSubdivisionLevel( b, second );
		mesh.EditSubdivisionOffsets( b )[^1] = Vector3.Up * 20;
		mesh.Rebuild();
		int seam = mesh.GetSubdivisionSurface( b ).Positions.IndexOf( new Vector3( 64, 32, 0 ) );
		mesh.EditSubdivisionOffsets( b )[seam] = Vector3.Up * 6;
		mesh.EditSubdivisionPaint( b, false )[^1] = new Color32( 1, 2, 3 );
		mesh.Rebuild();
		var before = mesh.GetSubdivisionSurface( b ).Positions.ToArray();
		mesh.BakeSubdivision( [a] );
		Assert.AreEqual( (1 << (2 * first)) + 1, mesh.FaceHandles.Count() );
		mesh = Json.Deserialize<PolygonMesh>( Json.Serialize( mesh ) );
		mesh.Rebuild();
		b = mesh.FaceHandles.Single( f => mesh.GetSubdivisionLevel( f ) > 0 );
		CollectionAssert.AreEqual( before, mesh.GetSubdivisionSurface( b ).Positions.ToArray() );
		Assert.AreEqual( new Color32( 1, 2, 3 ), mesh.GetSubdivisionPaint( b, false )[^1] );
		mesh.FlipAllFaces();
		mesh.Rebuild();
		var flipped = mesh.GetSubdivisionSurface( b ).Positions.ToArray();
		Assert.AreEqual( before.Length, flipped.Length );
		foreach ( var sample in before )
			Assert.IsTrue( flipped.Any( p => p.AlmostEqual( sample, 0.0001f ) ), $"Missing {sample}" );
		mesh.BakeSubdivision( [b] );
		Assert.AreEqual( (1 << (2 * first)) + (1 << (2 * second)), mesh.FaceHandles.Count() );
		Assert.AreEqual( 3 * ((1 << first) + (1 << second)), mesh.HalfEdgeHandles.Count( e => !e.Face.IsValid ) );
		Assert.AreEqual( 4, mesh.HalfEdgeHandles.Count( e => e.Face.IsValid && mesh.GetVertexColor( e ) == new Color32( 1, 2, 3 ) ) );
	}

	[TestMethod]
	public void BakingCoarseGridFirstPreservesTheFineSideOfItsSeam()
	{
		var mesh = new PolygonMesh();
		var a = Quad( mesh );
		var b = mesh.AddFace( mesh.VertexHandleFromIndex( 2 ), mesh.VertexHandleFromIndex( 1 ),
			mesh.AddVertex( new( 128, 0, 0 ) ), mesh.AddVertex( new( 128, 64, 0 ) ) );
		mesh.SetSubdivisionLevel( a, 2 );
		mesh.SetSubdivisionLevel( b, 3 );
		mesh.Rebuild();
		int middle = mesh.GetSubdivisionSurface( a ).Positions.IndexOf( new Vector3( 64, 32, 0 ) );
		mesh.EditSubdivisionOffsets( a )[middle] = Vector3.Up * 10;
		mesh.BakeSubdivision( [a, b] );
		Assert.IsTrue( mesh.GetVertexPositions().Contains( new Vector3( 64, 24, 5 ) ) );
		Assert.IsTrue( mesh.GetVertexPositions().Contains( new Vector3( 64, 32, 10 ) ) );
	}

	[TestMethod]
	public void CurvatureMeasuresConvexBendsAndIgnoresValleys()
	{
		var mesh = new PolygonMesh();
		var face = Quad( mesh );
		mesh.SetSubdivisionLevel( face, 2 );
		mesh.Rebuild();
		int center = mesh.GetSubdivisionSurface( face ).Positions.Length - 1;
		Assert.AreEqual( 0, mesh.GetSubdivisionSurface( face ).Curvature( center ), 0.001f );
		mesh.EditSubdivisionOffsets( face )[center] = Vector3.Up * 16;
		mesh.Rebuild();
		Assert.AreEqual( new Vector3( 32, 32, 0 ), mesh.GetSubdivisionSurface( face ).SmoothTarget( center ) );
		Assert.AreEqual( MathF.Acos( 1f / 3f ).RadianToDegree(), mesh.GetSubdivisionSurface( face ).Curvature( center ), 0.001f );
		mesh.EditSubdivisionOffsets( face )[center] = Vector3.Down * 16;
		mesh.Rebuild();
		Assert.AreEqual( 0, mesh.GetSubdivisionSurface( face ).Curvature( center ), 0.001f );
		mesh.SetSubdivisionLevel( face, 3 );
		Assert.IsTrue( mesh.GetSubdivisionSurface( face ).Positions.IsEmpty );
	}

	[TestMethod]
	public void ConcaveCageLeavesItsNotchOpen()
	{
		var mesh = new PolygonMesh();
		Vector3[] ring = [new( 0, 0, 0 ), new( 80, 0, 0 ), new( 80, 80, 0 ), new( 60, 80, 0 ),
			new( 60, 20, 0 ), new( 20, 20, 0 ), new( 20, 80, 0 ), new( 0, 80, 0 )];
		var face = mesh.AddFace( ring.Select( p => mesh.AddVertex( p ) ).ToArray() );
		mesh.SetSubdivisionLevel( face, 2 );
		Assert.AreEqual( 6, mesh.FaceHandles.Count() );
		Assert.IsTrue( mesh.FaceHandles.All( f => mesh.GetSubdivisionLevel( f ) == 2 ) );
		Check();
		mesh.BakeSubdivision( mesh.FaceHandles );
		Check();

		void Check()
		{
			var model = mesh.Rebuild( MeshComponent.CollisionType.Mesh );
			Assert.IsFalse( model.Trace.Ray( new Vector3( 40, 60, 10 ), new Vector3( 40, 60, -10 ) ).Run().Hit );
			Assert.IsTrue( model.Trace.Ray( new Vector3( 10, 60, 10 ), new Vector3( 10, 60, -10 ) ).Run().Hit );
		}
	}

	[TestMethod]
	public void BooleanHoleSurvivesSubdivisionAndBake()
	{
		var mesh = PolygonMeshUvTests.CreateBox( new Vector3( -64 ), new Vector3( 64 ) );
		var cutter = PolygonMeshUvTests.CreateBox( new Vector3( -24, -96, -24 ), new Vector3( 24, 96, 24 ) );
		Assert.IsTrue( mesh.PerformBoolean( cutter, Transform.Zero, PolygonMesh.BooleanOperation.Subtract ) );
		int expected = 0;
		foreach ( var f in mesh.FaceHandles.ToArray() )
		{
			mesh.GetFaceVerticesConnectedToFace( f, out var corners );
			if ( !corners.Any( c => c.OppositeEdge.Face == f ) ) continue;
			expected += corners.Length - 2;
			mesh.SetSubdivisionLevel( f, 2 );
		}
		Assert.IsTrue( expected > 0 );
		Assert.AreEqual( expected, mesh.FaceHandles.Count( f => mesh.GetSubdivisionLevel( f ) == 2 ) );
		Check();
		mesh.BakeSubdivision( mesh.FaceHandles );
		Check();

		void Check()
		{
			var model = mesh.Rebuild( MeshComponent.CollisionType.Mesh );
			Assert.IsFalse( model.Trace.Ray( new Vector3( 0, -96, 0 ), new Vector3( 0, 96, 0 ) ).Run().Hit );
			Assert.IsTrue( model.Trace.Ray( new Vector3( 40, -96, 0 ), new Vector3( 40, 96, 0 ) ).Run().Hit );
			Assert.IsTrue( mesh.HalfEdgeHandles.All( e => e.Face.IsValid ) );
		}
	}

	[TestMethod]
	[DataRow( 0 )]
	[DataRow( 1 )]
	[DataRow( 2 )]
	[DataRow( 3 )]
	public void TopologyEditsPreservePaintAndDisplacement( int mode )
	{
		var mesh = new PolygonMesh();
		var face = Quad( mesh );
		mesh.SetSubdivisionLevel( face, 3 );
		mesh.EditSubdivisionOffsets( face )[^1] = Vector3.Up * 12;
		mesh.EditSubdivisionPaint( face, false )[^1] = new Color32( 44, 55, 66 );
		mesh.EditSubdivisionPaint( face, true )[^1] = new Color32( 11, 22, 33 );
		switch ( mode )
		{
			case 0: mesh.ClipFacesByPlaneAndCap( [face], new Plane( new Vector3( 32, 0, 0 ), Vector3.Forward ), false, false ); break;
			case 1: mesh.QuadSliceFaces( [face], 1, 1, 60, [] ); break;
			case 2: Assert.IsTrue( mesh.ConnectVertices( mesh.VertexHandleFromIndex( 0 ), mesh.VertexHandleFromIndex( 2 ), out _ ) ); break;
			case 3:
				mesh.ExtrudeFaces( [face], out var caps, out var sides, Vector3.Up * 20 );
				Assert.IsTrue( sides.All( f => mesh.GetSubdivisionLevel( f ) == 0 ) );
				mesh.Rebuild();
				Check( caps.Single(), 32 );
				return;
		}
		Assert.AreEqual( mode == 1 ? 4 : 2, mesh.FaceHandles.Count() );
		mesh.Rebuild();
		foreach ( var f in mesh.FaceHandles ) Check( f, 12 );
		mesh.CombineFaces( mesh.FaceHandles.ToArray() );
		mesh.Rebuild();
		Check( mesh.FaceHandles.Single(), 12 );

		void Check( FaceHandle f, float z )
		{
			Assert.AreEqual( 3, mesh.GetSubdivisionLevel( f ) );
			var points = mesh.GetSubdivisionSurface( f ).Positions.ToArray();
			int center = Array.FindIndex( points, p => p.AlmostEqual( new Vector3( 32, 32, z ), 0.0001f ) );
			Assert.IsTrue( center >= 0, $"Missing peak on {f}, highest {points.MaxBy( p => p.z )}, center {points[^1]}, corners {mesh.GetFaceEdges( f ).Length}" );
			Assert.AreEqual( new Color32( 44, 55, 66 ), mesh.GetSubdivisionPaint( f, false )[center] );
			Assert.AreEqual( new Color32( 11, 22, 33 ), mesh.GetSubdivisionPaint( f, true )[center] );
		}
	}

	// Append an independent fixture to a plain level-one mesh, so a matching
	// mistake in the writer and reader cannot make these compatibility tests pass.
	static PolygonMesh ReadFixture( bool legacy, int unknownLength = 3, int version = 1 )
	{
		var mesh = new PolygonMesh();
		mesh.SetSubdivisionLevel( Quad( mesh ), 1 );
		var node = Json.ToNode( mesh ).AsObject();
		var bytes = Convert.FromBase64String( node["Data"].GetValue<string>() );
		int sections = BitConverter.ToInt32( bytes, sizeof( int ) );
		BitConverter.TryWriteBytes( bytes.AsSpan( sizeof( int ) ), sections + 1 );

		var stream = ByteStream.Create( bytes.Length + 256 );
		try
		{
			stream.Write( bytes.AsSpan() );
			stream.Write( legacy ? "subdivisiondetail" : $"subdivisiondetail.v{version}" );
			stream.Write( legacy ? 45 : 65 );
			if ( !legacy )
			{
				stream.Write( 0 );
				stream.Write( 9 );
				stream.Write( (byte)200 ); // Future channel before the known color data.
				stream.Write( unknownLength );
				stream.Write( new byte[] { 11, 22, 33 }.AsSpan() );
			}
			stream.Write( 0 );
			stream.Write( 9 );
			stream.Write( (byte)2 );
			if ( !legacy ) stream.Write( 36 );
			for ( int i = 0; i < 9; i++ ) stream.Write( new Color32( (byte)i, 10, 20 ) );
			node["Data"] = Convert.ToBase64String( stream.ToSpan() );
			return Json.Deserialize<PolygonMesh>( node.ToJsonString() );
		}
		finally
		{
			stream.Dispose();
		}
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void ReadsEarlySavesAndSkipsUnknownChannels( bool legacy )
	{
		var mesh = ReadFixture( legacy );
		Assert.AreEqual( new Color32( 8, 10, 20 ), mesh.GetSubdivisionPaint( mesh.FaceHandles.Single(), false )[^1] );
	}

	[TestMethod]
	[DataRow( -1 )]
	[DataRow( int.MaxValue )]
	public void ChannelCannotReadPastItsSection( int size )
	{
		Assert.ThrowsException<System.Text.Json.JsonException>( () => ReadFixture( false, size ) );
	}

	[TestMethod]
	public void RejectsIncompatibleLayoutsInsteadOfDiscardingSculpt()
	{
		Assert.ThrowsException<System.Text.Json.JsonException>( () => ReadFixture( false, version: 2 ) );
	}

	[TestMethod]
	public void DetailFollowsCompactedFaces()
	{
		var mesh = new PolygonMesh();
		var deleted = Quad( mesh );
		var face = Quad( mesh );
		mesh.SetSubdivisionLevel( face, 2 );
		mesh.EditSubdivisionOffsets( face )[^1] = Vector3.Up * 8;
		mesh.RemoveFaces( [deleted] );

		using var blobs = BlobDataSerializer.Capture();
		var copy = Json.Deserialize<PolygonMesh>( Json.Serialize( mesh ) );
		copy.Rebuild();
		Assert.AreEqual( 8f, copy.GetSubdivisionSurface( copy.FaceHandles.Single() ).Positions[^1].z );
	}

	[TestMethod]
	public void LevelSurvivesRoundTrip()
	{
		var mesh = new PolygonMesh();
		var face = Quad( mesh );
		var original = Json.Serialize( mesh );
		mesh.SetSubdivisionLevel( face, 3 );
		var restored = Json.Deserialize<PolygonMesh>( Json.Serialize( mesh ) );
		Assert.AreEqual( 3, restored.GetSubdivisionLevel( restored.FaceHandles.Single() ) );
		mesh.SetSubdivisionLevel( face, 0 );
		Assert.AreEqual( original, Json.Serialize( mesh ) );
	}
}
