using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Editor.MapEditor;

namespace EditorTests;

[TestClass]
public class MapSceneImporterTests
{
	[TestMethod]
	public void CopiedMapNodesGetTheirOwnObjects()
	{
		const string node = """{"__guid":"1c479629-a2c0-416d-9ad0-ab32007a50eb","Components":[{"__type":"Sandbox.ModelRenderer","__guid":"951dfe48-fd61-42a7-a788-37c4e05f69b3"}]}""";
		var objects = new Dictionary<Guid, JsonObject>();

		var first = MapSceneImporter.AddNodeObject( objects, JsonNode.Parse( node ).AsObject() );
		var copy = MapSceneImporter.AddNodeObject( objects, JsonNode.Parse( node ).AsObject() );
		var unnamed = MapSceneImporter.AddNodeObject( objects, [] );

		Assert.AreEqual( Guid.Parse( "1c479629-a2c0-416d-9ad0-ab32007a50eb" ), first );
		Assert.AreNotEqual( first, copy );
		Assert.AreNotEqual( Guid.Empty, unnamed );
		Assert.AreEqual( 3, objects.Count );
		Assert.AreEqual( copy, (Guid)objects[copy]["__guid"] );
		Assert.AreNotEqual( (Guid)objects[first]["Components"][0]["__guid"], (Guid)objects[copy]["Components"][0]["__guid"] );
	}
}
