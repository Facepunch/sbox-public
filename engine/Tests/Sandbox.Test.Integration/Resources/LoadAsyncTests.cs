using Sandbox.Mounting;
using Sandbox.Tasks;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace ResourceTests;

/// <summary>
/// A mounted resource that fails to load, counting each try.
/// </summary>
public class TestGameBrokenResource : ResourceLoader<TestGameMount>
{
	/// <summary>
	/// How many times it was loaded.
	/// </summary>
	public int Loads;

	protected override object Load()
	{
		Loads++;
		return null;
	}
}

/// <summary>
/// LoadAsync gives what Load does, waiting on the resource system instead of blocking on it.
/// </summary>
[TestClass]
public class LoadAsyncTests
{
	/// <summary>
	/// Runs resource system and main thread frames until the task finishes.
	/// </summary>
	static T RunFrames<T>( Func<Task<T>> start )
	{
		using var scope = SyncContext.Scope( SyncContext.MainThread );
		var task = start();
		var timer = Stopwatch.StartNew();

		while ( !task.IsCompleted )
		{
			Assert.IsTrue( timer.Elapsed < TimeSpan.FromSeconds( 30 ), "The load never finished" );
			NativeEngine.g_pResourceSystem.UpdateSimple();
			SyncContext.MainThread.ProcessQueue();
			Thread.Sleep( 1 );
		}

		return task.GetAwaiter().GetResult();
	}

	/// <summary>
	/// Runs frames until the resource system has nothing left to load.
	/// </summary>
	static void RunUntilIdle() => RunFrames( async () =>
	{
		do
		{
			await Task.Yield();
		} while ( NativeEngine.g_pResourceSystem.HasPendingWork() );

		return true;
	} );

	/// <summary>
	/// Mounts the test game with a broken resource at <paramref name="path"/>, runs <paramref name="test"/>, then unmounts it.
	/// </summary>
	static void WithBrokenMountedResource( ResourceType type, string path, Action<TestGameBrokenResource> test )
	{
		var broken = new TestGameBrokenResource();
		TestGameMount.OnMount = ( mount, context ) => context.Add( type, path, broken );
		Sandbox.Mounting.Directory.AddAssembly( typeof( TestGameMount ).Assembly );

		try
		{
			Assert.IsNotNull( RunFrames( () => Sandbox.Mounting.Directory.Mount( "testgame" ) ) );
			test( broken );
		}
		finally
		{
			TestGameMount.OnMount = null;
			Sandbox.Mounting.Directory.RemoveAssembly( typeof( TestGameMount ).Assembly );
		}
	}

	/// <summary>
	/// A model on disk is the same one <see cref="Model.Load(string)"/> gives.
	/// </summary>
	[TestMethod]
	public void ModelIsTheOneLoadGives()
	{
		var model = RunFrames( () => Model.LoadAsync( "models/dev/plane.vmdl" ) );

		Assert.IsFalse( model.IsError );
		Assert.AreSame( Model.Load( "models/dev/plane.vmdl" ), model );
	}

	/// <summary>
	/// A compiled path loads the model it was compiled from.
	/// </summary>
	[TestMethod]
	public void ModelCompiledPathLoadsTheModel()
	{
		var model = RunFrames( () => Model.LoadAsync( "models/dev/plane.vmdl_c" ) );

		Assert.AreSame( Model.Load( "models/dev/plane.vmdl" ), model );
	}

	/// <summary>
	/// A model that isn't there is an error model, not null.
	/// </summary>
	[TestMethod]
	public void MissingModelIsAnError()
	{
		var model = RunFrames( () => Model.LoadAsync( "models/dev/load_async_missing.vmdl" ) );

		Assert.IsNotNull( model );
		Assert.IsTrue( model.IsError );
	}

	/// <summary>
	/// A mounted model that fails to load is the error model, and isn't loaded again.
	/// </summary>
	[TestMethod]
	public void BrokenMountedModelIsTheErrorModelAndLoadsOnce()
	{
		WithBrokenMountedResource( ResourceType.Model, "/models/broken.vmdl", broken =>
		{
			Assert.AreSame( Model.Error, RunFrames( () => Model.LoadAsync( "mount://testgame/models/broken.vmdl" ) ) );
			Assert.AreEqual( 1, broken.Loads, "A mounted model that failed isn't loaded again, blocking" );
		} );
	}

	/// <summary>
	/// A material on disk is the same one <see cref="Material.Load(string)"/> gives.
	/// </summary>
	[TestMethod]
	public void MaterialIsTheOneLoadGives()
	{
		var material = RunFrames( () => Material.LoadAsync( "materials/dev/black_grid_8.vmat" ) );

		Assert.IsNotNull( material );
		Assert.AreSame( Material.Load( "materials/dev/black_grid_8.vmat" ), material );
	}

	/// <summary>
	/// A leading slash is dropped, as <see cref="Material.Load(string)"/> drops it.
	/// </summary>
	[TestMethod]
	public void MaterialLeadingSlashLoadsTheMaterial()
	{
		var material = RunFrames( () => Material.LoadAsync( "/materials/dev/black_grid_8.vmat" ) );

		Assert.AreSame( Material.Load( "materials/dev/black_grid_8.vmat" ), material );
	}

