using Microsoft.Extensions.Caching.Memory;
using Sandbox.UI;
using System.Net.Http;
using System.Threading;

namespace Sandbox;

internal static partial class Api
{
	public static Guid SessionId { get; private set; }

	internal static void Init()
	{
		if ( Application.IsStandalone )
			return;

		using var timing = ProfileScope.Open( "Api.Init" );

#pragma warning disable CA2000 // Dispose objects before losing scope
		// Backend/HttpClient will take over ownership/disposal of this handler
		Sandbox.Backend.Initialize( new CachingHandler() );
#pragma warning restore CA2000 // Dispose objects before losing scope

		Activity.RunStarted();

		// Warm up session-wide service caches in the background. Disk copies (if any) get
		// applied first so the menu has data immediately even if the backend is slow/down.
		_ = Sandbox.Services.PackageType.LoadAsync();
	}

	internal static void Shutdown()
	{
		if ( Application.IsStandalone )
			return;

		var timer = FastTimer.StartNew();

		Activity.ReportRun();
		Task.WaitAll( Events.Shutdown(), Stats.Shutdown(), Activity.Shutdown() );

		if ( timer.ElapsedSeconds > 0.5f )
		{
			Log.Info( $"Api Flush took {timer.ElapsedSeconds:0.00}s" );
		}
	}

	internal static object GetConfig()
	{
		return new
		{
			Editor = Application.IsEditor,
			ScreenWidth = Screen.Size.x,
			ScreenHeight = Screen.Size.y,
			Version = Application.Version,
			VersionDate = Application.VersionDate,
			VR = Application.IsVR,

			// Try to incldue any convars that could make a meaningful impact on performance

			FpsMax = ConVarSystem.GetInt( "fps_max", 0, true ),
			MSAA = Sandbox.Engine.Settings.RenderSettings.Instance.AntiAliasQuality.ToEngine(),
			VolumeFogDepth = ConVarSystem.GetInt( "volume_fog_depth", 0, true ),
			AoQuality = AmbientOcclusion.UserQuality,
			AoResolution = AmbientOcclusion.UserResolution,
			AoDenoisePasses = AmbientOcclusion.UserDenoisePasses,
			ManagedSceneRenderer = Rendering.ManagedSceneRendering.Enabled,
			Application.ExceptionCount,

			// Display mode, so presentation problems can be told apart by how the swapchain was set up
			Sandbox.Engine.Settings.RenderSettings.Instance.VSync,
			Sandbox.Engine.Settings.RenderSettings.Instance.Fullscreen,
			Sandbox.Engine.Settings.RenderSettings.Instance.Borderless
		};
	}
}

internal class CachingHandler : DelegatingHandler
{
	private readonly MemoryCache _cache;

	public CachingHandler()
	{
		var options = new MemoryCacheOptions();

		_cache = new MemoryCache( options );
		InnerHandler = new BackendAuthenticationHandler( new BackendHttpHandler(),
			() => new( AccountInformation.Session, AccountInformation.SteamId ), AccountInformation.Update );
	}

	protected override async Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken cancellationToken )
	{
		// Mutable snapshots such as jam nominations need a fresh response after a vote.
		if ( request.Method != HttpMethod.Get || request.Headers.CacheControl?.NoCache == true )
		{
			return await base.SendAsync( request, cancellationToken );
		}

		var cacheKey = request.RequestUri.ToString();

		if ( _cache.TryGetValue( cacheKey, out byte[] cachedContent ) )
		{
			return new HttpResponseMessage( System.Net.HttpStatusCode.OK )
			{
				Content = new ByteArrayContent( cachedContent )
			};
		}

		{
			var response = await base.SendAsync( request, cancellationToken );

			// Not 202 Accepted and the like - those mean ask again, and the cached copy would come back as a 200
			if ( response.StatusCode == System.Net.HttpStatusCode.OK )
			{
				// Kept as bytes, decoding to a string goes through the process-wide encoding providers
				var content = await response.Content.ReadAsByteArrayAsync();
				_cache.Set( cacheKey, content, TimeSpan.FromMinutes( 1 ) );

				return new HttpResponseMessage( System.Net.HttpStatusCode.OK )
				{
					Content = new ByteArrayContent( content )
				};
			}

			return response;
		}
	}
}


class BackendHttpHandler : DelegatingHandler
{
	[ConVar( "backend_debug", ConVarFlags.Protected, Help = "Print backend queries" )]
	public static bool backend_debug { get; set; } = false;

