using Breen;
using System.Threading;

namespace Sandbox;

public class SceneLoadOptions
{
	/// <summary>
	/// Internal property to mark this scene as being a system scene. It should only be set in
	/// <see cref="Scene.AddSystemScene"/>.
	/// </summary>
	internal bool IsSystemScene { get; set; }

	/// <summary>
	/// Display the loading screen while loading the scene.
	/// </summary>
	public bool ShowLoadingScreen { get; set; } = true;

	/// <summary>
	/// Load the scene additively, without unloading the current scene.
	/// </summary>
	public bool IsAdditive { get; set; } = false;

	/// <summary>
	/// If true, on load we'll even delete objects that are marked as DontDelete
	/// </summary>
	public bool DeleteEverything { get; set; } = false;

	/// <summary>
	/// The offset to apply to the scene when loading. Unused.
	/// </summary>
	[Obsolete]
	public Transform Offset { get; set; } = Transform.Zero;

	/// <summary>
	/// Get the scene for this load. Does not work with Workshop IDs or vpks, and may trigger a synchronous load.
	/// </summary>
	[Obsolete( "Use Target or keep hold of the SceneFile yourself" )]
	public SceneFile GetSceneFile() => _scene ?? SceneFile.Load( _target );

	/// <summary>
	/// The scene requested in this load: a path, or a Workshop item as <c>workshop://{id}</c>.
	/// </summary>
	public string Target => _target ?? _scene?.ResourcePath;

	SceneFile _scene;
	string _target;
	MapReference _map;

	/// <summary>
	/// Set the scene from a <see cref="SceneFile"/>.
	/// </summary>
	/// <returns>Is the scene valid and was set successfully.</returns>
	public bool SetScene( SceneFile sceneFile )
	{
		if ( !sceneFile.IsValid() )
			return false;

		_scene = sceneFile;
		_target = null;
		_map = null;
		return true;
	}

	/// <summary>
	/// Set the scene from a map that's already resolved, like the one a game launched on - including a map project
	/// that isn't published, which has no path or Workshop ID to set.
	/// </summary>
	internal void SetMap( MapReference map )
	{
		_map = map;
		_target = map.Text;
		_scene = null;
	}

	/// <summary>
	/// Set the scene from a Workshop item.
	/// </summary>
	/// <returns>Is it a valid Workshop ID.</returns>
	public bool SetScene( ulong workshopId ) => workshopId != 0 && SetScene( Storage.GetWorkshopUri( workshopId ) );

	/// <summary>
	/// Set the scene from a path, or a Workshop item as <c>workshop://{id}</c>.
	/// </summary>
	/// <returns>Does the target look valid.</returns>
	public bool SetScene( string target )
	{
		if ( string.IsNullOrWhiteSpace( target ) )
		{
			Log.Warning( "SceneLoadOptions: no scene given" );
			return false;
		}

		_scene = null;
		_map = null;

		// workshop://
		if ( Storage.TryParseWorkshopUri( target, out _ ) )
		{
			_target = target;
			return true;
		}

		target = target.NormalizeFilename( false );

		if ( target.EndsWith( ".vmap", StringComparison.OrdinalIgnoreCase ) )
			target = System.IO.Path.ChangeExtension( target, ".vpk" );

		_target = target;

		string extension = System.IO.Path.GetExtension( target );
		if ( extension is not (".scene" or ".vpk") )
		{
			Log.Warning( $"Couldn't load '{target}' - it isn't a .scene, .vpk or workshop:// target" );
			return false;
		}

		// Only checks it exists - ResolveAsync loads it
		if ( !PathExists( target ) )
		{
			Log.Warning( $"Couldn't find '{target}'" );
			return false;
		}

		return true;
	}

	/// <summary>
	/// Lightweight check to see if the target is valid. Logs a warning if not.
	/// </summary>
	internal async Task<bool> ExistsAsync()
	{
		// a resolved map is checked as it opens
		if ( _scene.IsValid() || _map is not null )
			return true;

		if ( string.IsNullOrEmpty( _target ) )
		{
			Log.Warning( "No scene given" );
			return false;
		}

		if ( Storage.TryParseWorkshopUri( _target, out var id ) )
		{
			// a map project we have, or a map on the Workshop
			if ( new MapReference( id.ToString() ).LocalProject is not null
				|| (await Storage.GetItemAsync( id ))?.Tags.Contains( "map", StringComparer.OrdinalIgnoreCase ) == true )
				return true;

			Log.Warning( $"Couldn't find a map with Workshop ID {id}" );
			return false;
		}

		// A mount still loading at startup can't say what it has yet
		if ( Mounting.MountUtility.TryParse( _target, out _ ) )
			await Mounting.Directory.WaitForSourcesAsync();

		if ( !PathExists( _target ) )
		{
			Log.Warning( $"Couldn't find {_target}" );
			return false;
		}

		// path exists, it's valid
		return true;
	}

