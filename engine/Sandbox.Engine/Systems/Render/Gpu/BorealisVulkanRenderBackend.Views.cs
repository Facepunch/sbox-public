using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Engine textures made at run time as Borealis textures, for Borealis's draws to read.
/// </summary>
internal sealed partial class BorealisVulkanRenderBackend
{
	sealed class BorealisView
	{
		public TextureHandle Handle;
		public BackendTexture Texture;
	}

	readonly ConditionalWeakTable<Texture, BorealisView> borealisViews = new();

	// Acquire borealisViewsLock before textureOwners.
	readonly object borealisViewsLock = new();

	// View leases keep an image alive and tracked after the engine releases it. The textureOwners lock protects the lease counts.
	readonly Dictionary<TextureHandle, int> heldImages = new();
	readonly HashSet<TextureHandle> imagesOnlyViewsHold = new();
	readonly LeaseQueue leases = new();

	/// <summary>Resources queued for release when a view lease ends.</summary>
	readonly record struct EndedLease( TextureHandle Image, TextureViewHandle[] Views, Borealis.GpuTexture Held );

	/// <summary>Admission and closure share a lock so the shutdown drain sees every accepted lease.</summary>
	sealed class LeaseQueue
	{
		public readonly System.Collections.Concurrent.ConcurrentQueue<EndedLease> Ended = new();
		readonly Lock gate = new();
		volatile bool closed;

		public bool Closed => closed;

		public void Admit( in EndedLease ended )
		{
			lock ( gate )
			{
				if ( !closed ) Ended.Enqueue( ended );
			}
		}

		public void Close()
		{
			lock ( gate ) closed = true;
		}
	}

	/// <summary>A view's lease on its image, and on the views made over it for the view: ended once, by disposing the view or by its finalizer.</summary>
	sealed class ViewLease( TextureHandle image, Borealis.GpuTexture held, LeaseQueue queue ) : ITextureLease
	{
		readonly Lock gate = new();
		List<TextureViewHandle> views;
		bool done;

		public bool Closed => queue.Closed;

		public void Adopt( TextureViewHandle view )
		{
			lock ( gate )
			{
				if ( !done )
				{
					(views ??= new()).Add( view );
					return;
				}
			}

			queue.Admit( new EndedLease( default, [view], null ) );
		}

		public void Dispose()
		{
			if ( End() ) GC.SuppressFinalize( this );
		}

		~ViewLease() => End();

		bool End()
		{
			TextureViewHandle[] made;
			lock ( gate )
			{
				if ( done ) return false;
				done = true;
				made = views?.ToArray();
				views = null;
			}

			queue.Admit( new EndedLease( image, made, held ) );
			return true;
		}
	}

	/// <summary>Images the engine let go of that views still hold, for the tests.</summary>
	internal int ImagesOnlyViewsHold
	{
		get
		{
			lock ( textureOwners ) return imagesOnlyViewsHold.Count;
		}
	}

	/// <summary>The layout the recording last left <paramref name="image"/> in, for the tests.</summary>
	internal ImageLayout LayoutOfImage( TextureHandle image ) => context.LayoutOf( image );

	/// <summary>Whether the recording tracks <paramref name="image"/>'s layout, for the tests.</summary>
	internal bool TracksImage( TextureHandle image ) => context.Tracks( image );

	/// <summary>Leases views hold on <paramref name="image"/>, counted at the last frame, for the tests.</summary>
	internal int ViewLeasesOn( TextureHandle image )
	{
		lock ( textureOwners ) return heldImages.GetValueOrDefault( image );
	}

