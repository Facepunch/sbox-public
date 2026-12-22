using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox;

/// <summary>Windows proxy discovery can block synchronously before the transport returns its first task.</summary>
internal sealed class BackgroundHttpHandler( HttpMessageHandler transport ) : DelegatingHandler( transport )
{
	protected override Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken cancellationToken )
	{
		if ( !ThreadSafe.IsMainThread ) return base.SendAsync( request, cancellationToken );

		return Task.Run( () => base.SendAsync( request, cancellationToken ), cancellationToken );
	}
}