	[System.Diagnostics.CodeAnalysis.SuppressMessage( "Reliability", "CA2000", Justification = "BackgroundHttpHandler owns and disposes the transport through DelegatingHandler." )]
	public BackendHttpHandler()
	{
		// default handler
		InnerHandler = new BackgroundHttpHandler( new HttpClientHandler()
		{
			AutomaticDecompression = Services.ServiceApi.ResponseCompression,

			// Skip revocation checks
			CheckCertificateRevocationList = false,

			// Log any SSL exceptions, but let them continue. People in very forign countries
			// regularly have problems due to having to use proxies etc
			ServerCertificateCustomValidationCallback = ( message, cert, chain, errors ) =>
			{
				if ( errors != System.Net.Security.SslPolicyErrors.None )
				{
					Log.Warning( $"SSL Error: {errors}" );
				}

				// allow even with the ssl error
				return true;
			}
		} );
	}

	protected override async Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken cancellationToken )
	{
		// Session headers must only ever reach our backend
		if ( request.RequestUri is not { Scheme: "https", Host: "public.facepunch.com" } )
			throw new InvalidOperationException( $"Backend request to {request.RequestUri} is not allowed" );

		var url = request.RequestUri.ToString();

		var eventRecord = new Api.Events.EventRecord( "BackendRequest" );
		eventRecord.SetValue( "url", url );
		eventRecord.SetValue( "method", request.Method.ToString() );
		using var timer = eventRecord.ScopeTimer( "ms" );

		if ( backend_debug )
		{
			Log.Info( $"[Api] [{request.Method}] {url}" );
		}

		var lookup = request.Options.TryGetValue( new HttpRequestOptionsKey<Refit.RestMethodInfo>( Refit.HttpRequestMessageOptions.RestMethodInfo ), out var method )
			&& method.HostingType == typeof( Services.ServiceApi.IPackageApi ) && method.Name == nameof( Services.ServiceApi.IPackageApi.Get );

		int tries = 0;
		HttpResponseMessage response;
		AddHeaders( request );

		while ( true )
		{
			tries++;
			response = null;
			var delay = TimeSpan.FromMilliseconds( (lookup ? Random.Shared.Next( 500, 1000 ) : 500) * tries );
			try
			{
				if ( lookup )
				{
					using var attempt = CancellationTokenSource.CreateLinkedTokenSource( cancellationToken );
					attempt.CancelAfter( TimeSpan.FromSeconds( 8 ) );
					response = await base.SendAsync( request, attempt.Token );

					// Refit may read the body without a token, including on an error response.
					await response.Content.LoadIntoBufferAsync( attempt.Token );
				}
				else
				{
					response = await base.SendAsync( request, cancellationToken );
				}

				if ( backend_debug ) Log.Info( $"[Api] Response: [{response.StatusCode}]" );

				var retry = (int)response.StatusCode >= 500 || (lookup && (int)response.StatusCode is 408 or 429);
				if ( !retry || tries >= (lookup ? 3 : 6) ) break;
				if ( lookup && response.Headers.RetryAfter is { } retryAfter )
				{
					var wait = retryAfter.Delta ?? retryAfter.Date - DateTimeOffset.UtcNow;
					if ( wait > TimeSpan.FromSeconds( 10 ) ) break;
					if ( wait > delay ) delay = wait.Value;
				}
			}
			catch ( Exception e )
			{
				if ( !lookup || cancellationToken.IsCancellationRequested || tries >= 3 || e is not (HttpRequestException or OperationCanceledException or System.IO.IOException) )
				{
					response?.Dispose();
					throw;
				}
				Log.Warning( $"Retrying {url} after attempt {tries}: {e.Message}" );
			}

			response?.Dispose();
			await Task.Delay( delay, cancellationToken );
		}

		if ( response.StatusCode == System.Net.HttpStatusCode.BadRequest )
		{
			eventRecord.SetValue( "message", await response.Content.ReadAsStringAsync( cancellationToken ) );
		}

		eventRecord.SetValue( "status", (int)response.StatusCode );
		eventRecord.SetValue( "tries", (int)tries );

		//
		// don't record event/batch api calls, because then we'll create another event!
		//
		if ( !url.Contains( "event/batch" ) && !Application.IsDedicatedServer )
		{
			eventRecord.Submit();
		}

		return response;

	}

	private void AddHeaders( HttpRequestMessage request )
	{
		//
		// Just for fun and diagnostics
		//
		if ( !request.Headers.Contains( "X-Api-Version" ) )
		{
			request.Headers.Add( "Api-Version", "v3" );
			request.Headers.Add( "X-Api-Version", "25" );
			request.Headers.Add( "X-Engine-Version", $"{Sandbox.Engine.Protocol.Api}" );
			request.Headers.Add( "X-Network-Version", $"{Sandbox.Engine.Protocol.Network}" );
			request.Headers.Add( "X-Session", Api.LaunchGuid );
			request.Headers.Add( "X-Framework", System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription );
			request.Headers.Add( "User-Agent", $"Sandbox/1.0 ({System.Runtime.InteropServices.RuntimeInformation.OSDescription}, {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture})" );
		}
	}
}
