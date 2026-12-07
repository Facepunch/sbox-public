namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// The native JSON serializer constructs a published script type and enforces its required property.
	/// </summary>
	[TestMethod]
	public void RequiredScriptJsonPropertiesAreEnforced()
	{
		var loaded = Game.Scripting.LoadFile( "save-entry.csx", """
			using System.Text.Json.Serialization;
			public class RequiredSaveEntry
			{
				[JsonRequired] public string Name { get; set; }
			}
			""" );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );

		var script = Game.Scripting.CreateScript( "return System.Text.Json.JsonSerializer.Deserialize<RequiredSaveEntry>(json).Name;" );
		Assert.AreEqual( "red", script.With( "json", "{\"Name\":\"red\"}" ).RunAndReturn<string>(), script.LastError?.Message );
		Assert.IsFalse( script.With( "json", "{}" ).Run() );
		StringAssert.Contains( script.LastError.Message, "Name" );
	}

	/// <summary>
	/// The serializer honors the marked constructor on a published type with two public constructors.
	/// </summary>
	[TestMethod]
	public void JsonConstructorSelectsPublishedScriptConstructor()
	{
		var loaded = Game.Scripting.LoadFile( "json-ctor.csx", """
			using System.Text.Json.Serialization;
			public class ConstructorSaveEntry
			{
				public int Score { get; set; }
				public ConstructorSaveEntry()
				{
					Score = -1;
				}
				[JsonConstructor]
				public ConstructorSaveEntry(int score)
				{
					Score = score + 1;
				}
			}
			""" );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );

		var script = Game.Scripting.CreateScript( "return System.Text.Json.JsonSerializer.Deserialize<ConstructorSaveEntry>(json).Score;" );
		Assert.AreEqual( 43, script.With( "json", "{\"Score\":42}" ).RunAndReturn<int>(), script.LastError?.Message );
	}
}
