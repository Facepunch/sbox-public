using System.Runtime.CompilerServices;
using Sandbox.Engine;

namespace Sandbox;

[SkipHotload]
internal static class EngineCommonServices
{
	[System.Diagnostics.CodeAnalysis.SuppressMessage( "Usage", "CA2255", Justification = "Installs engine implementations before the independent service tiers are used by game or editor code." )]
	[ModuleInitializer]
	internal static void Initialize()
	{
		TaskServices.EngineHostBound = true;
		TaskServices.Current = static () => GlobalContext.Current;
		TaskServices.SetCurrent = static context => GlobalContext.Current = (GlobalContext)context;
		TaskServices.Source = static () => GlobalContext.Current.TaskSource;
		TaskServices.Frames = static () => Game.ActiveScene;
		TaskServices.CancellationSource = static () => GlobalContext.Current.CancellationTokenSource;
		TaskServices.Pump = static () => { SteamNative.Runtime.RunCallbacks(); EngineLoop.RunAsyncTasks(); };
		TaskServices.Spin = static () => IToolsDll.Current?.Spin();
		PerformanceServices.Start = static title => Application.IsUnitTest ? default : PerformanceStats.Timings.Get( title ).Scope();
	}
}
