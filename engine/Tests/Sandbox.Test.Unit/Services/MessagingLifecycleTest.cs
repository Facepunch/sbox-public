using Azure.Messaging.WebPubSub.Clients;
using Refit;
using Sandbox.Diagnostics;
using Sandbox.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;

namespace ServicesTests;

/// <summary>
/// Verifies connection replacement without a network connection or native engine.
/// </summary>
[TestClass]
[DoNotParallelize]
public class MessagingLifecycleTest
{
	private sealed class Client( string name, List<string> calls ) : WebPubSubClient
	{
		internal Task StopWait = Task.CompletedTask;
		internal bool FailStart;
		internal bool FailStop;

		/// <inheritdoc />
		public override Task StartAsync( CancellationToken cancellationToken = default )
		{
			calls.Add( $"{name}.start" );
			return FailStart ? Task.FromException( new InvalidOperationException( "start failed" ) ) : Task.CompletedTask;
		}

		/// <inheritdoc />
		public override async Task StopAsync()
		{
			calls.Add( $"{name}.stop" );
			await StopWait;
			if ( FailStop ) throw new InvalidOperationException( "stop failed" );
		}

		/// <inheritdoc />
		protected override ValueTask DisposeAsyncCore()
		{
			calls.Add( $"{name}.dispose" );
			return ValueTask.CompletedTask;
		}
	}

	/// <summary>
	/// Release the static messaging connection even if an assertion fails.
	/// </summary>
	[TestCleanup]
	public Task Cleanup() => Messaging.Shutdown();

	private sealed class MessagingTransport : HttpMessageHandler
	{
		internal int Requests;
		internal HttpStatusCode Status = HttpStatusCode.OK;

		protected override Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken token )
		{
			Assert.AreEqual( HttpMethod.Post, request.Method );
			Assert.AreEqual( "/sbox/account/messaging/refresh/1", request.RequestUri.AbsolutePath );
			var json = $$"""{"MessagingEndpoint":"wss://example.invalid/connection/{{++Requests}}"}""";
			return Task.FromResult( new HttpResponseMessage( Status )
			{
				RequestMessage = request,
				Content = new StringContent( json, System.Text.Encoding.UTF8, "application/json" )
			} );
		}
	}

	/// <summary>Exercise the SDK callback through Refit and the engine's response serializer.</summary>
	[TestMethod]
	public async Task OnlyFirstConnectionUsesLoginUrl()
	{
		using var transport = new MessagingTransport();
		using var client = new HttpClient( transport ) { BaseAddress = new Uri( "https://example.invalid/sbox" ) };
		var settings = new RefitSettings { ContentSerializer = new CustomJsonContentSerializer() };
		var account = RestService.For<ServiceApi.IAccountApi>( client, settings );
		var credential = Messaging.CreateCredential( "wss://example.invalid/login", account );

		Assert.AreEqual( "/login", (await credential.GetClientAccessUriAsync()).AbsolutePath );
		Assert.AreEqual( 0, transport.Requests );
		Assert.AreEqual( "/connection/1", (await credential.GetClientAccessUriAsync()).AbsolutePath );
		Assert.AreEqual( "/connection/2", (await credential.GetClientAccessUriAsync()).AbsolutePath );

		await Assert.ThrowsExceptionAsync<OperationCanceledException>( () =>
			credential.GetClientAccessUriAsync( new CancellationToken( canceled: true ) ).AsTask() );
		Assert.AreEqual( 2, transport.Requests );

		transport.Status = HttpStatusCode.ServiceUnavailable;
		await Assert.ThrowsExceptionAsync<ApiException>( () => credential.GetClientAccessUriAsync().AsTask() );
		transport.Status = HttpStatusCode.OK;
		Assert.AreEqual( "/connection/4", (await credential.GetClientAccessUriAsync()).AbsolutePath );
	}

	/// <summary>
	/// The startup observer logs the cause of a delayed failure without exposing the signed endpoint.
	/// </summary>
	[TestMethod]
	public async Task MessagingStartupObserverLogsOnlyCauseType()
	{
		var startup = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
		var observation = Api.ObserveMessagingStartup( startup.Task );
		Assert.IsFalse( observation.IsCompleted );

		var warnings = new List<LogEvent>();
		void OnEmitted( LogEvent entry )
		{
			if ( entry.Level == LogLevel.Warn && entry.Message.StartsWith( "Messaging connection failed", StringComparison.Ordinal ) )
				warnings.Add( entry );
		}

		Logging.OnEmitted += OnEmitted;
		try
		{
			var cause = new IOException( "wss://example.invalid/?access_token=synthetic" );
			startup.SetException( new WebSocketException( "Connection failed", cause ) );
			await observation.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		}
		finally
		{
			Logging.OnEmitted -= OnEmitted;
		}

		Assert.AreEqual( 1, warnings.Count );
		Assert.AreEqual( "Messaging connection failed (IOException).", warnings[0].Message );
		Assert.IsNull( warnings[0].Exception );
	}

	/// <summary>
	/// Shutdown waits for replacement, and replacement waits for the old connection to stop.
	/// </summary>
	[TestMethod]
	public async Task ReplacementAndShutdownAreSerialized()
	{
		var calls = new List<string>();
		var stop = new TaskCompletionSource();
		await Messaging.Initialize( new Client( "first", calls ) { StopWait = stop.Task } );
		var replacement = Messaging.Initialize( new Client( "second", calls ) );
		var shutdown = Messaging.Shutdown();

		try
		{
			CollectionAssert.AreEqual( new[] { "first.start", "first.stop" }, calls );
			Assert.IsFalse( replacement.IsCompleted );
			Assert.IsFalse( shutdown.IsCompleted );
		}
		finally
		{
			stop.TrySetResult();
			await Task.WhenAll( replacement, shutdown ).WaitAsync( TimeSpan.FromSeconds( 5 ) );
		}

		CollectionAssert.AreEqual( new[]
		{
			"first.start", "first.stop", "first.dispose", "second.start", "second.stop", "second.dispose"
		}, calls );
	}

	/// <summary>
	/// A failed connection is disposed and does not prevent the next login from connecting.
	/// </summary>
	[TestMethod]
	public async Task FailedStartDisposesConnectionAndAllowsRetry()
	{
		var calls = new List<string>();
		await Assert.ThrowsExceptionAsync<InvalidOperationException>( () =>
			Messaging.Initialize( new Client( "failed", calls ) { FailStart = true } ) );
		await Messaging.Initialize( new Client( "retry", calls ) );
		await Messaging.Shutdown();

		CollectionAssert.AreEqual( new[]
		{
			"failed.start", "failed.dispose", "retry.start", "retry.stop", "retry.dispose"
		}, calls );
	}

	/// <summary>
	/// A stop failure still disposes both the old connection and the unused replacement.
	/// </summary>
	[TestMethod]
	public async Task FailedStopDisposesConnectionsAndAllowsRetry()
	{
		var calls = new List<string>();
		await Messaging.Initialize( new Client( "first", calls ) { FailStop = true } );
		await Assert.ThrowsExceptionAsync<InvalidOperationException>( () =>
			Messaging.Initialize( new Client( "unused", calls ) ) );
		await Messaging.Initialize( new Client( "retry", calls ) );
		await Messaging.Shutdown();

		CollectionAssert.AreEqual( new[]
		{
			"first.start", "first.stop", "first.dispose", "unused.dispose", "retry.start", "retry.stop", "retry.dispose"
		}, calls );
	}
}
