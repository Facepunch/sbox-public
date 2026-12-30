using Sandbox.Diagnostics;

namespace EngineTests;

/// <summary>
/// What a capture has of the test's own thread. The recorder takes every thread's scopes, and workers that earlier tests
/// left running open and close theirs during a capture.
/// </summary>
internal static class OwnSpans
{
	/// <summary>The spans on the thread that ran <paramref name="scope"/>, in order.</summary>
	public static Profiler.Span[] On( Profiler.Capture capture, string scope )
	{
		var id = capture.Sites.Single( x => x.Name == scope ).Id;
		var thread = capture.Spans.First( x => x.ScopeId == id ).ThreadKey;
		return capture.Spans.Where( x => x.ThreadKey == thread ).ToArray();
	}

	/// <summary>Each span's parent as its place in <paramref name="spans"/>, or -1.</summary>
	public static int[] Parents( Profiler.Span[] spans ) =>
		spans.Select( x => System.Array.FindIndex( spans, y => y.Index == x.Parent ) ).ToArray();
}
