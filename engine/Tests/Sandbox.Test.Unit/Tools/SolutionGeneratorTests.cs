using Sandbox.SolutionGenerator;
using System;
using System.IO;
using System.Text.Json;

namespace Tools;

/// <summary>
/// Generated launch settings point IDEs at the editor executable.
/// </summary>
[TestClass]
public class SolutionGeneratorTests
{
	/// <summary>
	/// IDEs resolve a relative executablePath from workingDirectory, which is the project folder.
	/// </summary>
	[TestMethod]
	public void LaunchSettingsExePathIsRelativeToProject()
	{
		var root = Path.Combine( Path.GetTempPath(), $"slngen_{Guid.NewGuid():N}" );
		var game = Path.Combine( root, "game" );
		var code = Path.Combine( root, "project", "Code" );
		Directory.CreateDirectory( game );
		Directory.CreateDirectory( code );

		try
		{
			var generator = new Generator();
			generator.AddProject( "game", "local.test", "Test", code, new Compiler.Configuration() );
			generator.Run( "sbox.exe", "bin/managed", "test.slnx", game, Path.Combine( root, "project" ) );

			using var json = JsonDocument.Parse( File.ReadAllText( Path.Combine( code, "Properties", "launchSettings.json" ) ) );
			var profile = json.RootElement.GetProperty( "profiles" ).GetProperty( "Editor" );
			var exe = Path.GetFullPath( Path.Combine( code, profile.GetProperty( "executablePath" ).GetString() ) );

			Assert.AreEqual( Path.Combine( game, OperatingSystem.IsWindows() ? "sbox-dev.exe" : "sbox-dev" ), exe );
			Assert.AreEqual( "$(MSBuildProjectDirectory)", profile.GetProperty( "workingDirectory" ).GetString() );
		}
		finally
		{
			Directory.Delete( root, true );
		}
	}
}
