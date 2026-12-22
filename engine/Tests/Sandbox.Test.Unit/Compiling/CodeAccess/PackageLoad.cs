using System.Reflection;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

/// <summary>
/// Package code loaded the way the engine loads a package: into a context marked sandboxed, on a runtime with the hook.
/// </summary>
sealed class PackageLoad( LoadContext context, byte[] image )
{
	public Assembly Assembly { get; } = context.LoadWithEmbeds( image );
}
