using Borealis.Source2.Models;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

[TestClass]
public class MeshCompilerTest
{
	readonly List<string> warnings = [];

	static void AreClose( Vector3 expected, Vector3 actual, float tolerance = 1e-4f ) => Assert.IsTrue( expected.Distance( actual ) <= tolerance, $"{actual} isn't {expected}" );

	/// <summary>A flat grid of quads facing up, with texture coordinates from 0 to 1 over it.</summary>
	static SourceMesh Grid( int size = 1, string material = "wood", Vector3 at = default )
	{
		var row = size + 1;
		var mesh = new SourceMesh
		{
			Name = "grid",
			Positions = [.. Enumerable.Range( 0, row * row ).Select( i => at + new Vector3( i % row, i / row, 0 ) )],
			Corners = [.. Enumerable.Range( 0, size * size ).Select( i => i / size * row + i % size ).SelectMany( x => new[] { x, x + 1, x + row + 1, x + row } )],
			FaceSizes = [.. Enumerable.Repeat( 4, size * size )],
			FaceMaterials = new int[size * size],
		};
		mesh.Materials.Add( new() { Name = material } );
		mesh.Streams.Add( new( "normal", 0, 3 ) { Values = [0, 0, 1], Corners = new int[mesh.Corners.Length] } );
		mesh.Streams.Add( new( "texcoord", 0, 2 ) { Values = [.. mesh.Positions.SelectMany( x => new[] { (x.x - at.x) / size, (x.y - at.y) / size } )], Corners = [.. mesh.Corners] } );
		return mesh;
	}

	static SourceSkin SkinOf( params (int Joint, float Weight)[][] vertices )
	{
		var skin = new SkinBuilder();
		foreach ( var vertex in vertices )
		{
			foreach ( var (joint, weight) in vertex ) skin.Add( joint, weight );
			skin.EndVertex();
		}
		return skin.ToSkin();
	}

	TestMeshes.Draw[] Draws( MeshDescription description ) => TestMeshes.Read( TestMeshes.Compile( description, warnings ) );

	[TestMethod]
	public void CornersThatAreTheSameAreOneVertex()
	{
		var made = TestMeshes.Compile( new() { Mesh = Grid( 2 ) }, warnings );
		Assert.AreEqual( (9, 8), (made.VertexCount, made.TriangleCount) );
		CollectionAssert.AreEqual( new[] { "wood.vmat" }, made.Materials.ToArray() );

		var draw = TestMeshes.Read( made ).Single();
		CollectionAssert.AreEqual( new[] { "position0", "texcoord0", "normal0" }, draw.Fields.Keys.ToArray() );
		Assert.AreEqual( 8, Enumerable.Range( 0, 8 ).Count( i => Math.Abs( draw.Facing( i ).z - 1 ) < 1e-5f ), "Each still faces up" );
		for ( var i = 0; i < 9; i++ )
		{
			var (normal, tangent) = TangentFrame.UnpackOctDiamond( BitConverter.ToUInt32( draw.Fields["normal0"].Values[i] ) );
			AreClose( new( 0, 0, 1 ), new( normal.X, normal.Y, normal.Z ), 0.005f );
			AreClose( new( 1, 0, 0 ), new( tangent.X, tangent.Y, tangent.Z ), 0.01f );
			var coordinate = draw.Fields["texcoord0"].Values[i];
			Assert.AreEqual( draw.Positions[i].x / 2, (float)BitConverter.ToHalf( coordinate, 0 ) );
			Assert.AreEqual( draw.Positions[i].y / 2, (float)BitConverter.ToHalf( coordinate, 2 ) );
		}

		var scene = made.Data.GetArray( "m_sceneObjects" )[0];
		Assert.AreEqual( new Vector3( 2, 2, 0 ), scene.GetVector3( "m_vMaxBounds" ) );
		var call = scene.GetArray( "m_drawCalls" )[0];
		Assert.AreEqual( 2, call.GetFloat( "m_flUvDensity" ), 1e-4f );
		Assert.IsTrue( call.GetBool( "m_bUseCompressedNormalTangent" ) );
		Assert.IsTrue( call.GetBool( "m_bIsNotMatchedToMaterial" ), "There's no material to say what it needs" );
		Assert.IsTrue( call.GetBool( "m_bHasCullingData" ), "It can't be seen from below" );
		Assert.AreEqual( 0, warnings.Count );
	}

