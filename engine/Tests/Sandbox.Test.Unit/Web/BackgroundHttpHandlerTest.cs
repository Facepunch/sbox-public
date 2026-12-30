using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace WebTests;

[TestClass]
public class BackgroundHttpHandlerTest
{
	sealed class Transport : HttpMessageHandler
	{
		public int ThreadId;
		public CancellationToken Token;
		public bool Disposed;

		protected override void Dispose( bool disposing )
		{
			Disposed |= disposing;
			base.Dispose( disposing );
		}

		protected override Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken cancellationToken )
		{
			ThreadId = ThreadSafe.CurrentThreadId;
			Token = cancellationToken;
			Assert.AreEqual( "session test", request.Headers.Authorization?.ToString() );
			Assert.IsTrue( request.Headers.Contains( "X-User-Id" ) );
			return Task.FromResult( new HttpResponseMessage() );
		}
	}

	[TestMethod]
	public void DisposingHandlerDisposesTransport()
	{
		using var transport = new Transport();
		using ( new BackgroundHttpHandler( transport ) )
		{
			Assert.IsFalse( transport.Disposed );
		}

		Assert.IsTrue( transport.Disposed );
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public async Task OnlyMainThreadRequestsMoveToAWorker( bool mainThread )
	{
		using var transport = new Transport();
		using var handler = new BackgroundHttpHandler( transport );
		using var auth = new BackendAuthenticationHandler( handler, () => new BackendSession( "test", 42 ), () => Task.CompletedTask );
		using var client = new HttpMessageInvoker( auth, disposeHandler: false );
		using var request = new HttpRequestMessage( HttpMethod.Get, "https://example.invalid/" );
		using var cancel = new CancellationTokenSource();

		// Mark only a dedicated thread. The engine's main-thread flag is thread-static.
		int caller = 0;
		var send = Task.Factory.StartNew( () =>
		{
			if ( mainThread ) ThreadSafe.MarkMainThread();
			caller = ThreadSafe.CurrentThreadId;

			// Wait here: once this thread ends, the worker can be a new thread with the same id
			return client.SendAsync( request, cancel.Token ).GetAwaiter().GetResult();
		}, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default );

		using var response = await send;
		Assert.AreEqual( mainThread, caller != transport.ThreadId );
		Assert.AreEqual( cancel.Token, transport.Token );
		Assert.IsNull( request.Headers.Authorization );
		Assert.IsFalse( request.Headers.Contains( "X-User-Id" ) );
	}
}
