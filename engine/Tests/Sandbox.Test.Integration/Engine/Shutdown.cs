using Sandbox.Engine;

namespace EngineTests;

[TestClass]
public class ShutdownTest
{
	/// <summary>
	/// Shutdown clears global context state (including Surface.All), so after re-initing
	/// we must restore the fallback surface that AssemblyInitialize installed - otherwise
	/// every trace test that happens to run after this class loses all hits.
	/// </summary>
	static void Reinit()
	{
		TestInit.TestAppSystem.Init();

		// The game's context is made ready by the init, the menu's only by the menu, which tests don't run
		GlobalContext.Menu.Reset();

		// Type libraries built before the shutdown belong to the old engine, build fresh ones
		SharedTypeLibrary.Reset();

		if ( Surface.All.Count == 0 )
		{
			Surface.All[0] = new Surface();
		}
	}

	/// <summary>
	/// Shut down and re-init. The engine was already booted once by AssemblyInitialize and is shut
	/// down again by AssemblyCleanup, so this covers repeated cycles; each extra one costs ~8s.
	/// Other tests still need the engine, so it ends initialized.
	/// </summary>
	[TestMethod]
	public void ShutdownAndReinit()
	{
		// Not on Linux yet. With a Borealis.Vulkan device (SBOX_TEST_GRAPHICS) the re-init ends the process: something calls
		// Plat_ExitProcess, which then faults on the command line the shutdown freed. Without one the re-init succeeds, but
		// native resources no longer load: every material is the error material and models are null, which fails later tests
		// in the process that load content (SurfaceClassMaterialTests). The game never re-inits in one process
		if ( System.OperatingSystem.IsLinux() )
		{
			Assert.Inconclusive( Graphics.IsAvailable
				? "Not on Linux yet: with a device the re-init exits the process"
				: "Not on Linux yet: after the re-init materials and models no longer load, failing later tests" );
		}

		using var manifest = AsyncResourceLoader.Load( "textures/particles/spark_white.vtex" );
		Assert.IsNotNull( manifest );

		// Native tier0 depends on sentry.dll. Loading the managed assembly of the same name must not break a restart.
		System.Reflection.Assembly.Load( "Sentry" );

		TestInit.TestAppSystem.Shutdown();
		Reinit();

		// A caller can still hold a loader across an engine restart.
		manifest.Dispose();
		NativeEngine.g_pResourceSystem.UpdateSimple();
	}

	/// <summary>
	/// Commands on the command line are run by startup rather than the console, and still need sv_cheats if they're cheats.
	/// Native doesn't check the flag, so launching with +crash_thread would take the client down without cheats on. A stand-in
	/// with the native command's name and flag counts what startup runs, so nothing crashes whether the check holds or not.
	/// </summary>
	[TestMethod]
	public void LaunchCheatCommandsNeedCheats()
	{
		if ( System.OperatingSystem.IsLinux() )
			Assert.Inconclusive( "Not on Linux yet: see ShutdownAndReinit" );

		// Only looked at, never run
		var native = ConVarSystem.Find( "crash_thread" );
		Assert.IsNotNull( native, "crash_thread should be registered" );
		Assert.IsFalse( native is ManagedCommand, "crash_thread should be the native command" );
		Assert.IsTrue( native.IsConCommand, "crash_thread should be a command" );
		Assert.IsTrue( native.IsCheat, "crash_thread is FCVAR_CHEAT natively" );

		var cheat = new LaunchProbe( native.Name, native.IsCheat );
		var ordinary = new LaunchProbe( "test_launch_ordinary", isCheat: false );
		var cheats = Game.CheatsEnabled;

		try
		{
			Game.CheatsEnabled = false;
			TestInit.TestAppSystem.Shutdown();

			// The shutdown dropped the native commands. Registering them again doesn't overwrite a name that's taken, so
			// startup finds the stand-in as crash_thread
			ConVarSystem.Members[cheat.Name] = cheat;
			ConVarSystem.Members[ordinary.Name] = ordinary;
			Sandbox.Utility.CommandLine.AddSwitches( $"+{cheat.Name} +{ordinary.Name}", cheat.Name, ordinary.Name );
			Reinit();

			Assert.IsFalse( Game.CheatsEnabled );
			Assert.AreSame( cheat, ConVarSystem.Find( "crash_thread" ) );
			Assert.AreEqual( 1, ordinary.Runs, "Startup should run an ordinary command from the command line" );
			Assert.AreEqual( 0, cheat.Runs, "Startup ran crash_thread with cheats off" );
		}
		finally
		{
			Sandbox.Utility.CommandLine.GetSwitches().Remove( cheat.Name );
			Sandbox.Utility.CommandLine.GetSwitches().Remove( ordinary.Name );
			ConVarSystem.Members[native.Name] = native;
			ConVarSystem.Members.Remove( ordinary.Name );
			Game.CheatsEnabled = cheats;
		}
	}

	class LaunchProbe : Command
	{
		public int Runs { get; private set; }

		public LaunchProbe( string name, bool isCheat )
		{
			Name = name;
			IsConCommand = true;
			IsCheat = isCheat;
		}

		public override void Run( string args ) => Runs++;
	}
}