	[TestMethod]
	public void SeamsStayApart()
	{
		// The second quad's texture starts again, and the colors of the last differ
		var mesh = Grid( 1 );
		var other = Grid( 1, at: new( 1, 0, 0 ) );
		var last = Grid( 1, at: new( 2, 0, 0 ) );
		mesh.Streams.Add( new( "color", 0, 4 ) { Type = SourceStreamType.Color, Values = [1, 1, 1, 1], Corners = new int[4] } );
		other.Streams.Add( new( "color", 0, 4 ) { Type = SourceStreamType.Color, Values = [1, 1, 1, 1], Corners = new int[4] } );
		last.Streams.Add( new( "color", 0, 4 ) { Type = SourceStreamType.Color, Values = [0.5f, 0, 0, 1], Corners = new int[4] } );
		var scene = new SourceScene();
		var merged = MeshMerge.Merge( scene, [mesh, other, last], new(), x => x.Name );
		var draw = Draws( new() { Mesh = merged } ).Single();
		Assert.AreEqual( 12, draw.Positions.Length );
		CollectionAssert.AreEqual( new byte[] { 128, 0, 0, 255 }, draw.Fields["color0"].Values[Array.FindIndex( draw.Positions, x => x.x == 3 )] );
	}

	[TestMethod]
	public void DrawsAreInTheOrderOfMaterials()
	{
		var mesh = new SourceMesh
		{
			Positions = [new( 0, 0, 0 ), new( 1, 0, 0 ), new( 0, 1, 0 )],
			Corners = [0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2],
			FaceSizes = [3, 3, 3, 3],
			FaceMaterials = [2, 0, 3, 2],
		};
		foreach ( var name in new[] { "b", "unused", "a", "B" } ) mesh.Materials.Add( new() { Name = name } );
		var draws = Draws( new() { Mesh = mesh } );
		Assert.AreEqual( "b.vmat 2, a.vmat 2", string.Join( ", ", draws.Select( x => $"{x.Material} {x.Indices.Length / 3}" ) ) );
	}

	[TestMethod]
	public void BadPolygonsAreLeftOut()
	{
		var mesh = Grid( 2 );
		mesh.Positions[0] = new( float.NaN, 0, 0 );
		mesh.Corners[4] = mesh.Corners[5] = mesh.Corners[6];
		Assert.AreEqual( 4, Draws( new() { Mesh = mesh } ).Single().Indices.Length / 3 );
		StringAssert.Contains( warnings.Single(), "1 of its 9 vertices" );
	}

	[TestMethod]
	public void NothingIsAnEmptyMesh()
	{
		var made = TestMeshes.Compile( new() { Mesh = new(), Attachments = [new( "eyes", [new( "head", new( new( 1, 2, 3 ) ) )] )], Bones = [new( "head", -1, Transform.Zero )] } );
		Assert.IsTrue( made.IsEmpty );
		Assert.AreEqual( 0, made.Data.GetArray( "m_sceneObjects" ).Count );
		CollectionAssert.AreEqual( new[] { "head" }, made.Bones.ToArray(), "The attachment needs it" );
	}

	[TestMethod]
	public void LargeMeshesHaveLargeIndices()
	{
		var grid = Grid( 260 );
		var draw = Draws( new() { Mesh = grid } ).Single();
		Assert.AreEqual( 261 * 261, draw.Positions.Length );
		Assert.IsTrue( draw.Indices.Max() > ushort.MaxValue );
		Assert.AreEqual( 260 * 260, Enumerable.Range( 0, 260 * 260 * 2 ).Sum( i => draw.Facing( i ).z / 2 ), 0.01f );
	}

