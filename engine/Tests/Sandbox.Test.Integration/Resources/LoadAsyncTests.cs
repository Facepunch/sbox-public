using Sandbox.Mounting;
using Sandbox.Tasks;
using System;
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
}
