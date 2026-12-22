using Sandbox.Mounting;
using System.Threading;

namespace Sandbox.TextureLoader;

/// <summary>Scene-backed preview generation, used only by hosts with the full engine.</summary>
internal static partial class ThumbLoader
{
	static async Task LoadMountedResourceCoreAsync( BaseGameMount mount, string filename, Texture placeholder, ThumbnailCache cache, CancellationToken ct )
	{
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
	}

	static async Task LoadResourceCoreAsync( string filename, Texture placeholder, ThumbnailCache cache, CancellationToken ct )
	{
		var resource = await ResourceLibrary.LoadAsync<Resource>( filename );
		if ( !ct.IsCancellationRequested )
			await RenderAsync( resource, placeholder, cache, cancellation: ct );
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

}
