using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Sandbox.Network;
using Sandbox.Tasks;

namespace SceneTests;

/// <summary>
/// Scene load targets that need the filesystem and mounts: missing scenes, vpks and mount scenes fail cleanly
/// before anything is torn down. Engine-tier coverage of the rest lives in Sandbox.Test.Engine's SceneLoadTargetTest.
/// </summary>
[TestClass]
public class SceneLoadTargetTests
{
	Package _previousGamePackage;
	string _previousLaunchMap;

	[TestInitialize]
	public void SaveGlobals()
	{
		_previousGamePackage = Application.GamePackage;
		_previousLaunchMap = LaunchArguments.Map;

		Application.GamePackage = null;
		LaunchArguments.Map = null;
	}

	[TestCleanup]
	public void RestoreGlobals()
	{
		Application.GamePackage = _previousGamePackage;
		LaunchArguments.Map = _previousLaunchMap;
	}

	/// <summary>
	/// Options for a target that isn't there. Setting it already says so, but the options still hold it, so loading
	/// them has to fail too.
	/// </summary>
	static SceneLoadOptions MissingTarget( string target )
	{
		var options = new SceneLoadOptions { ShowLoadingScreen = false };
		Assert.IsFalse( options.SetScene( target ) );
		return options;
	}

	/// <summary>
	/// A scene or mount scene that isn't there can't be set, and neither exists nor resolves.
	/// </summary>
	[DataTestMethod]
	[DataRow( "scenes/does_not_exist.scene" )]
	[DataRow( "mount://nosuchmount/maps/does_not_exist.scene" )]
	public void MissingTargetsFail( string target )
	{
		Assert.IsFalse( AsyncPump.RunSynchronously( MissingTarget( target ).ExistsAsync ) );
		Assert.IsNull( AsyncPump.RunSynchronously( () => MissingTarget( target ).ResolveAsync() ) );
	}

	[TestMethod]
	public void SandboxGeneratesNavigationForHammerMaps()
	{
		var root = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "addons/sandbox" );
		var config = ProjectDocument.ReadConfig( Path.Combine( root, "sandbox.sbproj" ) );
		var project = new Project( (DirectoryInfo)null ) { Config = config };
		using var cleanup = new Sandbox.Utility.DisposeAction( project.Dispose );
		Application.GamePackage = new LocalPackage( project );

		// Use Sandbox's actual map loader and settings without loading the rest of the game.
		var startup = new SceneFile();
		startup.LoadFromJson( File.ReadAllText( Path.Combine( root, "Assets/scenes/sandbox.scene" ) ) );
		startup.RegisterWeakResourceId( "scenes/sandbox.scene" );

		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			const string map = "maps/dev/preview_flat.vpk";
			Assert.IsTrue( scene.Load( map ) );
			SyncContext.RunBlocking( scene.WaitForLoading().WaitAsync( TimeSpan.FromSeconds( 30 ) ) );
			Assert.AreEqual( map, scene.GetComponentInChildren<MapInstance>()?.MapName );
			Assert.IsTrue( scene.NavMesh.IsEnabled );
			Assert.IsNotNull( scene.NavMesh.GetRandomPoint() );
		}
		finally
		{
			scene.Destroy();
			GC.KeepAlive( startup );
		}
	}

	/// <summary>
	/// Loading or changing to a target that isn't there fails without clearing the scene.
	/// </summary>
	[TestMethod]
	public void MissingTargetKeepsTheScene()
	{
		var previousScene = Game.ActiveScene;
		var scene = new Scene();
		using var sceneScope = scene.Push();
		Game.ActiveScene = scene;

		try
		{
			var existing = scene.CreateObject();

			Assert.IsFalse( scene.Load( MissingTarget( "maps/does_not_exist.vpk" ) ) );
			Assert.IsFalse( Game.ChangeScene( MissingTarget( "mount://nosuchmount/maps/does_not_exist.scene" ) ) );
			Assert.IsFalse( AsyncPump.RunSynchronously( () => Game.ChangeSceneAsync( MissingTarget( "scenes/does_not_exist.scene" ) ) ) );

			Assert.IsTrue( existing.IsValid );
			Assert.AreSame( scene, Game.ActiveScene );
		}
		finally
		{
			scene.Destroy();
			Game.ActiveScene = previousScene;
		}
	}

	/// <summary>
	/// A client told to mount a map from a mount it doesn't have can't play - it disconnects.
	/// </summary>
	[TestMethod]
	public void MountingMissingMountMapDisconnects()
	{
		var mountMaps = typeof( SceneNetworkSystem ).GetMethod( "MountMaps", BindingFlags.NonPublic | BindingFlags.Static );

		var task = (Task<IDisposable>)mountMaps.Invoke( null, [new List<string> { "mount://nosuchmount/maps/does_not_exist.scene" }] );

		var exception = Assert.ThrowsException<DisconnectException>( () => task.GetAwaiter().GetResult() );
		StringAssert.Contains( exception.Message, "nosuchmount" );
	}
}
