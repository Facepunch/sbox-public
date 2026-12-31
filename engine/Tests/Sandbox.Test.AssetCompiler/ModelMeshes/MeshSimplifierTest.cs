using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.ModelMeshes;
using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

[TestClass]
public class MeshSimplifierTest
{
	const int Side = 12;

	readonly List<string> warnings = [];

	static Kv3Value Node( string members ) => Kv3TextSerializer.Parse( $"<!-- kv3 encoding:text:version{{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d}} format:generic:version{{7412167c-06e9-4698-aff2-e63eb59037e7}} -->\n{{\n{members}\n}}" ).Root;

	/// <summary>
	/// A square of quads with its corner at the origin, in two materials: "left" up to the middle and "right" from there,
	/// where texture coordinates start over. It's skinned to one bone at its left that fades to another at its right.
	/// </summary>
	static ModelMesh Sheet( Func<int, int, float> height, float x = 0 )
	{
		const int wide = Side + 1;
		var mesh = new SourceMesh { Name = "sheet", Positions = new Vector3[wide * wide], FaceSizes = new int[Side * Side], FaceMaterials = new int[Side * Side], Corners = new int[Side * Side * 4] };
		var (normals, texCoords, colors) = (new float[wide * wide * 3], new float[wide * wide * 4], new float[wide * wide * 4]);
		var texCoordCorners = new int[mesh.Corners.Length];
		for ( var i = 0; i < wide * wide; i++ )
		{
			var (column, row) = (i % wide, i / wide);
			mesh.Positions[i] = new( x + column, row, height( column, row ) );
			normals[i * 3 + 2] = 1;
			(texCoords[i * 2], texCoords[i * 2 + 1]) = (column / (float)Side, row / (float)Side);
			(texCoords[(wide * wide + i) * 2], texCoords[(wide * wide + i) * 2 + 1]) = (column / (float)Side + 3, row / (float)Side);
			colors[i * 4] = i;
		}
		for ( var face = 0; face < Side * Side; face++ )
		{
			var (column, row) = (face % Side, face / Side);
			(mesh.FaceSizes[face], mesh.FaceMaterials[face]) = (4, column < Side / 2 ? 0 : 1);
			var first = row * wide + column;
			(int, int, int, int) corners = (first, first + 1, first + 1 + wide, first + wide);
			(mesh.Corners[face * 4], mesh.Corners[face * 4 + 1], mesh.Corners[face * 4 + 2], mesh.Corners[face * 4 + 3]) = corners;
			for ( var i = face * 4; i < face * 4 + 4; i++ ) texCoordCorners[i] = mesh.Corners[i] + mesh.FaceMaterials[face] * wide * wide;
		}
		mesh.Materials.AddRange( [new() { Name = "left.vmat" }, new() { Name = "right.vmat" }, new() { Name = "unused.vmat" }] );
		mesh.Streams.Add( new( "normal", 0, 3 ) { Values = normals, Corners = [.. mesh.Corners] } );
		mesh.Streams.Add( new( "texcoord", 0, 2 ) { Values = texCoords, Corners = texCoordCorners } );
		mesh.Streams.Add( new( "color", 0, 4 ) { Values = colors, Corners = [.. mesh.Corners] } );
		mesh.Skin = new()
		{
			Joints = [0, 1],
			Starts = [.. Enumerable.Range( 0, wide * wide + 1 ).Select( i => i * 2 )],
			Influences = [.. mesh.Positions.SelectMany( ( _, i ) => ((int, float)[])[(0, 1 - i % wide / (float)Side), (1, i % wide / (float)Side)] )],
		};
		return new( mesh, [new( "one", -1, Transform.Zero ), new( "two", 0, Transform.Zero )] );
	}

	static ModelMesh Flat() => Sheet( ( x, y ) => 0 );

	static ModelMesh Bumpy() => Sheet( ( x, y ) => MathF.Sin( x * 1.3f ) * MathF.Cos( y * 1.7f ) );

	static int TrianglesOf( ModelMesh mesh ) => mesh.Mesh.FaceSizes.Length;

	ModelMesh Simplify( ModelMesh mesh, LodSimplification options ) => mesh.Simplify( options, out _, warnings.Add );

