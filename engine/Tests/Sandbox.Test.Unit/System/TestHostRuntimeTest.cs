using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SystemTests;

[TestClass]
public class TestHostRuntimeTest
{
	/// <summary>
	/// The tests run on the runtime the game ships in game/bin/dotnet, not on whichever one ran dotnet test: code that
	/// only that runtime runs correctly would otherwise pass here and fail in the game.
	/// </summary>
	[TestMethod]
	public void RunsOnTheGameRuntime()
	{
		var root = new DirectoryInfo( AppContext.BaseDirectory );
		while ( root is not null && !Directory.Exists( Path.Combine( root.FullName, "game", "bin" ) ) )
			root = root.Parent;
		Assert.IsNotNull( root, "Run the tests from a repository checkout." );

		var expected = Path.Combine( root.FullName, "game", "bin", "dotnet" ) + Path.DirectorySeparatorChar;
		var actual = Path.GetFullPath( RuntimeEnvironment.GetRuntimeDirectory() );
		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

		Assert.IsTrue( actual.StartsWith( expected, comparison ),
			$"The test host runs on the .NET in {actual}, not on the one in {expected}. Run the tests with SboxBuild test, " +
			"which restores the runtime there and starts the test hosts with its dotnet (RunConfiguration.DotNetHostPath)." );
	}
}