	[TestMethod]
	public void TangentsWithoutASideAreNotUsed()
	{
		// Without texture coordinates the file's own would be, if they could
		static SourceMesh Mesh( params SourceStream[] tangents )
		{
			var mesh = Grid();
			mesh.Streams.RemoveAll( x => x.Semantic == "texcoord" );
			mesh.Streams.AddRange( tangents );
			return mesh;
		}
		var draw = Draws( new() { Mesh = Mesh( new SourceStream( "tangent", 0, 3 ) { Values = [1, 0, 0], Corners = new int[4] } ) } ).Single();
		CollectionAssert.AreEqual( Draws( new() { Mesh = Mesh() } ).Single().Fields["normal0"].Values[0], draw.Fields["normal0"].Values[0] );
	}

	[TestMethod]
	public void FullTangentsAreFloats()
	{
		var draw = Draws( new() { Mesh = Grid(), FullTangents = true } ).Single();
		Assert.AreEqual( ColorFormat.R32G32B32_FLOAT, draw.Fields["normal0"].Format );
		CollectionAssert.AreEqual( new[] { 1f, 0, 0, 1 }, draw.Floats( "tangent0" )[0].Select( x => MathF.Round( x, 4 ) ).ToArray() );
		Assert.AreEqual( ColorFormat.R32G32_FLOAT, Draws( new() { Mesh = Grid(), HighPrecisionTexCoords = true } ).Single().Fields["texcoord0"].Format );

		// Coordinates that are far out are too coarse as half floats
		var far = Grid();
		far.Streams[1].Values[0] = 40;
		Assert.AreEqual( ColorFormat.R32G32_FLOAT, Draws( new() { Mesh = far } ).Single().Fields["texcoord0"].Format );
	}

	[TestMethod]
	public void MirroredTexturesHaveTheirOwnVertices()
	{
		// The texture goes the other way on the second quad
		var mesh = Grid( 2 );
		var coordinates = mesh.Streams[1].Values;
		for ( var i = 0; i < 9; i++ ) coordinates[i * 2] = Math.Abs( mesh.Positions[i].x - 1 );
		var draw = Draws( new() { Mesh = mesh, FullTangents = true } ).Single();
		Assert.AreEqual( 12, draw.Positions.Length );
		foreach ( var tangent in draw.Floats( "tangent0" ) ) Assert.AreEqual( tangent[0], tangent[3], 1e-4f, "It points where the texture goes, and says when that's mirrored" );
	}

