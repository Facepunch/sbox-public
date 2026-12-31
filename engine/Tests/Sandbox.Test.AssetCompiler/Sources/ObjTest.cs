using System.Buffers.Binary;
using System.Text;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

[TestClass]
public class ObjTest
{
	static SourceScene Read( string text, string library = null ) =>
		SourceFile.Read( "models/test/thing.obj", Encoding.UTF8.GetBytes( text ), x => x == "models/test/thing.mtl" && library is not null ? Encoding.UTF8.GetBytes( library ) : null );

	const string Quad = "v 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nvt 0 0.25\nvn 0 0 1\n";

	static Vector3 At( float[] values, int index ) => new( values[index * 3], values[index * 3 + 1], values[index * 3 + 2] );

	static void AreClose( Vector3 expected, Vector3 actual ) => Assert.IsTrue( (expected - actual).Length < 1e-4f, $"{actual}, not {expected}" );

	[TestMethod]
	public void FacesAreRead()
	{
		var scene = Read( "# comment\r\n" + Quad.Replace( "\n", "\r\n" ) + "o  box\r\nusemtl Art\\Wood.001\r\nf 1/1/1 2/1/1 3/1/1 -1/-1/-1\r\nf 1//1 2//1\r\n" );
		var mesh = scene.Meshes.Single();
		Assert.AreEqual( "box", mesh.Name );
		CollectionAssert.AreEqual( new[] { 0, 1, 2, 3 }, mesh.Corners );
		CollectionAssert.AreEqual( new[] { 4 }, mesh.FaceSizes );
		CollectionAssert.AreEqual( new[] { 0f, 0.75f }, mesh.FindStream( "texcoord" ).Values );
		Assert.AreEqual( "art/wood.vmat", mesh.Materials.Single().Path );

		// Y is up and Z is forward
		var world = scene.WorldOf( mesh.Node );
		AreClose( new( 0, 1, 1 ), world.PointToWorld( mesh.Positions[2] ) );
		AreClose( new( 1, 0, 0 ), world.Rotation * new Vector3( 0, 0, 1 ) );
	}

	[TestMethod]
	public void MeshesEndWithTheirMaterialOrVertices()
	{
		var scene = Read( Quad + "g one\nf 1 2 3\ng two\nf 1 3 4\nusemtl skinSG\nf 2 3 4\nv 5 5 5\nf 2 3 5\n" );
		Assert.AreEqual( "one one.vmat 2, two skin.vmat 1, two skin.vmat 1", string.Join( ", ", scene.Meshes.Select( x => $"{x.Name} {x.Materials[0].Path} {x.FaceSizes.Length}" ) ) );
		Assert.AreEqual( 3, scene.Meshes[1].Positions.Length );
		CollectionAssert.AreEqual( new[] { 0, 1, 2 }, scene.Meshes[2].Corners );
	}

	[TestMethod]
	public void MeshesHaveOnlyTheVerticesTheyUse()
	{
		var scene = Read( Quad + "usemtl one\nf 4 2 1\nusemtl two\nf 1 4 3\n" );
		var mesh = scene.Meshes[0];
		CollectionAssert.AreEqual( new Vector3[] { new( 0, 0, 0 ), new( 1, 0, 0 ), new( 0, 1, 0 ) }, mesh.Positions );
		CollectionAssert.AreEqual( new[] { 2, 1, 0 }, mesh.Corners );
		CollectionAssert.AreEqual( new Vector3[] { new( 0, 0, 0 ), new( 1, 1, 0 ), new( 0, 1, 0 ) }, scene.Meshes[1].Positions );
		CollectionAssert.AreEqual( new[] { 0, 2, 1 }, scene.Meshes[1].Corners );
	}

	[TestMethod]
	public void MissingNormalsAreSmooth()
	{
		var mesh = Read( "v 0 0 0\nv 1 0 0\nv 0 1 0\nv 0 0 1\nf 1 2 3\nf 1 4 2\n" ).Meshes[0];
		var normals = mesh.FindStream( "normal" );
		Vector3 Of( int corner ) => At( normals.Values, normals.Corners[corner] );
		AreClose( new( 0, 0, 1 ), Of( 2 ) );
		AreClose( new Vector3( 0, 1, 1 ).Normal, Of( 0 ) );
	}

	[TestMethod]
	public void MaterialComesFromTheLibraryWhenNoneIsUsed()
	{
		const string faces = "mtllib thing.mtl\n" + Quad + "f 1 2 3\n";
		Assert.AreEqual( "rusty.vmat", Read( faces, "# mtl\nnewmtl rusty\nmap_Kd a.png\nnewmtl other\n" ).Meshes[0].Materials[0].Path );
		var missing = Read( faces );
		Assert.AreEqual( "default.vmat", missing.Meshes[0].Materials[0].Path );
		StringAssert.Contains( missing.Warnings.Single(), "thing.mtl" );
	}

