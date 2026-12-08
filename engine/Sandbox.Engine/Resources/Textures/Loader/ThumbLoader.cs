using Sandbox.Engine;
using Sandbox.Mounting;
using System.Threading;

namespace Sandbox.TextureLoader;

/// <summary>
/// Loads runtime resource previews for <c>thumb:</c> texture requests.
/// </summary>
internal static class ThumbLoader
{
	internal static bool IsAppropriate( string url )
	{
		return url.StartsWith( "thumb:" );
	}

	internal static Texture Load( string filename )
	{
		try
		{
			var placeholder = Texture.Create( 1, 1 )
				.WithName( "thumb" )
				.WithData( new byte[4] { 0, 0, 0, 0 } )
				.Finish();

			placeholder.IsLoaded = false;

			_ = LoadIntoTexture( filename, placeholder, GlobalContext.Current.CancellationTokenSource?.Token ?? default );

			return placeholder;
		}
		catch ( System.Exception e )
		{
			Log.Warning( $"Couldn't Load Thumb {filename} ({e.Message})" );
			return null;
		}
	}

	internal static async Task LoadIntoTexture( string url, Texture placeholder, CancellationToken ct = default )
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
				var mount = Mounting.Directory.Get( ident );
				if ( mount?.IsMounted != true ) return;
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

				if ( !await mount.PrepareAsync() || ct.IsCancellationRequested ) return;
				var loader = mount.GetByPath( filename );
				if ( loader is null ) return;

				if ( loader.Type == ResourceType.PrefabFile )
				{
					if ( await Mounting.Directory.TryLoadAsync( filename ) is not PrefabFile prefab || ct.IsCancellationRequested ) return;
					using var icon = await prefab.LoadThumbnailAsync( prefab.GetMetadata( "PreviewModel" ) );
					if ( icon is not null && !ct.IsCancellationRequested ) placeholder.CopyFrom( icon );
					return;
				}

				// Map previews are baked by mount_generatethumb.
				if ( loader.Type != ResourceType.Model ) return;

				// Use the shared render budget directly, preserving shader retries and only caching complete captures.
				var (modelIcon, complete) = await Model.RenderSpawnIconProbeAsync( loader.Path, cancellation: ct );
				using ( modelIcon )
				{
					if ( modelIcon is null || ct.IsCancellationRequested ) return;

					using ( var texture = modelIcon.ToTexture() )
						placeholder.CopyFrom( texture );

					if ( complete ) await cache.SaveAsync( modelIcon );
				}
				return;
			}

			//
			// if it looks like a package, try to load the thumb from there
			//
			if ( IsPackage( filename ) )
			{
				var packageInfo = await Package.FetchAsync( filename, true );
				if ( packageInfo == null || ct.IsCancellationRequested ) return;

				var thumb = await ImageUrl.LoadFromUrl( packageInfo.Thumb, ct );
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

			var resource = await ResourceLibrary.LoadAsync<Resource>( filename );
			if ( !ct.IsCancellationRequested )
				await RenderAsync( resource, placeholder, cache, cancellation: ct );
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

	internal static async Task<bool> RenderAsync( Resource resource, Texture target, ThumbnailCache cache, bool rebuild = false, CancellationToken cancellation = default )
	{
		if ( !resource.IsValid() ) return false;

		const int MaxAttempts = 16;
		for ( int attempt = 0; ; attempt++ )
		{
			if ( cancellation.IsCancellationRequested ) return false;

			var (thumbnail, incomplete) = await RenderAttemptAsync( resource, rebuild, cancellation );
			if ( thumbnail is null ) return false;

			var hasPending = Rendering.SceneRenderer.HasPendingShaderWork;
			using ( thumbnail )
			{
				if ( target.IsValid() )
				{
					using var generated = thumbnail.ToTexture();
					target.CopyFrom( generated );
				}

				if ( !incomplete )
				{
					await cache.SaveAsync( thumbnail );
					return true;
				}

				if ( attempt >= MaxAttempts - 1 || (!hasPending && attempt > 0) ) return true;
			}

			if ( hasPending )
			{
				await Rendering.SceneRenderer.WaitForPendingShadersAsync( cancellation );
				if ( Rendering.SceneRenderer.HasPendingShaderWork )
					await Task.Delay( Math.Min( 50 * (attempt + 1), 250 ), cancellation );
			}
		}
	}

	static async Task<(Bitmap Thumbnail, bool Incomplete)> RenderAttemptAsync( Resource resource, bool rebuild, CancellationToken cancellation )
	{
		if ( resource is Model model )
		{
			var thumbnail = new Bitmap( 256, 256 );
			bool incomplete;
			Task<bool> readback;
			try
			{
				(readback, incomplete) = await ThumbnailRenderQueue.Shared.RunAsync( () =>
				{
					using var probe = Rendering.SceneRenderer.BeginNonBlockingBitmapRender();
					var pending = SceneUtility.StartRenderModelBitmapAsync( model, thumbnail, renderSize: new( 512, 512 ), skipReadbackIfIncomplete: false, cancellation );
					return (pending, probe.Incomplete);
				}, cancellation );

				if ( !await readback )
				{
					thumbnail.Dispose();
					return (null, incomplete);
				}

				return (thumbnail, incomplete);
			}
			catch
			{
				thumbnail.Dispose();
				throw;
			}
		}

		if ( resource is PrefabFile prefab )
		{
			using var prefabProbe = Rendering.SceneRenderer.BeginNonBlockingBitmapRender();
			var prefabBitmap = await prefab.RenderThumbnailAsync( new() { Width = 256, Height = 256, IsRuntime = true, IsRebuild = rebuild }, renderSize: new( 512, 512 ), cancellation );
			return (prefabBitmap, prefabProbe.Incomplete);
		}

		var (rendered, otherIncomplete) = await ThumbnailRenderQueue.Shared.RunAsync( () =>
		{
			using var probe = Rendering.SceneRenderer.BeginNonBlockingBitmapRender();
			var bitmap = resource.IsValid()
				? resource.RenderThumbnail( new() { Width = 512, Height = 512, IsRuntime = true, IsRebuild = rebuild } ) : null;
			return (bitmap, probe.Incomplete);
		}, cancellation );

		using ( rendered )
		{
			if ( rendered is null ) return (null, otherIncomplete);
			return (await Task.Run( () => rendered.Resize( 256, 256 ), cancellation ), otherIncomplete);
		}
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
