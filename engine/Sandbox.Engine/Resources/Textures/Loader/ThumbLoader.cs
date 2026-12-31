using Sandbox.Engine;
using Sandbox.Mounting;
using System.Threading;

namespace Sandbox.TextureLoader;

/// <summary>
/// Loads runtime resource previews for <c>thumb:</c> texture requests.
/// </summary>
internal static partial class ThumbLoader
{
	internal static bool IsAppropriate( string url )
	{
		return url.StartsWith( "thumb:" );
	}

	internal static Texture Load( string filename, bool compress = false )
	{
		try
		{
			var placeholder = Texture.Create( 1, 1 )
				.WithName( "thumb" )
				.WithData( new byte[4] { 0, 0, 0, 0 } )
				.Finish();

			placeholder.IsLoaded = false;

			_ = LoadIntoTexture( filename, placeholder, compress, GlobalContext.Current.CancellationTokenSource?.Token ?? default );

			return placeholder;
		}
		catch ( System.Exception e )
		{
			Log.Warning( $"Couldn't Load Thumb {filename} ({e.Message})" );
			return null;
		}
	}

	internal static async Task LoadIntoTexture( string url, Texture placeholder, bool compress = false, CancellationToken ct = default )
	{
		try
		{
			var filename = Resource.FixPath( url["thumb:".Length..] );

			var cache = new ThumbnailCache( filename );
			using var local = await Task.Run( () => filename.StartsWith( "mount:" ) ? cache.LoadBitmap() : cache.LoadLooseBitmap(), ct );
			if ( ct.IsCancellationRequested ) return;

			if ( local is not null )
			{
				using var texture = local.ToTexture();
				placeholder.CopyFrom( texture );
				return;
			}

			//
			// if it's from a mount then get it from the mount system
			//
			if ( filename.StartsWith( "mount:" ) )
			{
				// Shipped thumbnails are named by path. Reading one must not index the game first.
				if ( !MountUtility.TryParse( filename, out var ident ) ) return;
				var mount = await Mounting.Directory.GetAsync( ident );
				if ( mount?.IsMounted != true || ct.IsCancellationRequested ) return;
				if ( GetShippedThumbnailPath( mount, filename ) is { } thumbnailFile )
				{
					using var compiled = await LoadCompiledThumbAsync( mount.ThumbsFileSystem, thumbnailFile, ct );
					if ( ct.IsCancellationRequested ) return;

					if ( compiled.IsValid() )
					{
						placeholder.CopyFrom( compiled );
						return;
					}
				}

				await LoadMountedResourceAsync( mount, filename, placeholder, cache, ct );
				return;
			}

			//
			// if it looks like a package, try to load the thumb from there
			//
			if ( IsPackage( filename ) )
			{
				var packageInfo = await Package.FetchAsync( filename, true );
				if ( packageInfo == null || ct.IsCancellationRequested ) return;

				var thumb = await ImageUrl.LoadFromUrl( packageInfo.Thumb, compress, ct );
				if ( thumb == null || ct.IsCancellationRequested )
				{
					thumb?.Dispose();
					return;
				}

				placeholder.CopyFrom( thumb );
				thumb.Dispose();
				return;
			}

			if ( ct.IsCancellationRequested ) return;

			var imagePath = $"{filename}_c.t.png";
			if ( FileSystem.Mounted.FileExists( imagePath ) )
			{
				using var bitmap = Bitmap.CreateFromBytes( await FileSystem.Mounted.ReadAllBytesAsync( imagePath ) );
				if ( ct.IsCancellationRequested ) return;

				using var texture = bitmap.ToTexture();
				placeholder.CopyFrom( texture );
				return;
			}

			using var cached = await Task.Run( cache.LoadBakedBitmap, ct );
			if ( ct.IsCancellationRequested ) return;

			if ( cached is not null )
			{
				using var texture = cached.ToTexture();
				placeholder.CopyFrom( texture );
				return;
			}

			if ( IToolsDll.Current is { } tools )
			{
				using var thumbnail = await tools.LoadTextureThumbnailAsync( filename, ct );
				if ( ct.IsCancellationRequested ) return;
				if ( thumbnail is not null )
				{
					using var texture = thumbnail.ToTexture();
					placeholder.CopyFrom( texture );
					return;
				}
			}

			await LoadResourceAsync( filename, placeholder, cache, ct );
		}
		catch ( Exception error )
		{
			placeholder.FailLoading( error );
			throw;
		}
		finally
		{
			placeholder.IsLoaded = true;
		}
	}