	[TestMethod]
	public void BadFilesSayWhy()
	{
		static void Fails( string text, string message ) => StringAssert.Contains( Assert.ThrowsException<CompileException>( () => Read( text ) ).Message, message );
		Fails( Quad, "no faces" );
		Fails( Quad + "f 1 2 9\n", "Line 7" );
		Fails( Quad + "f 1 2 x\n", "Line 7" );
		Fails( "\0\0\0\0", "isn't an OBJ" );
	}

	[TestMethod]
	public void PolygonsAreSplit()
	{
		// An arrow head, whose notch at 3 only one of the two diagonals stays clear of
		Vector3[] arrow = [new( 0, 0, 0 ), new( 10, 10, 0 ), new( 0, 3, 0 ), new( -10, 10, 0 )];
		var triangles = new List<int>();
		Assert.IsTrue( Triangulation.Add( arrow, triangles ) );
		Assert.AreEqual( 6, triangles.Count );
		for ( var i = 0; i < 6; i += 3 ) Assert.IsTrue( triangles[i..(i + 3)].Contains( 0 ) && triangles[i..(i + 3)].Contains( 2 ) );

		// Points in a line at the start of an edge don't stop it
		Vector3[] line = [new( 0, 0, 0 ), new( 5, 0, 0 ), new( 10, 0, 0 ), new( 10, 10, 0 ), new( 0, 10, 0 )];
		triangles.Clear();
		Assert.IsTrue( Triangulation.Add( line, triangles ) );
		var area = 0f;
		for ( var i = 0; i < triangles.Count; i += 3 ) area += Vector3.Cross( line[triangles[i + 1]] - line[triangles[i]], line[triangles[i + 2]] - line[triangles[i]] ).z / 2;
		Assert.AreEqual( (9, 100f), (triangles.Count, area) );

		Assert.IsFalse( Triangulation.Add( [new( 0, 0, 0 ), new( 1, 0, 0 ), new( 2, 0, 0 ), new( 3, 0, 0 )], triangles ) );
		Assert.AreEqual( 9, triangles.Count );
	}

	static byte[] Vox( params (string Name, byte[] Data)[] chunks )
	{
		var data = new List<byte>( Encoding.ASCII.GetBytes( "VOX " ) );
		void Int( int value )
		{
			var bytes = new byte[4];
			BinaryPrimitives.WriteInt32LittleEndian( bytes, value );
			data.AddRange( bytes );
		}
		Int( 150 );
		data.AddRange( "MAIN"u8 );
		Int( 0 );
		Int( chunks.Sum( x => x.Data.Length + 12 ) );
		foreach ( var (name, content) in chunks )
		{
			data.AddRange( Encoding.ASCII.GetBytes( name ) );
			Int( content.Length );
			Int( 0 );
			data.AddRange( content );
		}
		return [.. data];
	}

	[TestMethod]
	public void VoxelsAreCubes()
	{
		var scene = SourceFile.Read( "thing.vox", Vox( ("SIZE", [2, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0]), ("XYZI", [2, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 216]) ) );
		var mesh = scene.Meshes.Single();
		// Neither has the side they share
		Assert.AreEqual( 10, mesh.FaceSizes.Length );
		Assert.AreEqual( new Vector3( 8, 4, 4 ), mesh.Positions.Aggregate( ( a, b ) => Vector3.Max( a, b ) ) );
		var colors = mesh.FindStream( "color" );
		CollectionAssert.AreEqual( new[] { 1f, 1f, 1f, 1f }, colors.Values[..4] );
		CollectionAssert.AreEqual( new[] { 238 / 255f, 0f, 0f, 1f }, colors.Values[^4..] );

		// Every face faces the way its normal does
		var normals = mesh.FindStream( "normal" ).Values;
		for ( var i = 0; i < mesh.Corners.Length; i += 4 )
		{
			var (a, b, c) = (mesh.Corners[i], mesh.Corners[i + 1], mesh.Corners[i + 2]);
			var facing = Vector3.Cross( mesh.Positions[b] - mesh.Positions[a], mesh.Positions[c] - mesh.Positions[a] ).Normal;
			AreClose( At( normals, a ), facing );
		}

		StringAssert.Contains( Assert.ThrowsException<CompileException>( () => SourceFile.Read( "thing.vox", Vox( ("XYZI", [200, 0, 0, 0, 1]) ) ) ).Message, "fewer voxels" );
	}
}
