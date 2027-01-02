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

	// When an asset's files were written, by which a render knows they changed while it ran
	static (DateTime Source, DateTime Compiled) Written( Asset asset )
	{
		static DateTime Time( string path ) => string.IsNullOrEmpty( path ) ? default : File.GetLastWriteTimeUtc( path );
		return (Time( asset.AbsolutePath ), Time( asset.AbsoluteCompiledPath ));
	}

	static async Task RenderThumbnailAsync( Asset asset )
	{
		// Not right now: this can be called while something's painting
		await Task.Yield();

		string savedPath = null;
		var written = Written( asset );
		try
		{
			using ( EditorUtility.DisableTextureStreaming() )
			{
				await asset.CacheAsync();
			}

			// What was compiled reloads when its watcher hears of it, and until then this would draw the version before.
			// Not for long: watchers can be held up by things that have nothing to do with it.
			for ( RealTimeSince waited = 0; FileWatch.HasPendingChanges && waited < 1.0f; ) await Task.Delay( 10 );
			written = Written( asset );

			var pix = await RenderAssetThumb( asset );
			if ( written == Written( asset ) && pix != null && pix != asset.AssetType?.Icon256 )
			{
				asset.CachedThumbnail = pix;

				var fullPath = GetThumbnailFile( asset, true );

				// Publish and preview readers should only see a complete PNG.
				await Task.Run( () =>
				{
					var temporary = fullPath + ".tmp";
					if ( !pix.SavePng( temporary ) ) throw new IOException( $"Couldn't save thumbnail {fullPath}" );
					File.Move( temporary, fullPath, overwrite: true );
				} );
				savedPath = fullPath;

				// Panels keep the texture they loaded
				if ( Texture.Find( $"thumb:{asset.Path}" ) is { IsLoaded: true } shown )
				{
					using var bitmap = await Task.Run( () => Bitmap.CreateFromBytes( File.ReadAllBytes( fullPath ) ) );
					using var texture = bitmap.ToTexture();
					shown.CopyFrom( texture );
				}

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

			// Requests made while it rendered were ignored, so one for a newer version has to be made again
			if ( written != Written( asset ) )
			{
				QueueThumbBuild( asset );
			}
			else if ( requestedFiles.Remove( asset, out var request ) )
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

		return null;
	}
}
