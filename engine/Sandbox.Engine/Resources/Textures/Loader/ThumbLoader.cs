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
					using var compiled = await LoadCompiledThumbAsync( fs, $"{thumbHash}.vtex_c", ct );
					if ( ct.IsCancellationRequested || !compiled.IsValid() ) return;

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

	internal static async Task<Texture> LoadCompiledThumbAsync( BaseFileSystem fs, string path, CancellationToken ct = default )
	{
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

			var format = ImageFormatOf( file.Format );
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

	static ImageFormat? ImageFormatOf( Borealis.Vulkan.Format format ) => format switch
	{
		Borealis.Vulkan.Format.BC1Unorm => ImageFormat.DXT1,
		Borealis.Vulkan.Format.BC3Unorm => ImageFormat.DXT5,
		Borealis.Vulkan.Format.BC4Unorm => ImageFormat.ATI1N,
		Borealis.Vulkan.Format.BC5Unorm => ImageFormat.ATI2N,
		Borealis.Vulkan.Format.BC6HUfloat => ImageFormat.BC6H,
		Borealis.Vulkan.Format.BC7Unorm => ImageFormat.BC7,
		Borealis.Vulkan.Format.RGBA8Unorm => ImageFormat.RGBA8888,
		Borealis.Vulkan.Format.BGRA8Unorm => ImageFormat.BGRA8888,
		Borealis.Vulkan.Format.R8Unorm => ImageFormat.I8,
		Borealis.Vulkan.Format.RG8Unorm => ImageFormat.IA88,
		Borealis.Vulkan.Format.R16Unorm => ImageFormat.R16,
		Borealis.Vulkan.Format.RG16Unorm => ImageFormat.RG1616,
		Borealis.Vulkan.Format.RGBA16Unorm => ImageFormat.RGBA16161616,
		Borealis.Vulkan.Format.R16Float => ImageFormat.R16F,
		Borealis.Vulkan.Format.RG16Float => ImageFormat.RG1616F,
		Borealis.Vulkan.Format.RGBA16Float => ImageFormat.RGBA16161616F,
		Borealis.Vulkan.Format.R32Float => ImageFormat.R32F,
		Borealis.Vulkan.Format.RG32Float => ImageFormat.RG3232F,
		Borealis.Vulkan.Format.RGB32Float => ImageFormat.RGB323232F,
		Borealis.Vulkan.Format.RGBA32Float => ImageFormat.RGBA32323232F,
		_ => null,
	};
}
