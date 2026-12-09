using Sandbox.DataModel;
using System;
using System.IO;

namespace ProjectTests;

[TestClass]
public class GameSettingsTests
{
	const string Config = """
		{
		  "Settings": [
		    { "Name": "test.zeta", "Title": "Zeta", "Group": "Gameplay", "Type": "Toggle", "Default": "1" },
		    { "Name": "test.alpha", "Title": "Alpha", "Group": "Gameplay", "Type": "Number", "Default": "5", "Min": 0, "Max": 10, "Step": 1 },
		    { "Name": "test.mode", "Title": "Mode", "Group": "Other", "Type": "Choice", "Default": "B", "Options": [ { "Value": "A" }, { "Value": "B", "Title": "Bee" } ] }
		  ],
		  "__type": "GameSettingsConfig",
		  "__version": 1
		}
		""";

	/// <summary>
	/// A project's GameSettings.config is read as written - order, ranges and choices kept.
	/// </summary>
	[TestMethod]
	public void ProjectFileIsReadInOrder()
	{
		var fs = new MemoryFileSystem();

		try
		{
			// ProjectSettings.Load lowercases the filename, and MemoryFileSystem is case-sensitive
			fs.WriteAllText( "gamesettings.config", Config );

			var settings = GameSettingsConfig.Read( fs );

			Assert.IsNotNull( settings );
			CollectionAssert.AreEqual( new[] { "test.zeta", "test.alpha", "test.mode" }, settings.Select( x => x.Name ).ToArray() );
			Assert.AreEqual( GameSetting.Kind.Toggle, settings[0].Type );
			Assert.AreEqual( GameSetting.Kind.Number, settings[1].Type );
			Assert.AreEqual( 10f, settings[1].Max );
			Assert.AreEqual( GameSetting.Kind.Choice, settings[2].Type );
			Assert.AreEqual( "B", settings[2].Default );
			Assert.AreEqual( "Bee", settings[2].Options[1].Title );
		}
		finally
		{
			fs.Dispose();
		}
	}

	/// <summary>
	/// No file, no settings.
	/// </summary>
	[TestMethod]
	public void MissingFileIsNull()
	{
		var fs = new MemoryFileSystem();

		Assert.IsNull( GameSettingsConfig.Read( fs ) );
		fs.Dispose();
		Assert.IsNull( GameSettingsConfig.Read( null ) );
	}

	/// <summary>
	/// Settings without a convar name, and repeats of one, are skipped.
	/// </summary>
	[TestMethod]
	public void BlankAndRepeatedNamesAreSkipped()
	{
		var fs = new MemoryFileSystem();

		try
		{
			fs.WriteAllText( "gamesettings.config", """
				{ "Settings": [ { "Name": "test.a" }, { "Title": "No Name" }, { "Name": " " }, { "Name": "TEST.A" }, { "Name": "test.b" } ] }
				""" );

			var settings = GameSettingsConfig.Read( fs );

			CollectionAssert.AreEqual( new[] { "test.a", "test.b" }, settings.Select( x => x.Name ).ToArray() );
		}
		finally
		{
			fs.Dispose();
		}
	}

	/// <summary>
	/// A file that isn't valid json has no settings, rather than throwing.
	/// </summary>
	[TestMethod]
	public void BrokenFileIsNull()
	{
		var fs = new MemoryFileSystem();

		try
		{
			fs.WriteAllText( "gamesettings.config", """{ "Settings": [ { "Name": "test.a", "Default": 5 } ] }""" );
			Assert.IsNull( GameSettingsConfig.Read( fs ) );

			fs.WriteAllText( "gamesettings.config", "{ not json" );
			Assert.IsNull( GameSettingsConfig.Read( fs ) );
		}
		finally
		{
			fs.Dispose();
		}
	}

	/// <summary>
	/// An installed workshop item's file is read from its lowercased path, and a folder without one has none.
	/// </summary>
	[TestMethod]
	public void InstalledWorkshopItemIsRead()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"gamesettings-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "projectsettings" ) );

		try
		{
			// Published file names are lowercase
			File.WriteAllText( Path.Combine( folder, "projectsettings", "gamesettings.config" ), Config );

			var settings = GameSettingsConfig.ReadInstalled( folder );

			CollectionAssert.AreEqual( new[] { "test.zeta", "test.alpha", "test.mode" }, settings.Select( x => x.Name ).ToArray() );
			Assert.IsNull( GameSettingsConfig.ReadInstalled( Path.Combine( folder, "projectsettings" ) ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Sandbox's own file reads with nothing skipped, and each setting has what its type needs.
	/// </summary>
	[TestMethod]
	public void SandboxFileIsValid()
	{
		var path = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "addons", "sandbox", "ProjectSettings", GameSettingsConfig.FileName );
		var fs = new MemoryFileSystem();

		try
		{
			var text = File.ReadAllText( path );
			fs.WriteAllText( "gamesettings.config", text );

			var all = new GameSettingsConfig();
			all.Deserialize( text );
			var settings = GameSettingsConfig.Read( fs );

			Assert.IsTrue( settings.Count > 0 );
			Assert.AreEqual( all.Settings.Count, settings.Count );

			foreach ( var setting in settings )
			{
				Assert.IsFalse( string.IsNullOrWhiteSpace( setting.Title ), setting.Name );

				if ( setting.Type == GameSetting.Kind.Number ) Assert.IsTrue( setting.Max > setting.Min, setting.Name );
				if ( setting.Type == GameSetting.Kind.Choice ) Assert.IsTrue( setting.Options.Any( x => x.Value == setting.Default ), setting.Name );
			}
		}
		finally
		{
			fs.Dispose();
		}
	}
}