	/// <summary>How much area each material has.</summary>
	static float[] AreasOf( ModelMesh mesh )
	{
		var areas = new float[mesh.Mesh.Materials.Count];
		for ( var i = 0; i < mesh.Mesh.FaceSizes.Length; i++ )
		{
			var (a, b, c) = (PlaceOf( mesh, i * 3 ), PlaceOf( mesh, i * 3 + 1 ), PlaceOf( mesh, i * 3 + 2 ));
			areas[mesh.Mesh.FaceMaterials[i]] += Vector3.Cross( b - a, c - a ).z / 2;
		}
		return areas;
	}

	static Vector3 PlaceOf( ModelMesh mesh, int corner ) => mesh.Mesh.Positions[mesh.Mesh.Corners[corner]];

	/// <summary>Edges that only have a triangle on one side, by where they are.</summary>
	static int OpenEdgesOf( ModelMesh mesh )
	{
		var edges = new HashSet<(Vector3, Vector3)>();
		for ( var i = 0; i < mesh.Mesh.Corners.Length; i++ ) edges.Add( (PlaceOf( mesh, i ), PlaceOf( mesh, i % 3 == 2 ? i - 2 : i + 1 )) );
		return edges.Count( x => !edges.Contains( (x.Item2, x.Item1) ) );
	}

	/// <summary>Everything a corner has.</summary>
	static string DataOf( ModelMesh mesh, int corner )
	{
		var streams = mesh.Mesh.Streams.Select( x => string.Join( ",", x.Values.AsSpan( x.Corners[corner] * x.Components, x.Components ).ToArray() ) );
		var vertex = mesh.Mesh.Corners[corner];
		var skin = mesh.Mesh.Skin;
		return $"{mesh.Mesh.Positions[vertex]} {string.Join( " ", streams )} {string.Join( " ", skin.Influences[skin.Starts[vertex]..skin.Starts[vertex + 1]] )}";
	}

	[TestMethod]
	public void FlatSurfacesNeedFewTriangles()
	{
		var mesh = Flat().Simplify( new() { Reduction = 0.3f, Regularity = 0 }, out var error );
		var expected = (int)(Side * Side * 2 * 0.3f);
		Assert.IsTrue( TrianglesOf( mesh ) <= expected && TrianglesOf( mesh ) > expected * 0.8f, $"{TrianglesOf( mesh )} rather than {expected}" );
		Assert.IsTrue( error < 0.001f, $"{error}" );
		Assert.AreEqual( Side * Side / 2, AreasOf( mesh )[0], 0.01f );
		Assert.AreEqual( Side * Side / 2, AreasOf( mesh )[1], 0.01f );
		Assert.IsTrue( mesh.Mesh.FaceSizes.All( x => x == 3 ) );
	}

