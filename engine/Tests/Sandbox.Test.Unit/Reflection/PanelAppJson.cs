using System.Collections.Generic;
using System.Text.Json;

namespace ReflectionTests;

[TestClass]
public class PanelAppJsonTest
{
	[TestMethod]
	public void SharedOptionsRetainGeneratedContracts()
	{
		Assert.IsTrue( PanelAppJsonContext.WithFallback.TypeInfoResolverChain.Contains( PanelAppJsonContext.Default ) );
	}

	[TestMethod]
	public void ProjectMetadataAndCookieFieldsSurviveGeneratedSerialization()
	{
		const string json = """{"Title":"Example","Type":"game","Org":"local","Ident":"example","Schema":1,"Metadata":{"ControlModes":{"VR":true},"PrimaryAsset":"scenes/start.scene"}}""";
		var config = JsonSerializer.Deserialize( json, PanelAppJsonContext.Default.ProjectConfig );
		Assert.AreEqual( "Example", config.Title );
		Assert.AreEqual( "scenes/start.scene", ((JsonElement)config.Metadata["PrimaryAsset"]).GetString() );
		var modes = ((JsonElement)config.Metadata["ControlModes"]).Deserialize( PanelAppJsonContext.Default.ControlModeSettings );
		Assert.IsTrue( modes.VR );
		var copy = JsonSerializer.Deserialize( JsonSerializer.Serialize( config, PanelAppJsonContext.Default.ProjectConfig ), PanelAppJsonContext.Default.ProjectConfig );
		Assert.AreEqual( config.Title, copy.Title );
		Assert.AreEqual( 2, copy.Metadata.Count );

		var cookies = new Dictionary<string, CookieItem> { ["test"] = new() { Value = "true", Timeout = 123, DeleteAt = 456 } };
		var saved = JsonSerializer.Serialize( cookies, PanelAppJsonContext.Default.DictionaryStringCookieItem );
		var loaded = JsonSerializer.Deserialize( saved, PanelAppJsonContext.Default.DictionaryStringCookieItem );
		Assert.AreEqual( "true", loaded["test"].Value );
		Assert.AreEqual( 123L, loaded["test"].Timeout );
		Assert.AreEqual( 456L, loaded["test"].DeleteAt );
	}
}
