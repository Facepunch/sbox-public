using System;
using System.Threading.Tasks;

namespace Sandbox;

public static class Launcher
{
	public static int Main()
	{
		var appSystem = new GameAppSystem();
		appSystem.Run();

		return 0;
	}
}

public class GameAppSystem : AppSystem
{
	public override void Init()
	{
		// First, because crash reporting starts in Init and passes it on to CrashReporter
		Environment.SetEnvironmentVariable( "SBOX_MODE", "BENCHMARK" );
		Engine.CrashDialog.LaunchedUnattended = true;

		LoadSteamDll();
		base.Init();

		CreateGame();
		CreateMenu();

		// Disable asserts for all benchmarks
		NativeEngine.EngineGlobal.Plat_SetNoAssert();

		var createInfo = new AppSystemCreateInfo()
		{
			WindowTitle = "s&box benchmark",
			Flags = AppSystemFlags.IsGameApp
		};

		InitGame( createInfo );
	}
}
