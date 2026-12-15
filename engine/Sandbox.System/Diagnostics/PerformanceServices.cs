namespace Sandbox.Diagnostics;

internal interface IPerformanceTiming
{
	void ScopeFinished( Performance.ScopeSection scope );
}

[SkipHotload]
internal static class PerformanceServices
{
	internal delegate Performance.ScopeSection Starter( string title );
	internal static Starter Start = static _ => default;
}