	[TestMethod]
	public void SkinIsPacked()
	{
		var mesh = Grid();
		mesh.Skin = SkinOf( [(0, 1)], [(0, 0.25f), (1, 0.75f)], [(1, 0.1f), (2, 0.1f), (3, 0.1f), (4, 0.3f), (0, 0.4f)], [] );
		var made = TestMeshes.Compile( new()
		{
			Mesh = mesh,
			Joints = ["root", "a", "b", "c", "d"],
			Bones = [new( "Root", -1, new( new( 0, 0, 10 ) ) ), new( "middle", 0, Transform.Zero ), new( "unused", 1, Transform.Zero ), new( "a", 1, new( new( 1, 0, 0 ) ) ), new( "b", 3, Transform.Zero ), new( "c", 0, Transform.Zero ), new( "d", 0, Transform.Zero )],
		}, warnings );
		CollectionAssert.AreEqual( new[] { "Root", "a", "b", "c", "d" }, made.Bones.ToArray(), "Only those something moves with" );
		StringAssert.Contains( warnings.Single(), "1 of its 4 vertices" );

		var bones = made.Data.Get( "m_skeleton" ).GetArray( "m_bones" );
		Assert.AreEqual( "Root", bones[1].GetString( "m_parentName" ), "Its parent isn't there" );
		Assert.AreEqual( -10, bones[0].GetArray( "m_invBindPose" )[11].AsDouble() );

		var draw = TestMeshes.Read( made ).Single();
		var (joints, weights) = (draw.Fields["blendindices0"].Values, draw.Fields["blendweights0"].Values);
		string At( float x, float y )
		{
			var vertex = Array.IndexOf( draw.Positions, new( x, y, 0 ) );
			return string.Join( " ", joints[vertex].Zip( weights[vertex] ).Where( x => x.Second > 0 ).OrderBy( x => x.First ).Select( x => $"{made.Bones[x.First]}:{x.Second}" ) );
		}
		Assert.AreEqual( "Root:255", At( 0, 0 ) );
		Assert.AreEqual( "Root:64 a:191", At( 1, 0 ) );
		Assert.AreEqual( "Root:255", At( 1, 1 ), "Without weights it goes with the root" );
		Assert.AreEqual( 5, made.Data.Get( "m_skeleton" ).GetInt( "m_nBoneWeightCount" ) );
		var five = weights[Array.IndexOf( draw.Positions, new( 0, 1, 0 ) )];
		Assert.AreEqual( 8, five.Length );
		Assert.AreEqual( 5, five.Count( w => w > 0 ) );
		Assert.AreEqual( 255, five.Sum( w => w ) );
	}

	[TestMethod]
	[DataRow( 4, 1 )]
	[DataRow( 4, 300 )]
	[DataRow( 8, 1 )]
	[DataRow( 8, 300 )]
	[DataRow( 9, 300 )]
	public void SkinKeepsTheStrongestEightPairs( int count, int firstJoint )
	{
		var mesh = new VertexMesh
		{
			Positions = [Vector3.Zero],
			Influences = count,
			Joints = Enumerable.Range( firstJoint, count ).ToArray(),
			Weights = Enumerable.Range( 1, count ).Select( i => (float)i ).ToArray()
		};
		var layout = VertexLayout.Create( mesh, null, false, message => Assert.Fail( message ) );
		var bytes = new byte[layout.Stride];
		VertexPacker.Pack( mesh, layout, bytes );
		var slots = Math.Min( count, 8 );
		var width = firstJoint > 255 ? 2 : 1;
		Assert.AreEqual( 12 + slots * (width + 1), bytes.Length );
		for ( int i = 0; i < slots; ++i )
		{
			int bone = width == 1 ? bytes[12 + i] : BitConverter.ToUInt16( bytes, 12 + i * 2 );
			Assert.AreEqual( firstJoint + count - 1 - i, bone );
		}
		Assert.AreEqual( 255, bytes[^slots..].Sum( w => w ) );
		Assert.IsTrue( bytes[^1] > 0 );
	}

	[TestMethod]
	public void UnknownBonesAreErrors()
	{
		var mesh = Grid();
		mesh.Skin = SkinOf( [(0, 1)], [(0, 1)], [(0, 1)], [(0, 1)] );
		StringAssert.Contains( Assert.ThrowsException<CompileException>( () => Draws( new() { Mesh = mesh, Joints = ["tail"], Bones = [new( "root", -1, Transform.Zero )] } ) ).Message, "tail" );
		StringAssert.Contains( Assert.ThrowsException<CompileException>( () => Draws( new() { Mesh = mesh, ParentBone = "tail", Bones = [new( "root", -1, Transform.Zero )] } ) ).Message, "tail" );
	}

	[TestMethod]
	public void ParentBoneMovesIt()
	{
		var draw = Draws( new() { Mesh = Grid(), ParentBone = "HAND", Bones = [new( "hand", -1, new( new( 0, 0, 5 ), Rotation.FromYaw( 90 ) ) )] } ).Single();
		Assert.IsTrue( draw.Positions.Any( x => x.Distance( new( -1, 1, 5 ) ) < 1e-4f ) );
		Assert.IsFalse( draw.Fields.ContainsKey( "blendweights0" ), "One bone has all the weight" );
	}