	static bool PathExists( string path )
	{
		if ( path.EndsWith( ".vpk" ) )
			return FileSystem.Mounted?.FileExists( path ) ?? false;

		if ( Mounting.MountUtility.TryParse( path, out var mountIdent ) )
		{
			// Still loading at startup: ExistsAsync and loading wait for it, so don't wait or turn it down here
			if ( Mounting.Directory.Get( mountIdent ) is null && !Mounting.Directory.SourcesReady )
				return true;

			// A mount's scenes can't be looked up until it's mounted - if it's installed, loading mounts it
			if ( Mounting.Directory.Get( mountIdent ) is { IsMounted: false } mount )
				return mount.IsInstalled;
		}

		return Mounting.Directory.ResourceExists( path ) || ResourceLibrary.TryGet<SceneFile>( path, out _ );
	}

	/// <summary>
	/// What a load builds.
	/// </summary>
	/// <param name="Scene">The scene to build - a blank one for a vpk.</param>
	/// <param name="Map">The map it is - a plain scene is its own. Opened maps stay required until they're released.</param>
	/// <param name="isVPK">Is it a vpk, for a <see cref="MapInstance"/> to load.</param>
	internal record ResolvedTarget( SceneFile Scene, MapReference Map, bool isVPK );

	/// <summary>
	/// Resolve what was set to the scene to build, installs and registers any requirements.
	/// </summary>
	internal async Task<ResolvedTarget> ResolveAsync( CancellationToken token = default )
	{
		if ( _scene.IsValid() )
		{
			// we've been assigned a specific SceneFile, no need to resolve anything
			return new ResolvedTarget( _scene, new MapReference( _scene ), false );
		}

		if ( string.IsNullOrEmpty( _target ) )
		{
			Log.Warning( "No scene given" );
			return null;
		}

		var path = _target;
		MapReference map = null;

		// workshop, vpk or mount scenes require a map to be opened and the requirement kept
		if ( _map is not null || !path.EndsWith( ".scene", StringComparison.OrdinalIgnoreCase ) )
		{
			if ( _target.EndsWith( ".vpk", StringComparison.OrdinalIgnoreCase ) && !PathExists( _target ) )
			{
				Log.Warning( $"Couldn't find {_target}" );
				return null;
			}

			map = _map ?? await MapReference.ResolveAsync( _target );

			path = await OpenMapAsync( map, token );
			if ( path is null )
				return null;

			// Legacy: the game has set scene which loads a vpk itself
			if ( !IsAdditive
				&& !path.EndsWith( ".scene", StringComparison.OrdinalIgnoreCase )
				&& GetLegacyStartupScene() is { } legacyScene )
			{
				Log.Info( $"This game uses a legacy map startup scene: {legacyScene}" );
				LaunchArguments.Map = map.Text;

				var legacy = await SceneFile.LoadAsync( legacyScene );
				if ( legacy is null )
				{
					Log.Warning( $"Couldn't find {legacyScene}" );
					map.Release();
					return null;
				}

				return new ResolvedTarget( legacy, map, false );
			}
		}

		if ( path.EndsWith( ".scene", StringComparison.OrdinalIgnoreCase ) )
		{
			var scene = await SceneFile.LoadAsync( path );
			if ( scene is null )
			{
				Log.Warning( $"Couldn't find {path}" );
				map?.Release();
				return null;
			}

			return new ResolvedTarget( scene, map ?? new MapReference( scene ), false );
		}

		// VPKs: dummy scene, we'll create a MapInstance on load
		path = System.IO.Path.ChangeExtension( path, ".vpk" );
		if ( !PathExists( path ) )
		{
			Log.Warning( $"Couldn't find {path}" );
			map.Release();
			return null;
		}

		return new ResolvedTarget( new SceneFile { Package = map.LocalProject }, map, true );
	}

	/// <summary>
	/// Open a map and keep it required. The path of its scene or vpk, or null if it can't be opened.
	/// </summary>
	static async Task<string> OpenMapAsync( MapReference map, CancellationToken token )
	{
		try
		{
			if ( await map.OpenAndKeepAsync( token ) is { } path )
				return path;
		}
		catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
		{
			map.Release();
			throw;
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't load map {map.Text} ({e.Message})" );
			map.Release();
			return null;
		}

		Log.Warning( $"Couldn't load map {map.Text}" );
		return null;
	}

	static string GetLegacyStartupScene()
	{
		var game = Application.GamePackage;
		if ( game is null )
			return null;

		var mapScene = game.GetMeta( "MapStartupScene", "" );
		if ( !string.IsNullOrWhiteSpace( mapScene ) )
			return mapScene;

		if ( !string.IsNullOrWhiteSpace( game.GetMeta( "SystemScene", "" ) ) )
			return null;

		var dedicatedScene = game.GetMeta( "DedicatedServerStartupScene", "" );
		if ( Application.IsDedicatedServer && !string.IsNullOrWhiteSpace( dedicatedScene ) )
			return dedicatedScene;

		return game.GetMeta( "StartupScene", "start.scene" );
	}
}
