using Native;
using System;
using System.IO;

namespace Editor;

static class AssetThumbnail
{
	internal static string GetThumbnailFile( Asset asset, bool createDirectory )
	{
		bool isCloud = asset.AbsolutePath.Contains( ".sbox/cloud/" );
		var cacheFolder = $"/{(isCloud ? "thumbnails/.cloud" : "thumbnails")}/{System.IO.Path.GetDirectoryName( asset.Path )}";
		cacheFolder = cacheFolder.Replace( ":", "" );

		var cacheName = $"{cacheFolder}/{System.IO.Path.GetFileName( asset.Path )}.png";
		var fullPath = FileSystem.ProjectTemporary.GetFullPath( cacheName );

		if ( createDirectory )
			FileSystem.ProjectTemporary.CreateDirectory( cacheFolder );

		return fullPath;
	}

	internal static QPixmap GetAssetThumb( uint assetId )
	{
		var asset = AssetSystem.Get( assetId );
		return GetAssetThumb( asset )?.ptr ?? default;
	}

	internal static Pixmap GetAssetThumb( Asset asset, bool generateIfNotInCache = true )
	{
		ArgumentNullException.ThrowIfNull( asset, nameof( asset ) );

		if ( asset.HasCachedThumbnail )
		{
			return asset.CachedThumbnail;
		}

		var fullPath = GetThumbnailFile( asset, false );
		if ( System.IO.File.Exists( fullPath ) )
		{
			asset.CachedThumbnail = Pixmap.FromFile( fullPath );
			if ( asset.CachedThumbnail is not null ) return asset.CachedThumbnail;
		}

		if ( asset.AssetType != null )
		{
			asset.CachedThumbnail = asset.AssetType.Icon256;
		}

		if ( generateIfNotInCache )
		{
			// start an async render
			QueueThumbBuild( asset );
		}

		return asset.CachedThumbnail;
	}

	internal static void RefreshThumbnail( uint assetId )
	{
		var asset = AssetSystem.Get( assetId );
		if ( asset is null ) return;
		RenderQueue.RemoveAll( x => x == asset );
		RenderQueue.Insert( 0, asset );
	}

	static List<Asset> RenderQueue = new();
	static Asset rendering;
	static readonly Dictionary<Asset, TaskCompletionSource<string>> requestedFiles = new();

	/// <summary>
	/// Gets the cached PNG or waits for the editor's render queue to create it.
	/// A file-list preview can check the cache without scheduling a render.
	/// </summary>
	internal static Task<string> GetThumbnailFileAsync( Asset asset, bool generateIfMissing )
	{
		var path = GetThumbnailFile( asset, false );
		if ( File.Exists( path ) ) return Task.FromResult( path );
		if ( !generateIfMissing ) return Task.FromResult<string>( null );

		if ( !requestedFiles.TryGetValue( asset, out var request ) )
		{
			request = new( TaskCreationOptions.RunContinuationsAsynchronously );
			requestedFiles.Add( asset, request );
			QueueThumbBuild( asset );
		}

		return request.Task;
	}

	internal static void DequeueThumbBuild( Asset asset )
	{
		// Scrolling an asset out of view can cancel a browser request, but a publisher still needs its file.
		if ( asset == rendering || requestedFiles.ContainsKey( asset ) ) return;

		RenderQueue.RemoveAll( x => x == asset );
	}

	internal static void QueueThumbBuild( Asset asset, bool add = true )
	{
		if ( asset == rendering )
			return;

		if ( RenderQueue.RemoveAll( x => x == asset ) == 0 && !add )
			return;

		RenderQueue.Add( asset );
	}

	internal static void Frame()
	{
		if ( rendering is not null || RenderQueue.Count == 0 ) return;

		rendering = RenderQueue[0];
		RenderQueue.RemoveAt( 0 );
		_ = RenderThumbnailAsync( rendering );
	}

	static async Task RenderThumbnailAsync( Asset asset )
	{
		//
		// We always yield when calling this, so it'll be called
		// in the next frame, instead of RIGHT NOW. This prevents
		// issues with Qt, where we'd end up with recursive paint
		// errors and crashes.
		//
		await Task.Yield();

		string savedPath = null;
		try
		{
			using ( EditorUtility.DisableTextureStreaming() )
			{
				await asset.CacheAsync();
			}

			var pix = await RenderAssetThumb( asset );
			if ( pix != null && pix != asset.AssetType?.Icon256 )
			{
				asset.CachedThumbnail = pix;

				if ( asset is NativeAsset nativeAsset )
				{
					IAssetPreviewSystem.OnThumbnailGenerated( nativeAsset.native, asset.CachedThumbnail.ptr );
				}

				var fullPath = GetThumbnailFile( asset, true );

				// Publish and preview readers should only see a complete PNG.
				await Task.Run( () =>
				{
					var temporary = fullPath + ".tmp";
					if ( !pix.SavePng( temporary ) ) throw new IOException( $"Couldn't save thumbnail {fullPath}" );
					File.Move( temporary, fullPath, overwrite: true );
				} );
				savedPath = fullPath;

				EditorEvent.RunInterface<AssetSystem.IEventListener>( x => x.OnAssetThumbGenerated( asset ) );
			}
		}
		catch ( System.Exception e )
		{
			Log.Warning( e, $"Exception when compiling thumbnail for {asset.Path}" );
		}
		finally
		{
			rendering = null;
			if ( requestedFiles.Remove( asset, out var request ) )
			{
				request.SetResult( savedPath );
			}

			asset.Uncache();
		}
	}

	internal static async Task<Pixmap> RenderAssetThumb( Asset asset )
	{
		ThreadSafe.AssertIsMainThread();

		//
		// The type would rather show its icon than anything we could render, so
		// leave the thumbnail unset and let the callers fall back to the icon
		//
		if ( asset.AssetType.PrefersIconThumbnail )
			return null;

		if ( asset.thumbnailOverride != null )
		{
			return asset.thumbnailOverride;
		}

		// A material's textures load when it's first drawn, and the thumbnail is saved right after
		using var wholeTextures = EditorUtility.DisableTextureStreaming();

		var methods = EditorTypeLibrary.GetMethodsWithAttribute<Asset.ThumbnailRendererAttribute>();

		foreach ( var t in methods.OrderByDescending( x => x.Attribute.Priority ) )
		{
			try
			{
				ThreadSafe.AssertIsMainThread();

				var pixmap = t.Method.InvokeWithReturn<Task<Bitmap>>( null, [asset] );
				if ( pixmap is null ) continue;

				ThreadSafe.AssertIsMainThread();

				var r = await pixmap;
				if ( r is null ) continue;

				ThreadSafe.AssertIsMainThread();

				return Pixmap.FromBitmap( r );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Exception when rendering thumb via {t.Method} ({e.Message})" );
			}
		}

		// Keep editor overrides and custom previews ahead of the resource's default thumbnail.
		{
			var resource = asset.LoadResource();
			using var bitmap = resource?.RenderThumbnail( new() { Width = 256, Height = 256 } );
			if ( bitmap != null )
			{
				return Pixmap.FromBitmap( bitmap );
			}
		}

		if ( asset.AssetType.IsGameResource )
			return null;

		var pix = new Pixmap( 256, 256 );

		if ( asset is NativeAsset nativeAsset )
		{
			if ( IAssetPreviewSystem.RenderAssetThumbnail( nativeAsset.native, pix.ptr ) )
			{
				return pix;
			}
		}

		return null;
	}
}
