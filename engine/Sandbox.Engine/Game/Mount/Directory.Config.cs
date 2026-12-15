using Sandbox.Engine;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sandbox.Mounting;

//
// Per-mount settings, stored by ident in config/mounts.json:
//
// {
//   "rust": { "Enabled": true },
//   "hl2": { "Enabled": true, "Path": "/srv/games/hl2" }
// }
//
public static partial class Directory
{
	static readonly ProfileScope startConfiguredMount = new( "Mounting.Directory.SetMountState" );

	static readonly JsonSerializerOptions ConfigJsonOptions = new( JsonSerializerOptions.Default )
	{
		WriteIndented = true,
		DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
	};

	const string ConfigFileName = "mounts.json";

	/// <summary>
	/// Read mounts.json into the host's settings, writing it out if it's missing or in the old format.
	/// Called before any mount initializes, they read their settings then.
	/// </summary>
	static void LoadConfig()
	{
		// No config filesystem (content worker), nothing to load
		if ( EngineFileSystem.Config is null )
			return;

		var settings = _system.Settings;

		// Write it out so server hosts have a file to fill in
		if ( !EngineFileSystem.Config.FileExists( ConfigFileName ) )
		{
			WriteConfig();
			return;
		}

		JsonNode root;
		try
		{
			root = JsonNode.Parse( EngineFileSystem.Config.ReadAllText( ConfigFileName ) );
		}
		catch ( System.Exception e )
		{
			Log.Warning( e, $"Couldn't parse {ConfigFileName}" );
			return;
		}

		if ( root is JsonArray array )
		{
			// Old format, just a list of idents. Convert to the new format.

			foreach ( string ident in array )
			{
				if ( string.IsNullOrWhiteSpace( ident ) ) continue;
				settings[ident] = new MountSettings { Enabled = true };
			}

			WriteConfig();
			return;
		}

		if ( root is not JsonObject obj )
		{
			Log.Warning( $"{ConfigFileName} should be an object of mount settings by ident" );
			return;
		}

		foreach ( var (ident, node) in obj )
		{
			try
			{
				var entry = node?.Deserialize<MountSettings>();
				if ( entry is not null )
					settings[ident] = entry;
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Invalid entry for mount '{ident}' in {ConfigFileName}" );
			}
		}
	}

	/// <summary>
	/// Mount installed games at startup unless the user has disabled them.
	/// </summary>
	internal static async Task MountFromConfig()
	{
		if ( _system is null ) return;

		var mounts = _system.All.Where( x => x.IsInstalled && x.Config.Enabled != false ).ToArray();

		for ( int i = 0; i < mounts.Length; i++ )
		{
			var mount = mounts[i];
			try
			{
				GameWindow.Current?.UpdateStartupStatus( $"Mounting {mount.Title} ({i + 1}/{mounts.Length})" );
				Task pending;
				using ( startConfiguredMount.Start( mount.GetType().Assembly.GetName().Name ) )
					pending = SetMountState( mount.Ident, true );

				await pending;

				// Enabling a mount only transitions it to first-use; it does not index its resources.
				// Prepare it during game startup so lobby, scene, and mount-prefab loading never race
				// with mount registration or filesystem preparation.
				await mount.PrepareAsync();
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Couldn't mount '{mount.Ident}' at startup" );
			}
		}
	}

	static void WriteConfig()
	{
		if ( EngineFileSystem.Config is null ) return;

		// Every registered mount has an entry, only write the ones with something set.
		// Default values aren't serialized, so an entry with nothing set comes out empty.
		var root = new JsonObject();
		foreach ( var (ident, settings) in _system.Settings )
		{
			if ( JsonSerializer.SerializeToNode( settings, ConfigJsonOptions ) is JsonObject { Count: > 0 } node )
				root[ident] = node;
		}

		EngineFileSystem.Config.WriteAllText( ConfigFileName, root.ToJsonString( ConfigJsonOptions ) );
	}
}
