using Sandbox.Tasks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace NetworkTests;

[TestClass, DoNotParallelize]
public class ServerPackagesTests
{
	static readonly FieldInfo Downloads = typeof( ServerPackages ).GetField( "Downloads", BindingFlags.Static | BindingFlags.NonPublic );

	sealed class Transport( Func<int, HttpResponseMessage> respond ) : HttpMessageHandler
	{
		internal int Requests;
		protected override async Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken token )
		{
			var response = respond( ++Requests );
			response.RequestMessage = request;
			await Task.Yield();
			return response;
		}
	}

	static BackendHttpHandler Handler( Transport transport )
	{
		var handler = new BackendHttpHandler();
		handler.InnerHandler.Dispose();
		handler.InnerHandler = transport;
		return handler;
	}

	[TestMethod]
	public void SizingLargeJoinLimitsConcurrentLookups()
	{
		var previous = Backend.Package;
		var visible = LoadingScreen.IsVisible;
		var property = typeof( Backend ).GetProperty( nameof( Backend.Package ) );
		using var transport = new Transport( _ => new() { Content = new StringContent( "null", System.Text.Encoding.UTF8, "application/json" ) } );
		using var client = new HttpClient( transport ) { BaseAddress = new Uri( "https://fixture.invalid" ) };
		try
		{
			LoadingScreen.IsVisible = true;
			property.SetValue( null, Refit.RestService.For<Sandbox.Services.ServiceApi.IPackageApi>( client ) );
			AsyncPump.RunSynchronously( async () =>
			{
				var names = Enumerable.Range( 0, 1840 ).Select( i => $"test.sizing{i}" ).ToArray();
				var sizing = LoadingScreen.ReserveDownloads( names );
				Assert.AreEqual( 16, transport.Requests );
				await sizing;
				Assert.AreEqual( names.Length, transport.Requests );
			} );
		}
		finally
		{
			property.SetValue( null, previous );
			LoadingScreen.IsVisible = visible;
		}
	}

	sealed class StalledBody : HttpContent
	{
		protected override Task SerializeToStreamAsync( System.IO.Stream stream, System.Net.TransportContext context )
			=> throw new InvalidOperationException( "Missing cancellation token" );

		protected override Task SerializeToStreamAsync( System.IO.Stream stream, System.Net.TransportContext context, CancellationToken token )
			=> Task.Delay( Timeout.Infinite, token );

		protected override bool TryComputeLength( out long length )
		{
			length = 0;
			return false;
		}
	}

	[TestMethod]
	public void RateLimitBodyHonorsMetadataTimeout()
	{
		AsyncPump.RunSynchronously( async () =>
		{
			using var transport = new Transport( _ => new( System.Net.HttpStatusCode.TooManyRequests ) { Content = new StalledBody() } );
			using var handler = Handler( transport );
			using var client = new HttpClient( handler ) { BaseAddress = new Uri( "https://public.facepunch.com/sbox" ) };
			var api = Refit.RestService.For<Sandbox.Services.ServiceApi.IPackageApi>( client );
			using var timeout = new CancellationTokenSource( 200 );
			try
			{
				await api.Get( "test.retry", timeout.Token ).WaitAsync( TimeSpan.FromSeconds( 3 ) );
				Assert.Fail( "Expected a cancelled response read" );
			}
			catch ( OperationCanceledException ) when ( timeout.IsCancellationRequested ) { }
		} );
	}

	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 3 )]
	public void MetadataRetriesStopAtSuccessOrThreeAttempts( int failures )
	{
		AsyncPump.RunSynchronously( async () =>
		{
			using var transport = new Transport( attempt => attempt switch
			{
				1 => throw new HttpRequestException( "HTTP/2 connection closed" ),
				_ when attempt <= failures => new( System.Net.HttpStatusCode.ServiceUnavailable ),
				_ => new( System.Net.HttpStatusCode.OK ) { Content = new StringContent( "{}" ) }
			} );
			using var handler = Handler( transport );
			using var client = new HttpClient( handler ) { BaseAddress = new Uri( "https://public.facepunch.com/sbox" ) };
			var api = Refit.RestService.For<Sandbox.Services.ServiceApi.IPackageApi>( client );
			try
			{
				Assert.IsNotNull( await api.Get( "test.retry" ) );
				Assert.AreEqual( 1, failures );
			}
			catch ( Refit.ApiException e ) when ( failures == 3 && e.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable ) { }

			Assert.AreEqual( Math.Min( failures + 1, 3 ), transport.Requests );
		} );
	}

	[TestMethod]
	[DataRow( "failure" )]
	[DataRow( "cancel" )]
	public void JoinStopsWithoutStartingQueuedPackages( string reason )
	{
		var previous = ServerPackages.Current;
		var previousDownloads = Downloads.GetValue( null );
		var packages = new ServerPackages();
		try
		{
			Assert.IsFalse( LoadingScreen.IsVisible, "This test only exercises the install queue" );
			var downloads = (IDictionary<string, ServerPackages.PackageDownload>)Downloads.GetValue( null );
			for ( int i = 0; i < 8; i++ )
			{
				var ident = $"test.pending{i}";
				downloads[ident] = new() { ident = ident, IsDownloading = true };
				packages.StringTable.Set( ident, new ServerPackages.PackageInfo { ResourcesReady = true } );
			}
			for ( int i = 8; i < 1840; i++ )
				packages.StringTable.Set( $"test.queued{i}", new ServerPackages.PackageInfo { ResourcesReady = true } );

			AsyncPump.RunSynchronously( async () =>
			{
				using var cancel = new CancellationTokenSource();
				var install = packages.InstallAll( cancel.Token );
				Assert.IsFalse( install.IsCompleted );
				if ( reason == "failure" )
				{
					downloads["test.pending0"].IsErrored = true;
					downloads["test.pending0"].IsDownloading = false;
				}
				if ( reason == "cancel" ) cancel.Cancel();

				Assert.IsFalse( await install.WaitAsync( TimeSpan.FromSeconds( 3 ) ) );
				Assert.AreEqual( 8, downloads.Count, "A queued package started after failure or cancellation" );
			} );
		}
		finally
		{
			packages.Clear();
			Downloads.SetValue( null, previousDownloads );
			typeof( ServerPackages ).GetProperty( nameof( ServerPackages.Current ) ).SetValue( null, previous );
		}
	}

	/// <summary>
	/// Clearing server packages cancels pending installs.
	/// </summary>
	[TestMethod]
	public void ClearCancelsPendingInstalls()
	{
		var previous = ServerPackages.Current;
		var previousDownloads = Downloads.GetValue( null );

		try
		{
			var packages = new ServerPackages();
			((IDictionary<string, ServerPackages.PackageDownload>)Downloads.GetValue( null ))["test.pending"] = new() { IsDownloading = true };

			AsyncPump.RunSynchronously( async () =>
			{
				var install = ServerPackages.DownloadAndMount( "test.pending" ).AsTask();
				packages.Clear();
				Assert.IsNull( await install );
			} );
		}
		finally
		{
			Downloads.SetValue( null, previousDownloads );
			typeof( ServerPackages ).GetProperty( nameof( ServerPackages.Current ) ).SetValue( null, previous );
		}
	}
}