	/// <summary>
	/// The shipped thumbnail file name inside <see cref="BaseGameMount.ThumbsFileSystem"/>, found from the resource path
	/// without constructing a mount index.
	/// </summary>
	internal static string GetShippedThumbnailPath( BaseGameMount mount, string resourcePath )
	{
		var path = Resource.FixPath( resourcePath );
		if ( !MountUtility.TryParse( path, out var ident ) || !string.Equals( ident, mount.Ident, StringComparison.OrdinalIgnoreCase ) ) return null;
		var relativePath = path[(9 + ident.Length)..];
		var hash = relativePath.ToLowerInvariant().Md5()[..16];
		var file = $"{hash}.vtex_c";
		return mount.ThumbsFileSystem?.FileExists( file ) == true ? file : null;
	}

	// Keep the feature check outside the async state machines: each continuation is a separate
	// entry point to NativeAOT's reachability analysis.
	static Task LoadMountedResourceAsync( BaseGameMount mount, string filename, Texture placeholder, ThumbnailCache cache, CancellationToken ct )
	{
		if ( Application.IsStandalonePanelBuild || Application.IsManagedOnly ) return Task.CompletedTask;
		return LoadMountedResourceCoreAsync( mount, filename, placeholder, cache, ct );
	}

	static Task LoadResourceAsync( string filename, Texture placeholder, ThumbnailCache cache, CancellationToken ct )
	{
		if ( Application.IsStandalonePanelBuild || Application.IsManagedOnly ) return Task.CompletedTask;
		return LoadResourceCoreAsync( filename, placeholder, cache, ct );
	}

	internal static bool IsPackage( string path )
	{
		if ( path.Contains( '/' ) || path.Contains( '\\' ) || path.Count( c => c == '.' ) != 1 ) return false;
		return !FileSystem.Mounted.FileExists( path ) && !FileSystem.Mounted.FileExists( $"{path}_c" ) && Package.TryParseIdentParts( path, out _ );
	}

	internal static async Task<Texture> LoadCompiledThumbAsync( BaseFileSystem fs, string path, CancellationToken ct = default )
	{
		if ( fs is null ) return null;
		var decoded = await Task.Run( () => ReadCompiledThumb( fs, path ), ct );
		if ( decoded is null || ct.IsCancellationRequested ) return null;

		return Texture.Create( decoded.Value.Width, decoded.Value.Height, decoded.Value.Format )
			.WithStaticUsage()
			.WithMips( decoded.Value.Mips )
			.WithData( decoded.Value.Data )
			.Finish();
	}

	static (int Width, int Height, int Mips, ImageFormat Format, byte[] Data)? ReadCompiledThumb( BaseFileSystem fs, string path )
	{
		try
		{
			var bytes = fs.ReadAllBytes( path ).ToArray();
			var file = Borealis.Source2.Materials.TextureFile.Read( bytes );
			if ( file.Dimension != Borealis.Vulkan.TextureDimension.Texture2D || file.Width <= 0 || file.Height <= 0 || file.Mips <= 0 )
				return null;

			var format = BorealisVulkanRenderBackend.ImageFormatOf( file.Format );
			if ( format is null ) return null;

			int total = 0;
			for ( int mip = file.Mips - 1; mip >= 0; mip-- )
				total += file.Mip( mip ).Length;

			if ( total <= 0 ) return null;

			// Source 2 and Texture.Create expect full mip chains smallest-mip first.
			var data = new byte[total];
			int offset = 0;
			for ( int mip = file.Mips - 1; mip >= 0; mip-- )
			{
				var src = file.Mip( mip );
				src.CopyTo( data.AsSpan( offset ) );
				offset += src.Length;
			}

			return (file.Width, file.Height, file.Mips, format.Value, data);
		}
		catch ( Exception e ) when ( e is System.IO.IOException or System.IO.InvalidDataException or NotSupportedException )
		{
			Log.Warning( $"Couldn't read compiled thumb {path}: {e.Message}" );
			return null;
		}
	}
}
