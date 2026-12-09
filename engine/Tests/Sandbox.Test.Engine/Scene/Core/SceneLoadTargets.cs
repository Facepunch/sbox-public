using System;
using System.Collections.Generic;
using Sandbox.Engine;
using Sandbox.Tasks;

namespace SceneTests.Core;

/// <summary>
/// Pins what a scene load can target - scene files, scene paths, vpks, map packages and mount scenes - and how
/// <see cref="SceneLoadOptions"/> checks and resolves them, including the legacy map startup scene redirect.
/// Targets that need the filesystem or mounts are covered in Sandbox.Test.Integration.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SceneLoadTargetTest : SceneTest
{
	/// <summary>
	/// A cached package with whatever meta a test gives it. Remote, so it caches under its plain ident.
	/// </summary>
	sealed class TestPackage : Package
	{
		public Dictionary<string, string> Meta { get; } = new();

		public override bool IsRemote => true;

		public override T GetMeta<T>( string keyName, T defaultValue = default )
			=> Meta.TryGetValue( keyName, out var value ) ? (T)(object)value : defaultValue;
	}

	static TestPackage MakePackage( string ident, string typeName ) => new()
	{
		Org = new Package.Organization { Ident = "loadtargettest" },
		Ident = ident,
		Title = $"{ident} title",
		TypeName = typeName,
	};

	static readonly List<SceneFile> _sceneFiles = new();

	static SceneFile MakeSceneFile( string resourcePath, params string[] objectNames )
	{
		var file = new SceneFile
		{
			GameObjects = objectNames
				.Select( name => Sandbox.Json.ParseToJsonObject( $"{{ \"__guid\": \"{Guid.NewGuid()}\", \"Name\": \"{name}\", \"Enabled\": true }}" ) )
				.ToArray()
		};

		file.RegisterWeakResourceId( resourcePath );
		_sceneFiles.Add( file );
		return file;
	}

	/// <summary>
	/// Have a vpk on disk at this path, so a map target opens, until disposed.
	/// </summary>
	static IDisposable MountVpk( string path )
	{
		var previous = GlobalContext.Current.FileMount;
		var files = new MemoryFileSystem();
		files.WriteAllText( path, "vpk" );
		GlobalContext.Current.FileMount = files;
		return new Sandbox.Utility.DisposeAction( () => GlobalContext.Current.FileMount = previous );
	}

	static SceneLoadOptions Target( string target, bool additive = false )
	{
		var options = new SceneLoadOptions { ShowLoadingScreen = false, IsAdditive = additive };
		Assert.IsTrue( options.SetScene( target ) );
		return options;
	}

	static SceneLoadOptions.ResolvedTarget Resolve( SceneLoadOptions options ) => AsyncPump.RunSynchronously( () => options.ResolveAsync() );
	static bool Exists( SceneLoadOptions options ) => AsyncPump.RunSynchronously( options.ExistsAsync );

	Package _previousGamePackage;
	string _previousLaunchMap;
	MapReference _previousMap;
	Scene _previousActiveScene;
	IGameInstance _previousInstance;
	Sandbox.Network.NetworkSystem _previousSystem;
	readonly List<string> _cachedPackages = new();

	[TestInitialize]
	public void SaveGlobals()
	{
		_previousGamePackage = Application.GamePackage;
		_previousLaunchMap = LaunchArguments.Map;
		_previousMap = Application.Map;
		_previousActiveScene = Game.ActiveScene;
		_previousInstance = IGameInstance.Current;
		_previousSystem = Networking.System;

		Application.GamePackage = null;
		LaunchArguments.Map = null;
		IGameInstance.Current = null;
		Networking.System = null;
	}

	[TestCleanup]
	public void RestoreGlobals()
	{
		if ( _activeScene is { } scene )
		{
			scene.Destroy();
			_activeSceneScope.Dispose();
			_activeScene = null;
			LoadingScreen.IsVisible = false;
		}

		Application.GamePackage = _previousGamePackage;
		LaunchArguments.Map = _previousLaunchMap;
		Application.Map = _previousMap;
		Game.ActiveScene = _previousActiveScene;
		IGameInstance.Current = _previousInstance;
		Networking.System = _previousSystem;

		foreach ( var ident in _cachedPackages )
			Package.ClearCache( ident );

		_cachedPackages.Clear();
		_sceneFiles.Clear();
	}

	Scene _activeScene;
	IDisposable _activeSceneScope;

	/// <summary>
	/// A new active scene, destroyed after the test.
	/// </summary>
	Scene NewActiveScene()
	{
		_activeScene = new Scene();
		_activeSceneScope = _activeScene.Push();
		Game.ActiveScene = _activeScene;
		return _activeScene;
	}

	TestPackage CachePackage( string ident, string typeName )
	{
		var package = MakePackage( ident, typeName );
		Package.Cache( package, false );
		_cachedPackages.Add( package.FullIdent );
		return package;
	}

	/// <summary>
	/// A path target is normalised, and a .vmap names its compiled .vpk. A Workshop item is workshop://{id}, or set by
	/// its ID - a bare number, nothing, a package ident or anything else isn't a target.
	/// </summary>
	[TestMethod]
	public void SetSceneChecksTheTarget()
	{
		var options = new SceneLoadOptions();

		// Whether it's there or not, the target's normalised
		options.SetScene( "Maps/Thing.VMAP" );
		Assert.AreEqual( "maps/thing.vpk", options.Target );

		Assert.IsTrue( options.SetScene( "workshop://3312345678" ) );
		Assert.AreEqual( "workshop://3312345678", options.Target );

		Assert.IsTrue( options.SetScene( 3312345679UL ) );
		Assert.AreEqual( "workshop://3312345679", options.Target );

		Assert.IsFalse( options.SetScene( 0UL ) );
		Assert.IsFalse( options.SetScene( "3312345678" ) );
		Assert.IsFalse( options.SetScene( "workshop://0" ) );
		Assert.IsFalse( options.SetScene( "workshop://notanid" ) );
		Assert.IsFalse( options.SetScene( (string)null ) );
		Assert.IsFalse( options.SetScene( "  " ) );
		Assert.IsFalse( options.SetScene( "facepunch.flatgrass" ) );
		Assert.IsFalse( options.SetScene( "notamap" ) );
	}

	/// <summary>
	/// A map from workshop://{id} is the Workshop item - known by its ID, as saves and handshakes have it.
	/// </summary>
	[TestMethod]
	public void WorkshopTargetIsTheItem()
	{
		var map = new MapReference( "workshop://3312345678" );

		Assert.AreEqual( 3312345678UL, map.WorkshopId );
		Assert.AreEqual( "3312345678", map.Text );
	}

	/// <summary>
	/// A vpk is a file, not a registered resource - one on disk can be set, exists and resolves to a blank scene for
	/// its MapInstance. One that isn't there can't be set.
	/// </summary>
	[TestMethod]
	public void VpkTargetsAreFiles()
	{
		using var vpk = MountVpk( "maps/real.vpk" );

		var resolved = Resolve( Target( "maps/real.vpk" ) );
		Assert.IsTrue( resolved.isVPK );
		Assert.AreEqual( "maps/real.vpk", resolved.Map.Asset );
		Assert.AreEqual( "maps/real.vpk", resolved.Map.Text, "A vpk is a map" );

		var missing = new SceneLoadOptions();
		Assert.IsFalse( missing.SetScene( "maps/missing.vpk" ) );
		Assert.IsFalse( Exists( missing ) );
		Assert.IsNull( Resolve( missing ) );
	}

	/// <summary>
	/// A scene file resolves to itself, and is its own map - or its map package's, so it has the package's Workshop item.
	/// </summary>
	[TestMethod]
	public void SceneFileResolvesToItself()
	{
		var file = MakeSceneFile( "loadtarget_resolve_file.scene" );
		var options = new SceneLoadOptions();
		options.SetScene( file );

		var resolved = Resolve( options );

		Assert.AreSame( file, resolved.Scene );
		Assert.AreEqual( file.ResourcePath, resolved.Map.Text );
		Assert.IsFalse( resolved.isVPK );

		file.Package = CachePackage( "notmap", "game" );
		Assert.AreEqual( file.ResourcePath, Resolve( options ).Map.Text );

		var map = CachePackage( "scenemap", "map" );
		file.Package = map;
		Assert.AreEqual( map.FullIdent, Resolve( options ).Map.Text );
	}

	/// <summary>
	/// A scene path resolves to the scene registered there.
	/// </summary>
	[TestMethod]
	public void ScenePathResolvesToItsScene()
	{
		var file = MakeSceneFile( "loadtarget_resolve_path.scene" );

		var resolved = Resolve( Target( "loadtarget_resolve_path.scene" ) );

		Assert.AreSame( file, resolved.Scene );
		Assert.AreEqual( "loadtarget_resolve_path.scene", resolved.Map.Text, "A scene is its own map" );
		Assert.IsFalse( resolved.isVPK );
	}

	/// <summary>
	/// Which scene a game plays a map in. A legacy game sends it to its MapStartupScene, or without a system scene, its
	/// StartupScene - which loads the map itself from <see cref="LaunchArguments.Map"/>. A game with a system scene, or an
	/// additive load (the legacy scene would replace the scene), loads the map itself. Either way the map's opened.
	/// </summary>
	[DataTestMethod]
	[DataRow( "MapStartupScene", false, true )]
	[DataRow( "StartupScene", false, true )]
	[DataRow( "SystemScene", false, false )]
	[DataRow( "MapStartupScene", true, false )]
	public void LegacyGamesPlayMapsInTheirScene( string meta, bool additive, bool redirected )
	{
		var legacy = MakeSceneFile( $"loadtarget_legacy_{meta}_{additive}.scene" );
		var game = MakePackage( "legacygame", "game" );
		game.Meta[meta] = legacy.ResourcePath;
		Application.GamePackage = game;

		using var vpk = MountVpk( "maps/legacy.vpk" );
		var resolved = Resolve( Target( "maps/legacy.vpk", additive ) );

		Assert.AreEqual( redirected, ReferenceEquals( legacy, resolved.Scene ) );
		Assert.AreEqual( !redirected, resolved.isVPK );
		Assert.AreEqual( redirected ? "maps/legacy.vpk" : null, LaunchArguments.Map );
		Assert.AreEqual( "maps/legacy.vpk", resolved.Map.Asset, "The map's opened" );
	}

	/// <summary>
	/// Only maps go to the legacy scene - a game can still load its own scenes.
	/// </summary>
	[TestMethod]
	public void LegacyGameStillLoadsScenes()
	{
		MakeSceneFile( "loadtarget_legacy_unused.scene" );
		var own = MakeSceneFile( "loadtarget_legacy_own.scene" );
		var game = MakePackage( "legacyscenes", "game" );
		game.Meta["MapStartupScene"] = "loadtarget_legacy_unused.scene";
		Application.GamePackage = game;

		var resolved = Resolve( Target( "loadtarget_legacy_own.scene" ) );

		Assert.AreSame( own, resolved.Scene );
		Assert.IsNull( LaunchArguments.Map );
	}

	/// <summary>
	/// Starting the game loads its startup scene as GameInstance.OpenStartupScene does - a plain
	/// Load( path ) into a new active scene - and the game's system scene comes with it.
	/// </summary>
	[TestMethod]
	public void StartupLoadAddsSystemScene()
	{
		MakeSceneFile( "loadtarget_startup.scene", "Startup Object" );
		MakeSceneFile( "loadtarget_startup_system.scene", "System Object" );

		var game = MakePackage( "startupsystem", "game" );
		game.Meta["SystemScene"] = "loadtarget_startup_system.scene";
		Application.GamePackage = game;

		var scene = NewActiveScene();
		Assert.IsTrue( scene.Load( "loadtarget_startup.scene" ) );

		Assert.AreEqual( 1, scene.Directory.FindByName( "Startup Object" ).Count() );
		Assert.AreEqual( 1, scene.Directory.FindByName( "System Object" ).Count(), "The system scene should load with the startup scene" );
	}

	/// <summary>
	/// A legacy scene that isn't there fails the load rather than loading the map without the game.
	/// </summary>
	[TestMethod]
	public void MissingLegacySceneFails()
	{
		var game = MakePackage( "brokenlegacy", "game" );
		game.Meta["MapStartupScene"] = "loadtarget_legacy_missing.scene";
		Application.GamePackage = game;

		using var vpk = MountVpk( "maps/broken.vpk" );
		Assert.IsNull( Resolve( Target( "maps/broken.vpk" ) ) );
	}

	/// <summary>
	/// A load by path names the scene after the file, and the game's on it now - <see cref="Application.Map"/> follows.
	/// An additive load leaves both alone.
	/// </summary>
	[TestMethod]
	public void LoadByPathNamesTheScene()
	{
		var scene = NewActiveScene();
		Application.Map = new MapReference( "maps/launched.vpk" );
		MakeSceneFile( "loadtarget_by_path.scene", "Loaded By Path" );
		MakeSceneFile( "loadtarget_by_path_extra.scene", "Additive Object" );

		Assert.IsTrue( scene.Load( Target( "loadtarget_by_path.scene" ) ) );

		Assert.AreEqual( "loadtarget_by_path", scene.Name );
		Assert.AreEqual( "loadtarget_by_path.scene", Application.Map?.Text );

		var loaded = Application.Map;
		Assert.IsTrue( scene.Load( Target( "loadtarget_by_path_extra.scene", additive: true ) ) );

		Assert.AreEqual( "loadtarget_by_path", scene.Name );
		Assert.AreEqual( 1, scene.Directory.FindByName( "Loaded By Path" ).Count() );
		Assert.AreSame( loaded, Application.Map );
	}

	/// <summary>
	/// Changing scene by path loads it into the active scene.
	/// </summary>
	[TestMethod]
	public void ChangeSceneByPath()
	{
		var scene = NewActiveScene();
		MakeSceneFile( "loadtarget_change.scene", "Changed To" );
		MakeSceneFile( "loadtarget_change_async.scene", "Changed To Async" );

		Assert.IsTrue( Game.ChangeScene( Target( "loadtarget_change.scene" ) ) );
		Assert.AreEqual( 1, scene.Directory.FindByName( "Changed To" ).Count() );

		Assert.IsTrue( AsyncPump.RunSynchronously( () => Game.ChangeSceneAsync( Target( "loadtarget_change_async.scene" ) ) ) );
		Assert.AreEqual( 1, scene.Directory.FindByName( "Changed To Async" ).Count() );
		Assert.AreEqual( 0, scene.Directory.FindByName( "Changed To" ).Count() );
	}
}
