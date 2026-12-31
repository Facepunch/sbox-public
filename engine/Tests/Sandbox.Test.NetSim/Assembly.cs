global using Microsoft.VisualStudio.TestTools.UnitTesting;
global using Sandbox;
global using System;
global using System.Collections.Generic;
global using System.Linq;
global using System.Threading.Tasks;
global using Assert = Microsoft.VisualStudio.TestTools.UnitTesting.Assert;
using Sandbox.Engine;
using Sandbox.Internal;

// Peers swap process wide networking globals, nothing here can run in parallel
[assembly: DoNotParallelize]

namespace NetSim;

[TestClass]
public class TestInit
{
	internal static bool NativePhysics => Environment.GetEnvironmentVariable( "SBOX_NETSIM_PHYSICS" ) == "1";
	static TestAppSystem _app;

	/// <summary>
	/// The rigidbody benchmark needs the native physics system. Ordinary NetSim tests
	/// only load interop and keep their lightweight startup.
	/// </summary>
	[AssemblyInitialize]
	public static void AssemblyInitialize( TestContext context )
	{
		if ( NativePhysics )
		{
			_app = new TestAppSystem();
			_app.Init();
			if ( Surface.All.Count == 0 )
				Surface.All[0] = new Surface();
		}
		else
		{
			var gameFolder = TestAppSystem.GameFolder();
			Environment.CurrentDirectory = gameFolder;
			// First, so interop doesn't install crash handling
			Application.IsUnitTest = true;
			NetCore.InitializeInterop( gameFolder );
			Api.Init();
			System.IO.Directory.CreateDirectory( ".source2/" );
		}

		GlobalContext.Current.TypeLibrary = new TypeLibrary();
		GlobalContext.Current.UISystem = new UISystem();

		// Like a game's Reset - a default TaskSource is invalid, and cancels every GameTask
		GlobalContext.Current.TaskSource = new TaskSource( 1 );

		// Like Game.Local: private RPC methods (the GameObject ownership messages) must be found by identity
		GlobalContext.Current.TypeLibrary.ShouldExposePrivateMember = m => m.HasAttribute( typeof( RpcAttribute ) );
		GlobalContext.Current.TypeLibrary.AddIntrinsicTypes();
		GlobalContext.Current.TypeLibrary.AddAssembly( typeof( Vector3 ).Assembly, false );
		GlobalContext.Current.TypeLibrary.AddAssembly( typeof( EngineLoop ).Assembly, false );
		GlobalContext.Current.TypeLibrary.AddAssembly( typeof( Facepunch.ActionGraphs.ActionGraph ).Assembly, false );
		GlobalContext.Current.TypeLibrary.AddAssembly( typeof( TestInit ).Assembly, true );
	}

	/// <summary>
	/// Release the native physics world and engine after the benchmark.
	/// </summary>
	[AssemblyCleanup]
	public static void Cleanup() => _app?.Shutdown();
}