	[TestMethod]
	public void MaterialsChooseWhatIsStored()
	{
		var made = new VertexMesh { Positions = new Vector3[3], Influences = 2, Joints = [0, 300, 0, 1, 0, 2], Weights = new float[6] };
		foreach ( var (semantic, index, size) in ((string, int, int)[])[("texcoord", 0, 2), ("texcoord", 1, 2), ("normal", 0, 3), ("tangent", 0, 4), ("wetness", 0, 1), ("curvature", 0, 1)] ) made.Streams.Add( new( semantic, index, size ) { Values = new float[size * 3] } );

		var signature = VertexSignature.Parse( """
			<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->
			{
				m_elems =
				[
					{ m_pName = "vPosition" m_pSemantic = "PosXyz" m_pD3DSemanticName = "POSITION" m_nD3DSemanticIndex = 0 },
					{ m_pName = "vNormal" m_pSemantic = "OptionallyCompressedTangentFrame" m_pD3DSemanticName = "NORMAL" m_nD3DSemanticIndex = 0 },
					{ m_pName = "vSecond" m_pSemantic = "LowPrecisionUv1" m_pD3DSemanticName = "TEXCOORD" m_nD3DSemanticIndex = 4 },
					{ m_pName = "vJoints" m_pSemantic = "BlendIndices" m_pD3DSemanticName = "BLENDINDICES" m_nD3DSemanticIndex = 0 },
					{ m_pName = "vMissing" m_pSemantic = "Color" m_pD3DSemanticName = "COLOR" m_nD3DSemanticIndex = 0 },
					{ m_pName = "nInstance" m_pSemantic = "" m_pD3DSemanticName = "TEXCOORD" m_nD3DSemanticIndex = 13 },
				]
			}
			""" );
		var layout = VertexLayout.Create( made, signature, false, warnings.Add );
		Assert.AreEqual( "POSITION0 R32G32B32_FLOAT, TEXCOORD4 R16G16_FLOAT, NORMAL0 R10G10B10A2_UNORM, BLENDINDICES0 R16G16_SINT, texcoord2 R32_FLOAT", string.Join( ", ", layout.Fields.Select( x => $"{x.Semantic}{x.Index} {x.Format}" ) ) );
		Assert.AreEqual( 28, layout.Stride );
		Assert.IsTrue( layout.IsMatched && layout.HasPackedFrame );
		Assert.AreEqual( 0, warnings.Count );

		var all = VertexLayout.Create( made, null, true, warnings.Add );
		CollectionAssert.AreEqual( new[] { "position", "texcoord", "texcoord", "normal", "tangent", "wetness", "blendindices", "blendweights", "curvature" }, all.Fields.Select( x => x.Semantic ).ToArray() );
		Assert.IsFalse( all.IsMatched );
	}

	[TestMethod]
	public void CurvatureIsWhereItBends()
	{
		// A sheet that's flat, then folds up smoothly
		var mesh = Grid( 12 );
		var normals = new float[mesh.Positions.Length * 3];
		for ( var i = 0; i < mesh.Positions.Length; i++ )
		{
			var angle = Math.Max( mesh.Positions[i].x - 8, 0 ) * 0.3f;
			(normals[i * 3], normals[i * 3 + 2]) = (-MathF.Sin( angle ), MathF.Cos( angle ));
		}
		mesh.Streams[0] = new( "normal", 0, 3 ) { Values = normals, Corners = [.. mesh.Corners] };
		var draw = Draws( new() { Mesh = mesh, Curvature = true } ).Single();
		Assert.AreEqual( "curvature0", draw.Fields.Keys.Last() );
		var curvature = draw.Floats( "curvature0" );
		for ( var i = 0; i < curvature.Length; i++ )
		{
			if ( draw.Positions[i].x < 4 ) Assert.AreEqual( 0, curvature[i][0], 1e-5f );
			if ( draw.Positions[i].x == 12 ) Assert.IsTrue( curvature[i][0] > 0.05f );
		}
	}

