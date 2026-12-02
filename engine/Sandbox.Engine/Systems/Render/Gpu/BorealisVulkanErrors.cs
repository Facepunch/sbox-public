namespace Sandbox;

/// <summary>
/// Deduplicates recurring Borealis draw errors by exception type and call stack. Source 2 logs every occurrence.
/// </summary>
internal static class BorealisVulkanErrors
{
	static readonly HashSet<int> said = new();

	/// <summary>Call sites remembered at most; past it, nothing more is said.</summary>
	const int MaxSites = 4096;

	/// <summary>Whether <paramref name="e"/> should be logged: always off Borealis.Vulkan, the first time from its call site on it.</summary>
	public static bool ShouldLog( Exception e )
	{
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend ) return true;

		// Hash methods and offsets directly to avoid formatting stack traces and resolving source lines every frame.
		var site = new HashCode();
		site.Add( e.GetType() );
		foreach ( var frame in new System.Diagnostics.StackTrace( e, false ).GetFrames() )
		{
			site.Add( frame.GetMethod()?.MethodHandle.Value ?? IntPtr.Zero );
			site.Add( frame.GetILOffset() );
		}

		lock ( said )
		{
			return said.Count < MaxSites && said.Add( site.ToHashCode() );
		}
	}
}
