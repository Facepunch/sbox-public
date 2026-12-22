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
}
