using System.Collections.Generic;

namespace EngineTests;

[TestClass]
public class QualityProfileConVarTests
{
	// A profile skips a convar nothing registers, so its setting would quietly do nothing
	[TestMethod]
	public void EveryProfileConVarIsRegistered()
	{
		var profiles = EngineFileSystem.CoreContent.ReadJson<Dictionary<string, Dictionary<string, Dictionary<string, string>>>>( "cfg/quality_profiles.json" );
		var missing = profiles.Values.SelectMany( x => x.Values ).SelectMany( x => x.Keys ).Distinct().Where( x => ConVarSystem.Find( x ) is null );

		Assert.AreEqual( "", string.Join( ", ", missing ) );
	}
}
