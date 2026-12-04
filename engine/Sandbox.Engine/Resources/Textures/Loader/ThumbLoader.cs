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
			using var local = await Task.Run( cache.LoadLooseBitmap, ct );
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
				var loader = MountUtility.FindLoader( filename );
				if ( loader is null ) return;

				// check to see if there's a pre-generated thumb in the mount, compiled when the mount was built and named by a hash of its path
				var thumbHash = loader.RelativePath.Replace( '\\', '/' ).ToLowerInvariant().Md5()[..16];
				if ( loader.Mount.ThumbsFileSystem is { } fs && fs.FileExists( $"{thumbHash}.vtex_c" ) )
				{
					var compiled = await Texture.LoadAsync( $"{loader.Mount.Ident}/thumbs/{thumbHash}.vtex", false );
					if ( ct.IsCancellationRequested ) return;

					placeholder.CopyFrom( compiled );
					return;
				}

				if ( loader.Type == ResourceType.PrefabFile )
				{
					if ( await Mounting.Directory.TryLoadAsync( filename ) is not PrefabFile prefab || ct.IsCancellationRequested ) return;
					using var icon = await prefab.LoadThumbnailAsync( prefab.GetMetadata( "PreviewModel" ) );
					if ( icon is not null && !ct.IsCancellationRequested ) placeholder.CopyFrom( icon );
					return;
				}

				// Map previews are baked by mount_generatethumb.
				if ( loader.Type != ResourceType.Model ) return;

				var t = MountUtility.GetPreviewTexture( loader );
				if ( !t.IsValid() ) return;

				while ( !t.IsLoaded )
					await Task.Delay( 10, ct );

				placeholder.CopyFrom( t );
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
				await RenderAsync( resource, placeholder, cache, ct );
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

	internal static async Task<bool> RenderAsync( Resource resource, Texture target, ThumbnailCache cache, CancellationToken ct = default, bool rebuild = false )
	{
		if ( !resource.IsValid() ) return false;

		for ( int attempt = 0; attempt < 3; attempt++ )
		{
			if ( ct.IsCancellationRequested ) return false;

			bool incomplete;
			Bitmap rendered;
			using ( var probe = Rendering.SceneRenderer.BeginNonBlockingBitmapRender() )
			{
				rendered = resource.RenderThumbnail( new() { Width = 512, Height = 512, IsRuntime = true, IsRebuild = rebuild } );
				incomplete = probe.Incomplete;
			}

			using ( rendered )
			{
				if ( rendered is null ) return false;

				using var thumbnail = rendered.Resize( 256, 256 );
				if ( target.IsValid() )
				{
					using var generated = thumbnail.ToTexture();
					target.CopyFrom( generated );
				}

				if ( !incomplete )
				{
					cache.Save( thumbnail );
					return true;
				}

				if ( attempt == 2 ) return true;
			}

			await Rendering.SceneRenderer.WaitForPendingShadersAsync( ct );
		}

		return false;
	}

	internal static bool Render( Resource resource, Texture target, ThumbnailCache cache, bool rebuild = false )
	{
		if ( !resource.IsValid() ) return false;

		using var rendered = resource.RenderThumbnail( new() { Width = 512, Height = 512, IsRuntime = true, IsRebuild = rebuild } );
		if ( rendered is null ) return false;

		using var thumbnail = rendered.Resize( 256, 256 );
		if ( target.IsValid() )
		{
			using var generated = thumbnail.ToTexture();
			target.CopyFrom( generated );
		}

		cache.Save( thumbnail );
		return true;
	}

	internal static bool IsPackage( string path )
	{
		if ( path.Contains( '/' ) || path.Contains( '\\' ) || path.Count( c => c == '.' ) != 1 ) return false;
		return !FileSystem.Mounted.FileExists( path ) && !FileSystem.Mounted.FileExists( $"{path}_c" ) && Package.TryParseIdentParts( path, out _ );
	}
}