	/// <summary>
	/// Returns a leased view of the current backing, readable after the engine block finishes.
	/// Returns null after shutdown or if all four attempts to obtain a backing fail.
	/// </summary>
	internal Borealis.GpuTexture BorealisViewOf( Texture texture )
	{
		lock ( borealisViewsLock )
		{
			// Shutdown takes this lock before closing leases.
			if ( leases.Closed ) return null;

			var view = borealisViews.GetOrCreateValue( texture );
			for ( int attempt = 0; attempt < 4; attempt++ )
			{
				var handle = TextureOf( texture );

				// Look up and hold the material texture together so a concurrent change cannot substitute a different image.
				Borealis.GpuTexture held = null;
				StreamedTexture stream = null;
				if ( streamedImages.TryGetValue( handle, out var image ) )
					stream = image.Stream;
				if ( !textures.TryGetValue( texture, out _ ) && Texture.MaterialOrigins.TryGetValue( texture, out var origin ) && origin is Texture.MaterialOrigin o )
				{
					if ( services.HoldMaterialTexture( o.Material, o.Parameter, out var isHeld ) is not BackendTexture material ) continue;
					handle = material.Handle;
					stream = material.Stream;
					if ( isHeld ) held = material;
				}

				if ( view.Texture is { IsValid: true } && view.Handle == handle )
				{
					if ( held is not null ) services.ReleaseViewHold( held );
					return view.Texture;
				}

				// Take the lease under the release lock. If the backing disappeared since lookup, retry with the current
				// backing.
				ViewLease lease = null;
				lock ( textureOwners )
				{
#pragma warning disable CA2000 // The view's BackendTexture takes it (Lease) and disposes it
					if ( textureOwners.Contains( handle ) || imagesOnlyViewsHold.Contains( handle ) )
					{
						heldImages[handle] = heldImages.GetValueOrDefault( handle ) + 1;
						lease = new ViewLease( handle, held, leases );
					}
					else if ( gpu.IsAlive( handle ) ) lease = new ViewLease( default, held, leases );
#pragma warning restore CA2000
				}

				if ( lease is null )
				{
					if ( held is not null ) services.ReleaseViewHold( held );
					continue;
				}

				var info = gpu.InfoOf( handle );
				var desc = new Borealis.TextureDesc
				{
					Width = stream?.Texture.Width ?? info.Width,
					Height = stream?.Texture.Height ?? info.Height,
					Depth = info.Dimension == TextureDimension.Texture3D ? info.Depth : 1,
					Cube = info.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray,
					Format = Borealis.Gpu.Source2.Source2Formats.From( texture.ImageFormat ),
					Samples = Math.Max( info.Samples, 1 ),
					Mips = stream?.Mips ?? Math.Max( info.Mips, 1 ),
					RenderTarget = texture.IsRenderTarget,
				};

				view.Handle = handle;
				view.Texture = new BackendTexture( services, handle, desc, $"Engine texture {info.Width}x{info.Height}" ) { Layout = ImageLayout.ShaderRead, Dimension = info.Dimension, Stream = stream, Lease = lease };
				return view.Texture;
			}

			return null;
		}
	}

	readonly System.Collections.Concurrent.ConcurrentDictionary<TextureHandle, BackendTexture> streamedImages = new();

	void DestroyOwnedImage( TextureHandle handle )
	{
		context.Forget( handle );
		if ( streamedImages.TryRemove( handle, out var texture ) ) texture.Dispose();
		else gpu.Destroy( handle );
	}

	/// <summary>
	/// Releases an image under the textureOwners lock after its owner is removed. Returns true if destruction was immediate.
	/// </summary>
	bool LetGoOfImage( TextureHandle image )
	{
		if ( heldImages.ContainsKey( image ) )
		{
			if ( streamedImages.TryGetValue( image, out var owned ) && owned.Stream is { } stream ) stream.Detached = true;
			imagesOnlyViewsHold.Add( image );
			return false;
		}

		DestroyOwnedImage( image );
		return true;
	}

	void ReleaseLeaseResources( in EndedLease ended )
	{
		foreach ( var view in ended.Views ?? [] ) gpu.Destroy( view );
		if ( ended.Held is not null ) services.ReleaseViewHold( ended.Held );
	}

	/// <summary>
	/// Drains ended leases under the textureOwners lock. An unowned image survives until its last view is released.
	/// </summary>
	void EndViewHolds()
	{
		while ( leases.Ended.TryDequeue( out var ended ) )
		{
			ReleaseLeaseResources( ended );

			var image = ended.Image;
			if ( !image.IsValid || !heldImages.TryGetValue( image, out var holds ) ) continue;
			if ( holds > 1 )
			{
				heldImages[image] = holds - 1;
				continue;
			}

			heldImages.Remove( image );
			if ( !imagesOnlyViewsHold.Remove( image ) ) continue;
			DestroyOwnedImage( image );
		}
	}

	/// <summary>
	/// Closes admission before draining leases and destroying images. Both locks exclude new views during teardown.
	/// </summary>
	void CloseViews()
	{
		lock ( borealisViewsLock )
		{
			lock ( textureOwners )
			{
				leases.Close();
				foreach ( var handle in textureOwners )
				{
					DestroyOwnedImage( handle );
				}

				foreach ( var handle in imagesOnlyViewsHold )
				{
					DestroyOwnedImage( handle );
				}

				while ( leases.Ended.TryDequeue( out var ended ) )
				{
					ReleaseLeaseResources( ended );
				}

				textureOwners.Clear();
				imagesOnlyViewsHold.Clear();
				heldImages.Clear();
			}
		}
	}

	/// <summary>
	/// Drops the cached view after a backing is released. Call outside the textureOwners lock to preserve lock order.
	/// </summary>
	void ForgetView( Texture texture, TextureHandle image )
	{
		System.Diagnostics.Debug.Assert( !Monitor.IsEntered( textureOwners ), "borealisViewsLock is taken before textureOwners" );
		lock ( borealisViewsLock )
		{
			if ( borealisViews.TryGetValue( texture, out var view ) && view.Handle == image ) (view.Texture, view.Handle) = (null, default);
		}
	}
}
