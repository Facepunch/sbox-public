namespace Sandbox.Diagnostics;

/// <summary>Profiler operations supplied by the running host.</summary>
[SkipHotload]
internal static class ProfileServices
{
	internal static Func<bool> ScopesActive = static () => false;
	internal static Func<bool> IsRecording = static () => false;
	internal static Func<string, string, int, uint> RegisterScope = static ( _, _, _ ) => 0;
	internal static Func<string, uint> Label = static _ => 0;
	internal static Func<uint, uint, ulong> Begin = static ( _, _ ) => 0;
	internal static Action<ulong> End = static _ => { };
	internal static Func<bool> AttachThread = static () => false;
}