	[TestMethod]
	public void HairIsDrawnFromTheInside()
	{
		// Shells of a head that face forward, outermost first
		var mesh = new SourceMesh { Positions = [.. new[] { 3, 1, 2 }.SelectMany( x => new Vector3[] { new( x, -1, -1 ), new( x, 1, -1 ), new( x, 0, 1 ) } )], Corners = [.. Enumerable.Range( 0, 9 )], FaceSizes = [3, 3, 3], FaceMaterials = new int[3] };
		mesh.Materials.Add( new() { Name = "Hair" } );
		var draw = Draws( new() { Mesh = mesh, InsideOut = new Dictionary<string, InsideOutSort> { ["Hair"] = new( true ) } } ).Single();
		Assert.AreEqual( 6, draw.Indices.Length / 3, "The backs are there too" );
		Assert.AreEqual( 0, Enumerable.Range( 0, 6 ).Sum( i => draw.Facing( i ).x ), 1e-4f );

		var kept = Draws( new() { Mesh = mesh, KeepOrder = true } ).Single();
		CollectionAssert.AreEqual( Enumerable.Range( 0, 9 ).Select( x => (uint)x ).ToArray(), kept.Indices );
	}

	[TestMethod]
	public void ClosedMeshesAreSeenFromEverywhere()
	{
		Vector3[] positions = [new( 0, 0, 0 ), new( 1, 0, 0 ), new( 0, 1, 0 ), new( 0, 0, 1 )];
		Assert.IsNull( DrawCulling.Create( [0, 2, 1, 0, 1, 3, 1, 2, 3, 0, 3, 2], positions ) );
		var flat = DrawCulling.Create( [0, 1, 2], positions ).Value;
		Assert.AreEqual( (0, 0, 127), flat.Axis );
		Assert.IsNull( DrawCulling.Create( [0, 0, 1], positions ), "It has no front" );
	}

	[TestMethod]
	public void AttachmentsAndHitboxesAreWritten()
	{
		var made = TestMeshes.Compile( new()
		{
			Mesh = Grid(),
			ParentBone = "root",
			Bones = [new( "root", -1, Transform.Zero ), new( "hand", 0, Transform.Zero )],
			Attachments = [new( "grip", [new( "hand", new( new( 1, 2, 3 ) ), 0.5f ), new( "root", Transform.Zero, 0.5f )] ), new( "GRIP", [] )],
			HitboxSets = [new( "head", [new( "head", "root", MeshHitboxShape.Box )] ), new( "default", [new( "palm", "hand", MeshHitboxShape.Capsule ) { Max = new( 1 ), Radius = 2, Tags = ["arm", "arm", "hand"] }] )],
		} );
		var attachment = made.Data.GetArray( "m_attachments" ).Single().Get( "value" );
		Assert.AreEqual( 2, attachment.GetInt( "m_nInfluences" ) );
		Assert.AreEqual( 3, attachment.GetArray( "m_influenceNames" ).Count, "There's always room for the most" );

		var sets = made.Data.GetArray( "m_hitboxsets" );
		CollectionAssert.AreEqual( new[] { "head", "default" }, sets.Select( x => x.GetString( "key" ) ).ToArray() );
		var palm = sets[1].Get( "value" ).GetArray( "m_HitBoxes" )[0];
		Assert.AreEqual( 1, palm.GetInt( "m_nHitBoxIndex" ), "They're numbered over all sets" );
		Assert.AreEqual( 2, palm.GetInt( "m_nShapeType" ) );
		Assert.AreEqual( 2, palm.GetArray( "m_nHitboxTags" ).Count( x => x.AsDouble() != 0 ) );
	}
}
