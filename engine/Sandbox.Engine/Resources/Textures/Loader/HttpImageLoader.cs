using Microsoft.Extensions.Caching.Memory;
using Sandbox.Engine;
using System.IO;
using System.Net.Http;
using System.Threading;

namespace Sandbox.TextureLoader;

internal static class ImageUrl
{
	/// <summary>
	/// Caches raw downloaded bytes on a sliding window, so repeated loads
	/// don't re-download while keeping VRAM free when textures aren't in use.
	/// </summary>
	static readonly MemoryCache _byteCache = new( new MemoryCacheOptions() );

	internal static bool IsAppropriate( string url )
	{
		// Every texture load asks this. Uri.TryCreate allocates a UriFormatException for each local path it rejects
		if ( !url.StartsWith( "http://", StringComparison.OrdinalIgnoreCase ) && !url.StartsWith( "https://", StringComparison.OrdinalIgnoreCase ) )
			return false;

		return Uri.TryCreate( url, UriKind.Absolute, out _ );
	}

	internal static Texture Load( string filename, bool warnOnMissing, bool compress = false )
	{
		try
		{
			var placeholder = Texture.Create( 1, 1 ).WithName( "httpimg-placeholder" ).WithData( new byte[4] { 0, 0, 0, 0 } ).Finish();
			_ = placeholder.ReplacementAsync( LoadFromUrl( filename, compress ) );
			return placeholder;
		}
		catch ( System.Exception e )
		{
			Log.Warning( $"Couldn't Load from Url {filename} ({e.Message})" );
			return null;
		}
	}

	static HttpClient HttpClient;

	internal static async Task<Texture> LoadFromUrl( string url, bool compress = false, CancellationToken ct = default )
	{
		HttpClient ??= new HttpClient();

		try
		{
			if ( !_byteCache.TryGetValue( url, out byte[] bytes ) )
			{
				bytes = await Http.RequestBytesAsync( url, cancellationToken: ct );
				if ( ct.IsCancellationRequested ) return default;

				_byteCache.Set( url, bytes, new MemoryCacheEntryOptions()
					.SetSlidingExpiration( TimeSpan.FromMinutes( 10 ) ) );
			}

			Texture texture = null;
			// decode in a thread
			await Task.Run( () =>
			{
				using var ms = new MemoryStream( bytes );
				texture = Image.Load( ms, url, compress );
			}, ct );

			return texture;
		}
		catch ( OperationCanceledException )
		{
			return default;
		}
		catch ( System.Security.Authentication.AuthenticationException )
		{
			Log.Warning( $"AuthenticationException when downloading {url}" );
		}
		catch ( HttpRequestException e )
		{
			Log.Warning( e, $"HttpRequestException when downloading {url}" );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Exception when downloading {url}" );
		}

		return default;
	}
}
