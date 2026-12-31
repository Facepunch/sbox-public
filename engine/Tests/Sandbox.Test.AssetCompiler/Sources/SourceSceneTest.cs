using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

[TestClass]
public class SourceSceneTest
{
	static string Choose( bool excludeByDefault, string[] exceptions, params string[] names )
	{
		var scene = new SourceScene();
		foreach ( var name in names ) scene.Meshes.Add( new() { Name = name } );
		return string.Join( " ", new ImportFilter( excludeByDefault, exceptions ).Choose( scene ).Select( x => scene.Meshes.IndexOf( x ) ) );
	}

	[TestMethod]
	public void FiltersFindMeshesByEitherName()
	{
		Assert.AreEqual( "0 2", Choose( false, ["B"], "a", "b", "c" ) );
		Assert.AreEqual( "1", Choose( true, ["B"], "a", "b", "c" ) );
		Assert.AreEqual( "", Choose( true, [], "a" ) );
		Assert.AreEqual( "0", Choose( true, ["my_mesh_1"], "my mesh.1", "other" ), "As ModelDoc shows it" );
		Assert.AreEqual( "1", Choose( true, ["a_b1"], "a b", "a_b" ), "The second that would be the same is numbered" );
		Assert.AreEqual( "0 1", Choose( true, ["a"], "a", "a" ), "The file can have two of a name" );
	}

	[TestMethod]
	public void WeightsAddUp()
	{
		var skin = new SkinBuilder();
		skin.Add( 7, 0.5f );
		skin.Add( 3, 1 );
		skin.Add( 7, 0.5f );
		skin.Add( 5, 2 );
		skin.EndVertex();
		skin.EndVertex();
		skin.Add( 3, 0 );
		skin.EndVertex();

		var made = skin.ToSkin();
		CollectionAssert.AreEqual( new[] { 7, 3, 5 }, made.Joints );
		CollectionAssert.AreEqual( new[] { 0, 3, 3, 4 }, made.Starts );
		CollectionAssert.AreEqual( new[] { (0, 0.25f), (1, 0.25f), (2, 0.5f), (1, 0) }, made.Influences, "Lightest first, and a joint only once" );
		Assert.IsNull( new SkinBuilder().ToSkin() );
	}
}
