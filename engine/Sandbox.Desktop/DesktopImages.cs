using SkiaSharp;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Web;

namespace Sandbox;

/// <summary>File and web images for desktop panels. Resource previews use their baked thumbnail images.</summary>
internal sealed class DesktopImages( BaseFileSystem files, CancellationToken cancellation ) : IDisposable
{
	readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds( 20 ), MaxResponseContentBufferSize = 32 * 1024 * 1024 };
	readonly SemaphoreSlim downloadSlots = new( 4, 4 );
	readonly object downloadLifetime = new();
	int downloadUsers;
	readonly ConditionalWeakTable<BaseFileSystem, Dictionary<string, WeakReference<Texture>>> images = new();
	readonly Dictionary<string, WeakReference<Texture>> named = new( StringComparer.OrdinalIgnoreCase );
	volatile bool disposed;

	internal void Install()
	{
		TextureServices.FileSystem = () => files;
		TextureServices.CancellationToken = () => cancellation;
		TextureServices.IsShuttingDown = () => disposed;
		TextureServices.Load = Load;
		TextureServices.TryLoad = Load;
		TextureServices.Find = Find;
		TextureServices.LoadResource = ( id, warn ) => Load( files, id.Path, warn );
		TextureServices.LoadCompiled = ( path, _ ) => Load( files, path, true );
		ResourceServices.RegisterWeak = resource =>
		{
			if ( resource is Texture texture && !string.IsNullOrEmpty( texture.ResourcePath ) )
				lock ( named )
					if ( !disposed ) named[texture.ResourcePath] = new( texture );
		};
	}

	Texture Find( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		lock ( named )
			return !disposed && named.TryGetValue( path, out var weak ) && weak.TryGetTarget( out var texture ) && texture.IsValid ? texture : null;
	}

	Texture Load( BaseFileSystem filesystem, string path, bool warn )
	{
		if ( disposed || cancellation.IsCancellationRequested || string.IsNullOrWhiteSpace( path ) ) return null;
		filesystem ??= files;
		var cache = images.GetOrCreateValue( filesystem );
		lock ( cache )
		{
			if ( cache.TryGetValue( path, out var weak ) && weak.TryGetTarget( out var existing ) && existing.IsValid ) return existing;
			try
			{
				Texture texture;
				if ( Uri.TryCreate( path, UriKind.Absolute, out var uri ) && uri.Scheme is "https" or "http" )
				{
					texture = Transparent();
					_ = Complete( texture, Download( uri ), path, warn );
				}
				else if ( path.StartsWith( "data:image/", StringComparison.OrdinalIgnoreCase ) )
				{
					var comma = path.IndexOf( ',' );
					if ( comma < 0 ) return null;
					var header = path[..comma];
					var content = path[(comma + 1)..];
					var bytes = header.EndsWith( ";base64", StringComparison.OrdinalIgnoreCase ) ? Convert.FromBase64String( content ) : System.Text.Encoding.UTF8.GetBytes( Uri.UnescapeDataString( content ) );
					texture = header.Contains( "svg+xml", StringComparison.OrdinalIgnoreCase ) ? Texture.RenderSvg( System.Text.Encoding.UTF8.GetString( bytes ), null, null, null ) : Decode( bytes );
				}
				else if ( path.StartsWith( "thumb:", StringComparison.OrdinalIgnoreCase ) )
				{
					var resource = path[6..].Replace( '\\', '/' );
					if ( resource.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) resource = resource[..^2];
					var thumbnail = resource + "_c.t.png";
					texture = filesystem.FileExists( thumbnail ) ? Decode( filesystem.ReadAllBytes( thumbnail ).ToArray() ) : Transparent();
				}
				else
				{
					var parts = path.Split( '?', 2 );
					var file = parts[0].Replace( '\\', '/' ).TrimStart( '/' );
					if ( !filesystem.FileExists( file ) )
					{
						if ( warn ) Log.Warning( $"Desktop image not found: {path}" );
						return null;
					}
					if ( file.EndsWith( ".svg", StringComparison.OrdinalIgnoreCase ) )
					{
						var query = HttpUtility.ParseQueryString( parts.Length > 1 ? parts[1] : "" );
						int? width = int.TryParse( query["w"], out var w ) ? w : null;
						int? height = int.TryParse( query["h"], out var h ) ? h : null;
						Color? color = query["color"] is { } tint ? Color.Parse( tint ) : null;
						texture = Texture.RenderSvg( filesystem.ReadAllText( file ), width, height, color );
					}
					else texture = Decode( filesystem.ReadAllBytes( file ).ToArray() );
				}
				if ( texture is null ) return null;
				cache[path] = new( texture );
				return texture;
			}
			catch ( Exception error ) when ( error is not OutOfMemoryException )
			{
				if ( warn ) Log.Warning( error, $"Couldn't load desktop image {path}" );
				return null;
			}
		}
	}

	static Texture Transparent() => Texture.Create( 1, 1 ).WithData( new byte[4] ).Finish();

	async Task<Texture> Download( Uri uri )
	{
		cancellation.ThrowIfCancellationRequested();
		lock ( downloadLifetime )
		{
			ObjectDisposedException.ThrowIf( disposed, this );
			downloadUsers++;
		}
		var acquired = false;
		try
		{
			await downloadSlots.WaitAsync( cancellation ).ConfigureAwait( false );
			acquired = true;
			var bytes = await http.GetByteArrayAsync( uri, cancellation ).ConfigureAwait( false );
			cancellation.ThrowIfCancellationRequested();
			await GameTask.MainThread( cancellation );
			cancellation.ThrowIfCancellationRequested();
			return Decode( bytes );
		}
		finally
		{
			if ( acquired ) downloadSlots.Release();
			lock ( downloadLifetime )
			{
				downloadUsers--;
				if ( disposed && downloadUsers == 0 ) downloadSlots.Dispose();
			}
		}
	}

	static Texture Decode( byte[] bytes )
	{
		using var data = SKData.CreateCopy( bytes );
		var codec = SKCodec.Create( data );
		try
		{
			if ( codec is null )
			{
				using var other = Bitmap.CreateFromBytes( bytes );
				return other?.ToTexture( mips: false );
			}
			if ( codec.FrameCount > 1 )
			{
				var animation = new Texture.Animation( codec );
				codec = null;
				var bitmap = animation.Bitmap;
				var texture = Texture.Create( bitmap.Width, bitmap.Height ).WithData( bitmap.GetPixels(), bitmap.ByteCount ).Finish();
				texture.IsAnimated = true;
				animation.Texture = new( texture );
				lock ( Texture.Animations ) Texture.Animations.Add( animation );
				return texture;
			}
			var info = new SKImageInfo( codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul );
			using var decoded = SKBitmap.Decode( codec, info );
			return decoded is null ? null : Texture.Create( decoded.Width, decoded.Height ).WithData( decoded.GetPixels(), decoded.ByteCount ).Finish();
		}
		finally { codec?.Dispose(); }
	}

	static async Task Complete( Texture placeholder, Task<Texture> loading, string path, bool warn )
	{
		try { await placeholder.ReplacementAsync( loading ); }
		catch ( OperationCanceledException ) { }
		catch ( Exception error ) { if ( warn ) Log.Warning( error, $"Couldn't download desktop image {path}" ); }
		finally
		{
			// ReplacementAsync also completes the texture's separate readiness promise. CSS callers keep the texture
			// without awaiting it; observe that promise here while leaving LoadAsync callers the original failure.
			var ready = placeholder.WhenLoaded();
			if ( ready.IsFaulted ) _ = ready.Exception;
		}
	}

	internal void Tick()
	{
		// This host draws on one thread. Decode changed animation frames there too, so an upload cannot race playback.
		lock ( Texture.Animations )
		{
			for ( var i = Texture.Animations.Count - 1; i >= 0; i-- )
			{
				var animation = Texture.Animations[i];
				if ( !animation.Texture.TryGetTarget( out var texture ) || !texture.IsValid )
				{
					Texture.Animations.RemoveAt( i );
					animation.Dispose();
				}
				else if ( texture.LastUsed <= 2 ) animation.Update( texture );
			}
		}
	}

	public void Dispose()
	{
		lock ( downloadLifetime )
		{
			if ( disposed ) return;
			disposed = true;
			if ( downloadUsers == 0 ) downloadSlots.Dispose();
		}
		http.Dispose();
		lock ( Texture.Animations )
		{
			foreach ( var animation in Texture.Animations ) animation.Dispose();
			Texture.Animations.Clear();
		}
		lock ( named ) named.Clear();
	}
}
