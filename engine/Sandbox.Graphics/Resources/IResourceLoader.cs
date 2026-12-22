using System.Threading;

namespace Sandbox;

/// <summary>
/// Keeps a resource resident and exposes completion without depending on its loader implementation.
/// </summary>
internal interface IResourceLoader : IDisposable
{
	Task WaitForLoad( CancellationToken token = default );
}