	/// <summary>
	/// No path is no material.
	/// </summary>
	[TestMethod]
	public void MaterialWithNoPathIsNull()
	{
		Assert.IsNull( RunFrames( () => Material.LoadAsync( null ) ) );
		Assert.IsNull( RunFrames( () => Material.LoadAsync( " " ) ) );
	}

	/// <summary>
	/// A mounted material that fails to load is null, and isn't loaded again.
	/// </summary>
	[TestMethod]
	public void BrokenMountedMaterialIsNullAndLoadsOnce()
	{
		WithBrokenMountedResource( ResourceType.Material, "/materials/broken.vmat", broken =>
		{
			Assert.IsNull( RunFrames( () => Material.LoadAsync( "mount://testgame/materials/broken.vmat" ) ) );
			Assert.AreEqual( 1, broken.Loads, "A mounted material that failed isn't loaded again" );
		} );
	}

	/// <summary>
	/// A project registers all of its resources at once, and the engine can only have so many loading, so registering one
	/// doesn't start loading what it depends on. The first wait for it does. Only the editor waits for one, so this runs in
	/// its host, but it holds in either.
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void RegisteredGameResourceLoadsWhenFirstWaitedFor()
	{
		var resource = GameResource.GetPromise( typeof( SceneFile ), "load_async_registered.scene" );

		try
		{
			Assert.IsNull( resource.Manifest, "Registering a resource started loading everything it depends on" );

			RunFrames( async () =>
			{
				await resource.WaitForLoadAsync();
				return true;
			} );

			Assert.IsNotNull( resource.Manifest, "Waiting for a resource didn't load it" );
		}
		finally
		{
			resource.Manifest?.Dispose();
			Game.Resources.Unregister( resource );
		}
	}

	/// <summary>
	/// Registering a scene in the editor loads nothing it depends on: a project registers everything at once, and the engine
	/// can't have more than 65535 resources loading. The first wait for the scene loads what it depends on, and keeps it.
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void SceneRegisteredInEditorLoadsDependenciesWhenFirstWaitedFor()
	{
		const string path = "scenes/glass_test.scene";
		const string dependency = "materials/dev/reflectivity_50b.vmat";

		var assets = EngineFileSystem.Root.CreateSubSystem( "unittest/addons/glass_test/Assets" );
		var wasEditor = Application.IsEditor;
		var onLoaded = ResourceServices.Loaded;
		var loaded = new List<string>();
		SceneFile scene = null;

		try
		{
			// The engine calls this for every file it loads
			ResourceServices.Loaded = ( name, header, size ) =>
			{
				loaded.Add( name );
				onLoaded( name, header, size );
			};

			// So the engine can find the scene too: a link in its file system, nothing on disk
			NativeEngine.FullFileSystem.AddSymLink( $"{path}_c", "GAME", assets.GetFullPath( $"{path}_c" ) );

			// An earlier test may have left a copy of the scene registered. Registering this one would find that by its GUID.
			NativeEngine.g_pResourceSystem.ResolvePathToGuid( $"{path}_c", out var guid );
			if ( Game.Resources.Get<SceneFile>( guid ) is { } copy ) Game.Resources.Unregister( copy );

			// It may have left some of the scene's dependencies loaded, too
			NativeResourceCache.ClearCache();
			GC.Collect();
			GC.WaitForPendingFinalizers();
			MainThread.RunQueues();
			RunUntilIdle();
			loaded.Clear();

			// The default test host runs as the game does
			Application.EnterToolsModeForTests();
			Assert.IsTrue( Application.IsEditor );

			scene = Game.Resources.LoadGameResource<SceneFile>( path, assets );
			Assert.IsNotNull( scene );

			RunUntilIdle();
			Assert.IsFalse( loaded.Contains( dependency ), $"Registering the scene loaded {loaded.Count} files: {string.Join( ", ", loaded )}" );

			RunFrames( async () =>
			{
				await scene.WaitForLoadAsync();
				return true;
			} );

			Assert.IsTrue( loaded.Contains( dependency ), "Waiting for the scene didn't load what it depends on" );
			Assert.IsFalse( Material.Load( dependency ).native.IsError() );
			Assert.AreEqual( 1, loaded.Count( x => x == dependency ), "Waiting for the scene didn't keep what it depends on loaded" );
		}
		finally
		{
			ResourceServices.Loaded = onLoaded;
			scene?.Manifest?.Dispose();
			if ( scene is not null ) Game.Resources.Unregister( scene );

			NativeEngine.FullFileSystem.RemoveSymLink( $"{path}_c", "GAME" );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

			if ( !wasEditor )
			{
				Application.Shutdown();
				Application.Initialize( Application.IsDedicatedServer, Application.IsHeadless, toolsMode: false, testMode: true, isRetail: Application.IsRetail );
			}
		}
	}
}
