using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Sandbox.Internal;

/// <summary>
/// Tells the .NET runtime which load contexts hold package code. Our runtime build treats code from a sandboxed context as
/// untrusted wherever it's compiled: <c>ArrayPool&lt;T&gt;.Shared</c> gives it a pool of its own, for one. The hook is two
/// private members of <see cref="AssemblyLoadContext"/>, so a stock runtime doesn't have it: there package code loads
/// unsandboxed, and <see cref="SandboxRuntime"/> says so once.
/// </summary>
internal static class SandboxedLoadContext
{
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "MarkSandboxed" )]
	static extern void MarkSandboxed( AssemblyLoadContext context );

	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "IsSandboxed" )]
	static extern bool IsSandboxed( AssemblyLoadContext context );

	/// <summary>The runtime's hook, or for a test a stand-in for a runtime without it.</summary>
	internal static Action<AssemblyLoadContext> MarkHook { get; set; } = context => MarkSandboxed( context );

	/// <summary>
	/// Marks a new context sandboxed, for good, and returns whether it is. It has to happen before anything loads into the
	/// context: the runtime refuses it after that, and that throws here. On a runtime without the hook the context stays
	/// unmarked, and its code loads unsandboxed.
	/// </summary>
	internal static bool Mark( AssemblyLoadContext context )
	{
		try
		{
			MarkHook( context );
			return true;
		}
		catch ( MissingMethodException )
		{
			SandboxRuntime.ReportMissingHook();
			return false;
		}
	}

	/// <summary>
	/// Whether the context was marked sandboxed. False on a runtime without the hook.
	/// </summary>
	internal static bool Is( AssemblyLoadContext context )
	{
		try
		{
			return IsSandboxed( context );
		}
		catch ( MissingMethodException )
		{
			return false;
		}
	}
}
