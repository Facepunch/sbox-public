using Sandbox.DataModel;
using System.Text.Json;

namespace Sandbox;

/// <summary>
/// The settings a game offers when setting up a new game, in its ProjectSettings/GameSettings.config. Edited under
/// Project Settings → Game Settings. Each one sets a convar when the game starts. A protected convar also needs
/// <see cref="ConVarFlags.GameSetting"/>.
/// </summary>
[Expose]
public class GameSettingsConfig : ConfigData
{
	/// <summary>
	/// The file's name in the ProjectSettings folder.
	/// </summary>
	public const string FileName = "GameSettings.config";

	/// <summary>
	/// The settings, in the order they're shown.
	/// </summary>
	public List<GameSetting> Settings { get; set; } = new();

	/// <summary>
	/// The settings in a project's ProjectSettings folder. Null if it hasn't got the file, or it can't be read.
	/// </summary>
	internal static List<GameSetting> Read( BaseFileSystem projectSettings )
	{
		var path = BaseFileSystem.NormalizeFilename( FileName );
		return Parse( projectSettings?.ReadAllText( path ), path );
	}

	/// <summary>
	/// The settings in an installed workshop item's <paramref name="folder"/>. Null if it hasn't got the file, or it
	/// can't be read.
	/// </summary>
	internal static List<GameSetting> ReadInstalled( string folder )
	{
		// Published file names are lowercase
		var path = System.IO.Path.Combine( folder, "projectsettings", "gamesettings.config" );
		return System.IO.File.Exists( path ) ? Parse( System.IO.File.ReadAllText( path ), path ) : null;
	}

	/// <summary>
	/// The settings in a config file's text, skipping any without a convar name and any repeats.
	/// </summary>
	static List<GameSetting> Parse( string json, string path )
	{
		if ( string.IsNullOrEmpty( json ) ) return null;

		try
		{
			var config = new GameSettingsConfig();
			config.Deserialize( json );

			return config.Settings
				.Where( x => !string.IsNullOrWhiteSpace( x?.Name ) )
				.DistinctBy( x => x.Name, StringComparer.OrdinalIgnoreCase )
				.ToList();
		}
		catch ( JsonException e )
		{
			Log.Warning( $"{path} isn't valid json ({e.Message})" );
			return null;
		}
	}
}
