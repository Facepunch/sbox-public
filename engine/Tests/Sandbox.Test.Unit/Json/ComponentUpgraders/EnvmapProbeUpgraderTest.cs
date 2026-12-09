using System.Text.Json.Nodes;

namespace JsonTests.ComponentUpgraders;

/// <summary>
/// <see cref="Sandbox.EnvmapProbe"/> v2: a probe saved before its Projection was drawn as it says was box-projected whatever
/// it said, so every saved probe becomes Box (whatever the spelling the loader accepts: any case, a number, a number in a
/// string, or left out) and looks as it did.
/// </summary>
[TestClass]
public class EnvmapProbeUpgraderTest
{
	static string Upgrade( string json )
	{
		var obj = JsonNode.Parse( json ).AsObject();
		Sandbox.EnvmapProbe.Upgrader_v2( obj );
		return obj["Projection"]?.ToString();
	}

	[TestMethod]
	public void SavedSphereProbesBecomeBox()
	{
		Assert.AreEqual( "Box", Upgrade( """{ "Projection": "Sphere" }""" ) );
		Assert.AreEqual( "Box", Upgrade( """{ "Projection": 0 }""" ) );
		Assert.AreEqual( "Box", Upgrade( """{ "Priority": 1 }""" ), "left out, it was the default Sphere" );
		Assert.AreEqual( "Box", Upgrade( """{ "Projection": "sphere" }""" ) );
		Assert.AreEqual( "Box", Upgrade( """{ "Projection": "0" }""" ) );
		Assert.AreEqual( "Box", Upgrade( """{ "Projection": "Box" }""" ) );
	}
}
