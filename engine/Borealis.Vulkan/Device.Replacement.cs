namespace Borealis.Vulkan;

/// <summary>
/// Batch image replacements at frame boundaries after draining the GPU. Texture and view handles, bindless slots and
/// persistent sets continue to reference the live texture.
/// </summary>
public sealed unsafe partial class Device
{
	/// <summary>Frames a replacement waits for others to join it, so that one wait for the GPU swaps many images.</summary>
	public int ReplaceAfterFrames { get; set; } = 16;

	/// <summary>
	/// Minimum seconds to batch replacements in addition to <see cref="ReplaceAfterFrames"/>. Zero disables the time
	/// limit.
	/// </summary>
	public double ReplaceAfterSeconds { get; set; }

	/// <summary>Bytes of new images waiting that make them due at once, as video memory holds the old and the new until then.</summary>
	public long ReplaceAfterBytes { get; set; } = 128L << 20;

	/// <summary>Textures given new images so far, and waits for the GPU they took.</summary>
	public long TexturesReplaced { get; private set; }

	/// <inheritdoc cref="TexturesReplaced"/>
	public long ReplacementWaits { get; private set; }

	// Store both image sizes with each replacement so removing it can update accounting without looking up either image.
	readonly Dictionary<TextureHandle, (TextureHandle Image, long ImageBytes, long LiveBytes)> replacements = new();
	readonly List<(TextureHandle Live, TextureHandle Image)> replacing = new();

	// What decides whether a waiting replacement may still be swapped in (ReplaceWhile's publish), by texture, and those it held back
	readonly Dictionary<TextureHandle, Func<bool>> replacementChecks = new();
	readonly HashSet<TextureHandle> withheld = new();
	ulong replaceSince;
	long replaceSinceTicks;
	long replaceBytes, replacedBytes;
	bool replaceNow;

	/// <summary>Device-local bytes occupied by replacement images awaiting publication.</summary>
	public long ReplacingBytes
	{
		get
		{
			lock ( replacements ) return replaceBytes;
		}
	}

	/// <summary>Device-local bytes occupied by images that pending replacements will retire.</summary>
	public long ReplacedBytes
	{
		get
		{
			lock ( replacements ) return replacedBytes;
		}
	}

	/// <summary>Whether <paramref name="texture"/> is waiting for a new image (<see cref="Replace"/>).</summary>
	public bool IsReplacing( TextureHandle texture )
	{
		lock ( replacements ) return replacements.ContainsKey( texture );
	}

	/// <summary>
	/// Transfer ownership of <paramref name="image"/> to replace <paramref name="texture"/> at a later frame boundary.
	/// Submit all writes before the swap. The old image retires after the swap, and a newer request supersedes a pending one.
	/// The replacement must match format, dimension, layer count, samples and usage. Its size and mip count may change if existing views still fit.
	/// </summary>
	public void Replace( TextureHandle texture, TextureHandle image ) => ReplaceWhile( texture, image, null );

	/// <summary>
	/// The frame thread checks <paramref name="publish"/> under the replacements lock before publishing.
	/// A pending replacement can be withdrawn, superseded by a newer request, or discarded when its target is destroyed.
	/// </summary>
	public void ReplaceWhile( TextureHandle texture, TextureHandle image, Func<bool> publish )
	{
		ref var live = ref Get( texture );
		ref var next = ref Get( image );
		if ( texture == image || live.External || next.External || live.Pinned || next.Pinned ) throw new ArgumentException( "Neither texture can be a swap chain image or the device's own" );
		if ( live.Info.Format != next.Info.Format || live.Info.Dimension != next.Info.Dimension || live.Info.Layers != next.Info.Layers || live.Info.Samples != next.Info.Samples || live.Info.Usage != next.Info.Usage )
		{
			throw new ArgumentException( $"{next.Info.Name} can't take {live.Info.Name}'s place: its format, dimension, layers, samples or usage differ" );
		}

		var bytes = VideoBytes( next.Memory );
		var leaving = VideoBytes( live.Memory );
		(TextureHandle Image, long ImageBytes, long LiveBytes) superseded;
		var had = false;
		lock ( replacements )
		{
			had = replacements.Remove( texture, out superseded );
			if ( had ) replaceBytes -= superseded.ImageBytes;
			else
			{
				if ( replacements.Count == 0 ) (replaceSince, replaceSinceTicks) = (FrameNumber, System.Diagnostics.Stopwatch.GetTimestamp());
				replacedBytes += leaving;
			}

			replacements[texture] = (image, bytes, had ? superseded.LiveBytes : leaving);
			replaceBytes += bytes;
			if ( publish is not null ) replacementChecks[texture] = publish;
			else replacementChecks.Remove( texture );
		}

		if ( had ) Destroy( superseded.Image );
	}

	// A texture destroyed with a replacement waiting (its memory, live): the replacement's forgotten, and its image, which
	// the caller destroys, returned
	TextureHandle CancelReplacement( TextureHandle texture )
	{
		lock ( replacements )
		{
			if ( replacements.Count == 0 || !replacements.Remove( texture, out var waiting ) ) return default;
			replacementChecks.Remove( texture );
			replaceBytes -= waiting.ImageBytes;
			replacedBytes -= waiting.LiveBytes;
			return waiting.Image;
		}
	}

	/// <summary>Whether <paramref name="image"/> is the new image waiting for <paramref name="texture"/> (<see cref="Replace"/>).</summary>
	public bool IsReplacingWith( TextureHandle texture, TextureHandle image )
	{
		lock ( replacements ) return replacements.TryGetValue( texture, out var waiting ) && waiting.Image == image;
	}

