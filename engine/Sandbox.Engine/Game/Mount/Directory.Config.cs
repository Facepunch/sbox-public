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
	/// Set once <see cref="MountFromConfig"/> has run: mounts registered after it are mounted from the config as they arrive.
	/// </summary>
	static bool _mountFromConfig;

	/// <summary>
	/// Mount installed games at startup unless the user has disabled them. Doesn't wait for the shipped mount assemblies
	/// still loading in the background (<see cref="WaitForSourcesAsync"/>): each of their mounts is mounted as it registers.
	/// </summary>
	internal static async Task MountFromConfig()
	{
		if ( _system is null ) return;

		_mountFromConfig = true;

		var mounts = _system.All.Where( ShouldMountFromConfig ).ToArray();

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

	static bool ShouldMountFromConfig( BaseGameMount mount ) => mount.IsInstalled && mount.Config.Enabled != false;

	/// <summary>
	/// Mount what <see cref="MountFromConfig"/> would have, for mounts registered after it ran.
	/// </summary>
	static void MountLateFromConfig( IEnumerable<BaseGameMount> mounts )
	{
		if ( !_mountFromConfig ) return;

		foreach ( var mount in mounts.Where( ShouldMountFromConfig ) )
		{
			_ = MountLate( mount );
		}

		static async Task MountLate( BaseGameMount mount )
		{
			try
			{
				Task pending;
				using ( startConfiguredMount.Start( mount.GetType().Assembly.GetName().Name ) )
					pending = SetMountState( mount.Ident, true );

				await pending;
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
		foreach ( var (ident, settings) in _system.GetSettingsSnapshot() )
		{
			if ( JsonSerializer.SerializeToNode( settings, ConfigJsonOptions ) is JsonObject { Count: > 0 } node )
				root[ident] = node;
		}

		EngineFileSystem.Config.WriteAllText( ConfigFileName, root.ToJsonString( ConfigJsonOptions ) );
	}
}
