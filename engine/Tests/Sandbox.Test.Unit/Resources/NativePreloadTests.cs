using System.Text.Json.Nodes;

namespace ResourceTests;

/// <summary>
/// Which models and materials a snapshot's JSON names, to load ahead of deserializing it.
/// </summary>
[TestClass]
public class NativePreloadTests
{
	[TestMethod]
	public void FindsModelsAndMaterialsByPathOrReference()
	{
		var scene = JsonNode.Parse( """
			{
				"GameObjects": [
					{ "Components": [
						{ "__type": "Sandbox.ModelRenderer", "Model": "models/a.vmdl", "MaterialOverride": "materials/m.vmat" },
						{ "__type": "Sandbox.ModelCollider", "Model": { "Id": "8b0f7c64-5d1c-4c38-9a62-0e8d2f6c2a11", "Path": "models/b.vmdl" } }
					] },
					{ "Children": [ { "Components": [ { "WorldModel": "models/c.vmdl_c" } ] } ] }
				]
			}
			""" );

		var objects = new[] { JsonNode.Parse( """{ "Components": [ { "ViewModel": "MODELS/A.VMDL" } ] }""" ) };

		var paths = Sandbox.NativePreload.Paths( scene, objects );

		// Paths compare as the file system does, without case
		Assert.IsTrue( paths.SetEquals( ["models/a.vmdl", "materials/m.vmat", "models/b.vmdl", "models/c.vmdl"] ), string.Join( ", ", paths ) );
	}

	[TestMethod]
	public void LeavesOtherFilesAndNamesAlone()
	{
		var scene = JsonNode.Parse( """
			{
				"Prefab": { "Path": "prefabs/door.prefab" },
				"Sound": "sounds/hit.vsnd",
				"Name": "models/not_a_reference.vmdl",
				"Model": 3,
				"Material": null
			}
			""" );

		Assert.AreEqual( 0, Sandbox.NativePreload.Paths( scene ).Count );
	}
}