	/// <summary>
	/// Destroy <paramref name="image"/> if it is still the pending replacement for <paramref name="texture"/>. Returns
	/// true only if the pending image was withdrawn.
	/// </summary>
	public bool Withdraw( TextureHandle texture, TextureHandle image )
	{
		lock ( replacements )
		{
			if ( replacements.Count == 0 || !replacements.TryGetValue( texture, out var waiting ) || waiting.Image != image ) return false;
			replacements.Remove( texture );
			replacementChecks.Remove( texture );
			replaceBytes -= waiting.ImageBytes;
			replacedBytes -= waiting.LiveBytes;
		}

		Destroy( image );
		return true;
	}

	bool Withheld( TextureHandle texture ) => replacementChecks.Count > 0 && replacementChecks.TryGetValue( texture, out var publish ) && !publish();

	/// <summary>Have every waiting replacement swapped in by the next <see cref="BeginFrame"/>: video memory ran short.</summary>
	public void ReplaceSoon()
	{
		lock ( replacements ) replaceNow = replacements.Count > 0;
	}

	/// <summary>Whether replacements waiting <paramref name="frames"/> frames and <paramref name="seconds"/> seconds are due by both limits.</summary>
	internal static bool ReplacementsDue( ulong frames, double seconds, int afterFrames, double afterSeconds ) => frames >= (ulong)Math.Max( afterFrames, 0 ) && seconds >= afterSeconds;

	/// <summary>Apply due replacements at the frame boundary once recording stops and the GPU drains.</summary>
	void ApplyReplacements()
	{
		lock ( replacements )
		{
			if ( replacements.Count == 0 ) return;
			if ( !replaceNow && replaceBytes < ReplaceAfterBytes && !ReplacementsDue( FrameNumber - replaceSince, System.Diagnostics.Stopwatch.GetElapsedTime( replaceSinceTicks ).TotalSeconds, ReplaceAfterFrames, ReplaceAfterSeconds ) ) return;

			// Skip the GPU wait if every replacement is withheld.
			var any = false;
			foreach ( var (live, _) in replacements ) any |= !Withheld( live );
			if ( !any ) return;
		}

		if ( IsLost || !TryBeginMove() ) return;
		try
		{
			// Keep both images if the GPU cannot confirm it finished reading the old bindings.
			Flush();
			if ( !WaitSubmitted( QueueWaitReason.Replacement ) ) return;
			ReplacementWaits++;

			// Prepare all views under the lock so a failed view leaves the batch pending.
			lock ( replacements )
			{
				foreach ( var (live, waiting) in replacements )
				{
					if ( Withheld( live ) ) withheld.Add( live );
					else if ( Textures.IsAlive( live.Index, live.Generation ) ) takingImageOf[live] = waiting.Image;
				}

				MakeViewsAhead();
				foreach ( var (live, waiting) in replacements )
				{
					if ( !withheld.Contains( live ) ) replacing.Add( (live, waiting.Image) );
				}

				if ( withheld.Count == 0 )
				{
					replacements.Clear();
					replacementChecks.Clear();
					replaceBytes = 0;
					replacedBytes = 0;
					replaceNow = false;
				}
				else
				{
					foreach ( var (live, _) in replacing )
					{
						replacements.Remove( live, out var waiting );
						replaceBytes -= waiting.ImageBytes;
						replacedBytes -= waiting.LiveBytes;
						replacementChecks.Remove( live );
					}

					withheld.Clear();
				}
			}

			foreach ( var (live, image) in replacing )
			{
				// Destroyed meanwhile: its new image goes with it
				if ( !Textures.IsAlive( live.Index, live.Generation ) ) continue;
				SwapImages( live, image );
				movedTextures.Add( live );
				TexturesReplaced++;
			}

			if ( movedTextures.Count > 0 ) Breadcrumb( "replacement images swap in, textures:", movedTextures.Count );
			PutViewsIn();
			if ( movedTextures.Count > 0 )
			{
				RelocatedBindings += RewriteSets( new TexturesIn( movedTextures, movedViews ) );
			}

			// The replacement handles own the old images, which retire with this frame.
			foreach ( var (_, image) in replacing ) Destroy( image );
			foreach ( var view in oldViews ) DestroyViewLater( view );
		}
		finally
		{
			DestroyViewsAhead();
			takingImageOf.Clear();
			replacing.Clear();
			movedTextures.Clear();
			movedViews.Clear();
			oldViews.Clear();
			EndMove();
		}
	}

	/// <summary>
	/// Exchange the images, memory, views and layouts of two textures, and point <paramref name="live"/>'s bindless slots at
	/// the new views. The other keeps its own slots (they go with it), which hold the views it had before.
	/// </summary>
	void SwapImages( TextureHandle live, TextureHandle image )
	{
		ref var kept = ref Get( live );
		ref var other = ref Get( image );
		(kept.Image, other.Image) = (other.Image, kept.Image);
		(kept.Memory, other.Memory) = (other.Memory, kept.Memory);
		(kept.Info, other.Info) = (other.Info, kept.Info);
		(kept.View, other.View) = (other.View, kept.View);
		(kept.SrgbView, other.SrgbView) = (other.SrgbView, kept.SrgbView);
		(kept.StorageView, other.StorageView) = (other.StorageView, kept.StorageView);
		(kept.Attachments, other.Attachments) = (other.Attachments, kept.Attachments);
		(kept.Layouts, other.Layouts) = (other.Layouts, kept.Layouts);
		Allocator.SetOwner( kept.Memory, OwnerOf( live ) );
		Allocator.SetOwner( other.Memory, OwnerOf( image ) );

		if ( kept.BindlessIndex >= 0 ) Bindless.SetTexture( kept.BindlessIndex, kept.View, kept.SrgbView );
		if ( kept.StorageIndex >= 0 ) Bindless.SetStorage( kept.StorageIndex, kept.StorageView );
	}
}
