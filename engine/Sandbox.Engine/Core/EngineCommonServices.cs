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
		TaskServices.Current = static () => GlobalContext.Current;
		TaskServices.SetCurrent = static context => GlobalContext.Current = (GlobalContext)context;
		TaskServices.Source = static () => GlobalContext.Current.TaskSource;
		TaskServices.CancellationSource = static () => GlobalContext.Current.CancellationTokenSource;
		TaskServices.Pump = static () => { SteamNative.Runtime.RunCallbacks(); EngineLoop.RunAsyncTasks(); };
		TaskServices.Spin = static () => IToolsDll.Current?.Spin();
		PerformanceServices.Start = static title => Application.IsUnitTest ? default : PerformanceStats.Timings.Get( title ).Scope();
		if ( Application.IsManagedOnly ) return;
		ProfileServices.ScopesActive = static () => Profiler.ScopesActive;
		ProfileServices.IsRecording = static () => Profiler.IsRecording;
		ProfileServices.RegisterScope = static ( name, file, line ) => NativeEngine.Profiler.RegisterScope( name, file, line );
		ProfileServices.Label = Profiler.Label;
		ProfileServices.Begin = NativeEngine.Profiler.Begin;
		ProfileServices.End = NativeEngine.Profiler.End;
		ProfileServices.AttachThread = NativeEngine.Profiler.AttachThread;
	}
}