	[TestMethod]
	[DataRow( false, false )]
	[DataRow( true, false )]
	[DataRow( true, true )]
	public void CornersKeepWhatTheyHad( bool crossSeams, bool lockBorders )
	{
		var full = Bumpy();
		var known = Enumerable.Range( 0, full.Mesh.Corners.Length ).Select( x => DataOf( full, x ) ).ToHashSet();
		var mesh = Simplify( full, new() { Reduction = 0.3f, CrossSeams = crossSeams, KeepTexCoordSeams = false, LockBorders = lockBorders } );
		Assert.IsTrue( TrianglesOf( mesh ) < Side * Side );
		for ( var i = 0; i < mesh.Mesh.Corners.Length; i++ ) Assert.IsTrue( known.Contains( DataOf( mesh, i ) ), DataOf( mesh, i ) );
		Assert.AreEqual( "one two", string.Join( " ", mesh.Bones.Select( x => x.Name ) ) );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void SeamsStayClosed( bool crossSeams )
	{
		var mesh = Simplify( Bumpy(), new() { Reduction = 0.3f, CrossSeams = crossSeams } );
		Assert.AreEqual( Side * 4, OpenEdgesOf( mesh ) );
	}

	[TestMethod]
	public void SeamsOfTextureCoordinatesStayWhereTheyAre()
	{
		foreach ( var options in (LodSimplification[])[new(), new() { CrossSeams = true }] )
		{
			var mesh = Simplify( Bumpy(), options with { Reduction = 0.3f } );
			for ( var i = 0; i < mesh.Mesh.Corners.Length; i++ )
			{
				var isLeft = mesh.Mesh.FaceMaterials[i / 3] == 0;
				Assert.AreEqual( isLeft, mesh.Mesh.Streams[1].Values[mesh.Mesh.Streams[1].Corners[i] * 2] < 2 );
				Assert.IsTrue( isLeft ? PlaceOf( mesh, i ).x <= Side / 2 : PlaceOf( mesh, i ).x >= Side / 2 );
			}
		}
	}

	[TestMethod]
	public void BordersOnlyMoveWhenTheyCan()
	{
		Assert.AreEqual( Side * 4, OpenEdgesOf( Simplify( Flat(), new() { Reduction = 0.05f } ) ) );

		var mesh = Simplify( Flat(), new() { Reduction = 0.05f, LockBorders = false } );
		Assert.IsTrue( OpenEdgesOf( mesh ) < Side * 2 );
		Assert.AreEqual( Side * Side, AreasOf( mesh ).Sum(), 0.01f );
	}

	[TestMethod]
	public void TheErrorIsLimited()
	{
		var loose = Bumpy().Simplify( new() { Reduction = 0.1f, LockBorders = false }, out var looseError );
		var tight = Bumpy().Simplify( new() { Reduction = 0.1f, LockBorders = false, MaxError = looseError / 4 }, out var tightError );
		Assert.IsTrue( tightError <= looseError / 4 );
		Assert.IsTrue( TrianglesOf( tight ) > TrianglesOf( loose ) );
	}

	[TestMethod]
	public void SmallPartsAreLeftOutWhenTheyCanBe()
	{
		var full = Bumpy();
		var speck = full.Mesh.Positions.Length;
		full.Mesh.Positions = [.. full.Mesh.Positions, new( 20, 0, 0 ), new( 20.1f, 0, 0 ), new( 20, 0.1f, 0 )];
		full.Mesh.Corners = [.. full.Mesh.Corners, speck, speck + 1, speck + 2];
		(full.Mesh.FaceSizes, full.Mesh.FaceMaterials) = ([.. full.Mesh.FaceSizes, 3], [.. full.Mesh.FaceMaterials, 0]);
		for ( var i = 0; i < full.Mesh.Streams.Count; i++ ) full.Mesh.Streams[i] = full.Mesh.Streams[i] with { Corners = [.. full.Mesh.Streams[i].Corners, 0, 0, 0] };
		full.Mesh.Skin = null;

		Assert.IsTrue( Simplify( full, new() { Reduction = 0.3f } ).Mesh.Corners.Contains( speck ) );
		Assert.IsFalse( Simplify( full, new() { Reduction = 0.3f, PruneParts = true } ).Mesh.Corners.Contains( speck ) );
	}

	[TestMethod]
	public void MorphTargetsMoveTheSameVertices()
	{
		var full = Bumpy();
		var moved = Enumerable.Range( 0, full.Mesh.Positions.Length ).Where( x => x % 3 == 0 ).ToArray();
		var bent = Enumerable.Range( 0, full.Mesh.Corners.Length ).Where( x => full.Mesh.Corners[x] % 3 == 0 ).ToArray();
		full.Mesh.Shapes.Add( new()
		{
			Name = "wave",
			Vertices = moved,
			Positions = [.. moved.Select( x => new Vector3( 0, 0, x ) )],
			NormalCorners = bent,
			Normals = [.. bent.Select( x => new Vector3( full.Mesh.Corners[x], 0, 0 ) )],
		} );
		full.MorphControls.Add( new( "wave" ) );

		var mesh = Simplify( full, new() { Reduction = 0.4f } );
		var shape = mesh.Mesh.Shapes.Single();
		CollectionAssert.AreEqual( moved, shape.Vertices );
		var corners = Enumerable.Range( 0, mesh.Mesh.Corners.Length ).Where( x => mesh.Mesh.Corners[x] % 3 == 0 ).ToArray();
		Assert.IsTrue( corners.Length > 0 );
		CollectionAssert.AreEqual( corners, shape.NormalCorners );
		for ( var i = 0; i < corners.Length; i++ ) Assert.AreEqual( mesh.Mesh.Corners[corners[i]], shape.Normals[i].x );
		Assert.AreEqual( "wave", mesh.MorphControls.Single().Name );
	}

	[TestMethod]
	public void LipsThatTouchStayApart()
	{
		// Two sheets that share where their edges are, which a morph target takes one of away from the other
		var (upper, lower) = (Flat().Mesh, Sheet( ( x, y ) => 0, Side ).Mesh);
		var count = upper.Positions.Length;
		var mesh = new SourceMesh
		{
			Name = "mouth",
			Positions = [.. upper.Positions, .. lower.Positions],
			Corners = [.. upper.Corners, .. lower.Corners.Select( x => count + x )],
			FaceSizes = [.. upper.FaceSizes, .. lower.FaceSizes],
			FaceMaterials = new int[upper.FaceSizes.Length * 2],
		};
		mesh.Materials.Add( new() { Name = "skin.vmat" } );
		mesh.Shapes.Add( new() { Name = "open", Vertices = [.. Enumerable.Range( count, count )], Positions = [.. Enumerable.Repeat( new Vector3( 5, 0, 0 ), count )] } );

		var simple = Simplify( new( mesh ), new() { Reduction = 0.4f, LockBorders = false } );
		for ( var i = 0; i < simple.Mesh.Corners.Length; i += 3 )
		{
			var sides = simple.Mesh.Corners.AsSpan( i, 3 ).ToArray().Select( x => x < count ).Distinct().Count();
			Assert.AreEqual( 1, sides );
		}
	}

	[TestMethod]
	public void MaterialsAreReplacedOrLeftOut()
	{
		var half = Side * Side / 2;
		CollectionAssert.AreEqual( new[] { 0, half, 0 }, AreasOf( Simplify( Flat(), new() { MaterialCulls = [new( "LEFT.vmat", null )] } ) ).Select( x => (int)MathF.Round( x ) ).ToArray() );
		CollectionAssert.AreEqual( new[] { half * 2, 0, 0 }, AreasOf( Simplify( Flat(), new() { MaterialCulls = [new( "right.vmat", "left.vmat" )] } ) ).Select( x => (int)MathF.Round( x ) ).ToArray() );
		Assert.AreEqual( 0, warnings.Count );

		CollectionAssert.AreEqual( new[] { half, half, 0 }, AreasOf( Simplify( Flat(), new() { MaterialCulls = [new( "right.vmat", "other.vmat" )] } ) ).Select( x => (int)MathF.Round( x ) ).ToArray() );
		Assert.AreEqual( 1, warnings.Count );
		CollectionAssert.AreEqual( new[] { half, half, 0 }, AreasOf( Simplify( Flat(), new() { MaterialCulls = [new( "right.vmat", null ), new( "left.vmat", null )] } ) ).Select( x => (int)MathF.Round( x ) ).ToArray() );
		Assert.AreEqual( 2, warnings.Count );
	}

	[TestMethod]
	public void ColorsAreLeftOut() =>
		Assert.AreEqual( "normal texcoord", string.Join( " ", Simplify( Flat(), new() { RemoveColors = true } ).Mesh.Streams.Select( x => x.Semantic ) ) );

	[TestMethod]
	public void TheFullMeshStaysAsItWas()
	{
		var (full, same) = (Bumpy(), Bumpy());
		var mesh = Simplify( full, new() );
		mesh.Resize( new( 3, true, false, false, false ) );
		mesh.RenameBones( x => "bone" );
		CollectionAssert.AreEqual( same.Mesh.Positions, full.Mesh.Positions );
		CollectionAssert.AreEqual( same.Mesh.Corners, full.Mesh.Corners );
		CollectionAssert.AreEqual( same.Mesh.Streams[0].Values, full.Mesh.Streams[0].Values );
		Assert.AreEqual( "one", full.Bones[0].Name );
	}

	[TestMethod]
	public void DamagedMeshesDoNotStopIt()
	{
		var mesh = Bumpy();
		mesh.Mesh.Positions[5] = new( float.NaN, 0, 0 );
		mesh.Mesh.Positions[40] = new( float.MaxValue, 0, 0 );
		mesh.Mesh.Corners[100] = mesh.Mesh.Corners[101];
		Simplify( mesh, new() { Reduction = 0.1f, PruneParts = true, CrossSeams = true } );

		var one = Flat();
		Array.Fill( one.Mesh.Positions, new Vector3( 1, 2, 3 ) );
		Simplify( one, new() { PruneParts = true } );
		Assert.AreEqual( 0, TrianglesOf( Simplify( new( new() { Name = "nothing" } ), new() ) ) );
	}

	[TestMethod]
	public void OptionsAreReadFromTheDocument()
	{
		var usual = LodSimplification.Read( Node( "" ), warnings.Add );
		Assert.AreEqual( new LodSimplification() with { MaterialCulls = usual.MaterialCulls }, usual );

		var options = LodSimplification.Read( Node( """
			auto_reduction = 0.99
			auto_max_error = 3.0
			auto_lock_border_vertices = false
			auto_permissive_simplification = true
			auto_protect_uv_seams = false
			auto_regularize = 2
			auto_prune_isolated_components = true
			auto_strip_vertex_color = true
			auto_material_culling_enabled = true
			material_culls =
			[
				{ material = "a.vmat" remove = true },
				{ material = "b.vmat" replacement = "c.vmat" },
				{ material = "d.vmat" },
				{ material = "e.vmat" replacement = "A.vmat" },
			]
			""" ), warnings.Add );
		Assert.AreEqual( new LodSimplification { Reduction = 0.95f, MaxError = 1, LockBorders = false, CrossSeams = true, KeepTexCoordSeams = false, Regularity = 2, PruneParts = true, RemoveColors = true, MaterialCulls = options.MaterialCulls }, options );
		CollectionAssert.AreEqual( new LodSimplification.MaterialCull[] { new( "a.vmat", null ), new( "b.vmat", "c.vmat" ) }, options.MaterialCulls.ToArray() );
		Assert.AreEqual( 2, warnings.Count );
	}

	static readonly string[] levels =
	[
		"meshes = [ \"body\", \"hat\" ]",
		"auto_simplify_mode = 1 auto_reduction = 0.5",
		"meshes = [ \"box\" ]",
		"auto_simplify_mode = 2 auto_reduction = 0.25 meshes = [ \"BODY\" ]",
		"auto_simplify_mode = 1 auto_reduction = 0.5",
	];

	[TestMethod]
	public void LevelsAreMadeOfTheOnesBefore()
	{
		var (body, hat) = (Bumpy(), Bumpy());
		hat.Mesh.Shapes.Add( new() { Name = "shake" } );
		var lods = AutoLods.Create( [.. levels.Select( Node )], [("body", body), ("hat", hat), ("box", Flat())], ( level, severity, text ) => warnings.Add( text ) );
		Assert.AreEqual( "1:0 1:1 3:0 4:0", string.Join( " ", lods.Select( x => $"{x.Level}:{x.Source}" ) ) );
		Assert.AreEqual( Side * Side, TrianglesOf( lods[0].Mesh ), 2 );
		Assert.AreEqual( Side * Side / 2, TrianglesOf( lods[2].Mesh ), 2 );
		Assert.AreEqual( 0, lods[1].Mesh.Mesh.Shapes.Count );
		Assert.AreEqual( 1, hat.Mesh.Shapes.Count );

		// The last one is made from the full mesh, but both reductions and errors count
		var last = body.Simplify( new() { Reduction = 0.125f }, out var error );
		CollectionAssert.AreEqual( last.Mesh.Corners, lods[3].Mesh.Mesh.Corners );
		Assert.AreEqual( lods[2].Error + error, lods[3].Error );
		Assert.AreEqual( "body_autolod4", AutoLods.NameOf( "body", 4 ) );
	}

	[TestMethod]
	public void LevelsWithNothingLeftAreErrors()
	{
		var errors = new List<int>();
		var lods = AutoLods.Create( [Node( "meshes = [ \"body\" ]" ), Node( "auto_simplify_mode = 1" )], [("body", new( new() { Name = "body" } ))], ( level, severity, text ) =>
		{
			if ( severity == CompileSeverity.Error ) errors.Add( level );
		} );
		Assert.AreEqual( 0, lods.Count );
		CollectionAssert.AreEqual( new[] { 1 }, errors );
	}

	[TestMethod]
	public void LevelsStartFurtherAwayTheMoreTheyShow()
	{
		Assert.AreEqual( 6, AutoLods.DistanceOf( 3, 0 ) );
		Assert.AreEqual( 25, AutoLods.DistanceOf( 3, 0.05f ), 0.001f );
		Assert.AreEqual( 100, AutoLods.DistanceOf( 3, 1 ) );
	}
}
