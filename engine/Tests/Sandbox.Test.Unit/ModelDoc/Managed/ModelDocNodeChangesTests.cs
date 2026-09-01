using Editor.ModelDoc;
using Sandbox;

namespace ModelDocManagedTests;

[TestClass]
public class ModelDocNodeChangesTests
{
	private static Kv3ObjectValue Node( params (string Name, Kv3Value Value)[] members )
	{
		var value = new Kv3ObjectValue();
		value.Members.Add( new Kv3Member( "_class", new Kv3StringValue( "LODGroup" ) ) );
		foreach ( var (name, member) in members )
			value.Members.Add( new Kv3Member( name, member ) );
		return value;
	}

	private static Kv3ArrayValue Meshes( params string[] names )
	{
		var array = new Kv3ArrayValue();
		foreach ( var name in names )
			array.Values.Add( new Kv3StringValue( name ) );
		return array;
	}

	[TestMethod]
	public void PlainValueEditsKeepThePanel()
	{
		var before = Node( ("switch_threshold", new Kv3DoubleValue( 1 )), ("meshes", Meshes( "a" )) );
		var after = Node( ("switch_threshold", new Kv3DoubleValue( 2 )), ("meshes", Meshes( "a" )), ("note", new Kv3StringValue( "added" )) );

		Assert.IsTrue( ModelDocNodeChanges.OnlyPlainValuesChanged( before, after, ["meshes"] ) );
	}

	[TestMethod]
	public void ListAndCustomEditorChangesRebuild()
	{
		var before = Node( ("meshes", Meshes( "a" )), ("import_filter", new Kv3StringValue( "x" )) );

		Assert.IsFalse( ModelDocNodeChanges.OnlyPlainValuesChanged( before, Node( ("meshes", Meshes( "a", "b" )), ("import_filter", new Kv3StringValue( "x" )) ), [] ) );
		Assert.IsFalse( ModelDocNodeChanges.OnlyPlainValuesChanged( before, Node( ("meshes", Meshes( "a" )), ("import_filter", new Kv3StringValue( "y" )) ), ["import_filter"] ) );
	}

	[TestMethod]
	public void RenamingAndChildrenDoNotRebuild()
	{
		var before = Node( ("name", new Kv3StringValue( "a" )), ("children", new Kv3ArrayValue()) );
		var after = Node( ("name", new Kv3StringValue( "b" )), ("children", Meshes( "child" )) );

		Assert.IsTrue( ModelDocNodeChanges.OnlyPlainValuesChanged( before, after, [] ) );
	}
}
