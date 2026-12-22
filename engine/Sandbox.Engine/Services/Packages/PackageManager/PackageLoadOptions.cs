using Sandbox.Internal;
using System.Threading;

namespace Sandbox;

/// <summary>
/// General options that are usable whenever we load a package
/// </summary>
internal struct PackageLoadOptions
{
	public PackageLoadOptions()
	{

	}

	public PackageLoadOptions( string fullIdent, string tag, CancellationToken token = default ) : this()
	{
		PackageIdent = fullIdent;
		ContextTag = tag;
		CancellationToken = token;
	}

	/// <summary>
	/// The ident of the package to load
	/// </summary>
	public string PackageIdent { get; set; }

	/// <summary>
	/// The package itself, when the caller already has it - otherwise it's looked up by <see cref="PackageIdent"/>.
	/// Installing it from the workshop puts the item's meta on this object.
	/// </summary>
	public Package Package { get; set; }

	/// <summary>
	/// A group tag for this package, so we can unload all packages using this tag
	/// </summary>
	public string ContextTag { get; set; }

	/// <summary>
	/// For cancelling the task
	/// </summary>
	public CancellationToken CancellationToken { get; set; }

	/// <summary>
	/// If false, the resource system will not reload symlinked resident resources after mounting.
	/// Set to false when batch-installing packages and call
	/// <c>NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources()</c> once manually afterwards.
	/// </summary>
	public bool ReloadResources { get; set; } = true;

	/// <summary>
	/// Set when installing a package's dependencies. The top-level install is already prefetching their files.
	/// </summary>
	internal bool IsDependency { get; set; }

	/// <summary>
	/// Install without compiling the package's code. A joining client takes its code from the host's archives,
	/// or loads its install when that is the host's build.
	/// </summary>
	internal bool SkipCode { get; set; }

	/// <summary>Null for optional content, zero for a server requirement with no advertised revision.</summary>
	internal long? RequiredWorkshopVersion { get; set; }

	/// <summary>
	/// Loading progress callbacks
	/// </summary>
	internal ILoadingInterface Loading { get; set; }
}

