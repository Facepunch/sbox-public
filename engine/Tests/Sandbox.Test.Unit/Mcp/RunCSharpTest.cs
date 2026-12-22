using System;
using System.Threading;

namespace McpTests;

/// <summary>
/// run_csharp compiles a method body with the usual namespaces imported.
/// </summary>
[TestClass]
public class RunCSharpTest
{
	[TestMethod]
	public void GenericCollectionsAreImported()
	{
		var assemblies = AppDomain.CurrentDomain.GetAssemblies()
			.Where( x => !x.IsDynamic )
			.DistinctBy( x => x.GetName().Name )
			.ToArray();

		var bytes = Editor.Mcp.ScriptTools.Compile( "var list = new List<int> { 1 }; return list.Count;", assemblies, CancellationToken.None );

		Assert.IsTrue( bytes.Length > 0 );
	}
}
