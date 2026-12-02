using Sandbox.ShaderCompiler;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// A module's key for a set of values (<see cref="PassModule.KeyOf"/>): the same for the same names and values in any order,
/// made once, and the string it always was. Compiles nothing; no device.
/// </summary>
[TestClass]
public class PassModuleKeyTests
{
	static PassModule Module()
	{
		var folder = Path.Combine( Path.GetTempPath(), "borealis-module-key" );
		Directory.CreateDirectory( folder );
		return PassModule.FromText( Path.Combine( folder, "key.shader" ), "[shader(\"pixel\")] float4 MainPs() : SV_Target { return 0; }\n", [folder] );
	}

	[TestMethod]
	public void SameValuesInAnyOrderShareOneKey()
	{
		var module = Module();
		var a = module.KeyOf( new Dictionary<string, int> { ["S_B"] = 2, ["S_A"] = 1, ["PROGRAM"] = 2 } );
		var b = module.KeyOf( new Dictionary<string, int>( StringComparer.Ordinal ) { ["PROGRAM"] = 2, ["S_A"] = 1, ["S_B"] = 2 } );
		Assert.AreEqual( "PROGRAM=2;S_A=1;S_B=2", a );
		Assert.AreSame( a, b, "made once" );
	}

	[TestMethod]
	public void OtherValuesOrNamesMakeOtherKeys()
	{
		var module = Module();
		var a = module.KeyOf( new Dictionary<string, int> { ["S_A"] = 1 } );
		Assert.AreEqual( "S_A=0", module.KeyOf( new Dictionary<string, int> { ["S_A"] = 0 } ) );
		Assert.AreEqual( "s_a=1", module.KeyOf( new Dictionary<string, int> { ["s_a"] = 1 } ) );
		Assert.AreEqual( "S_A=1;S_B=0", module.KeyOf( new Dictionary<string, int> { ["S_A"] = 1, ["S_B"] = 0 } ) );
		Assert.AreEqual( "S_A=1", module.KeyOf( new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase ) { ["S_A"] = 1 } ) );
		Assert.AreSame( a, module.KeyOf( new Dictionary<string, int> { ["S_A"] = 1 } ) );
	}
}
