using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Content;
using Borealis.Source2.Materials;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Backend;

/// <summary>
/// A streamed texture's state: the mips it holds, those its draws ask for, and the materials that name it. Its
/// <see cref="BackendTexture"/> keeps its identity while its image is swapped for one of more or fewer mips.
/// </summary>
internal sealed class StreamedTexture
{
	public StreamedTexture( BackendTexture texture, ContentFiles content, string path, TextureFile file )
	{
		Texture = texture;
		Content = content;
		Path = path;
		Mips = file.Mips;
		TailTop = file.TailTop;
		MaxSide = Math.Max( file.Width, file.Height );
		ResidentTop = file.TopMip;
		ResidentBytes = TextureStreamer.Bytes( file, file.TopMip );
		ResidentHash = file.ContentHash( file.TopMip );
		MipBytes = new long[file.Mips];
		Source = file.Source;
		for ( int mip = 0; mip < file.Mips; mip++ ) MipBytes[mip] = file.MipBytes( mip );
	}

	public BackendTexture Texture { get; }

	/// <summary>
	/// Content hash of the resident mip data, or zero if unknown. Only copy resident mips when their hash matches the newly
	/// read file.
	/// </summary>
	public long ResidentHash { get; set; }
	public ContentFiles Content { get; }

	// A runtime source is immutable over this stream's lifetime. Only the engine texture
	// owns its callback, so a callback capturing that texture cannot root its own backing.
	internal WeakReference<Func<int, int, TextureFile>> Reader;

	internal volatile bool SourceClosed;
	internal int ReaderFailures, SkipWindows;
	// A view can keep the image alive after its owner gives it up.
	internal volatile bool Detached;

	internal TextureFile ReadMip( int level ) => Reader is null
		? TextureStreamer.ReadMips( Content, Path, level )
		: ReadRange( level, level + 1 );

	internal TextureFile ReadRange( int top, int end )
	{
		if ( Detached || (SourceClosed && top < TailTop) ) return null;
		try
		{
			if ( Reader.TryGetTarget( out var read ) && read( top, Math.Min( end, Mips ) ) is { } file ) return file;
		}
		catch ( Exception e ) when ( e is IOException or InvalidDataException )
		{
			return null; // Retry at the next recheck.
		}
		catch ( ObjectDisposedException )
		{
			// No later retry can reopen this source. Keep the resident image usable.
		}
		SourceClosed = true;
		return null;
	}
	public string Path { get; }
	public int Mips { get; }
	public int TailTop { get; }
	public int MaxSide { get; }
	public long[] MipBytes { get; }

	/// <summary>
	/// The file its mips are read from, as its tail's read found it (null for a package's, or not found yet): its finer mips'
	/// reads go straight there. Set by the workers reading its builds.
	/// </summary>
	public string Source;

	/// <summary>The finest mip its image holds.</summary>
	public int ResidentTop { get; set; }

	/// <summary>Bytes of its image.</summary>
	public long ResidentBytes { get; set; }

	/// <summary>The finest mip asked for in this window and the last; <see cref="int.MaxValue"/> for none.</summary>
	public int Asked = int.MaxValue, AskedBefore = int.MaxValue;

	/// <summary>Kept at every mip whatever is asked: something that doesn't ask (<see cref="BackendDevice.LoadTexture"/>) uses it.</summary>
	public bool Pinned
	{
		get => Volatile.Read( ref pinned );
		set
		{
			// Set on any thread, often again while it's pinned: newly pinned, its streamer looks at it again at its next update
			var was = Volatile.Read( ref pinned );
			Volatile.Write( ref pinned, value );
			if ( value && !was ) Volatile.Read( ref Rechecks )?.Enqueue( this );
		}
	}

	bool pinned;

	/// <summary>Where it's queued to be looked at again when it's pinned: its streamer's, once added.</summary>
	internal ConcurrentQueue<StreamedTexture> Rechecks;

	/// <summary>In its streamer's set of textures that may want finer mips than they hold.</summary>
	internal bool Growable;

	/// <summary>Gone from its streamer: its texture was disposed.</summary>
	internal bool Forgotten;

	/// <summary>Asks for this texture alone (the engine's <c>Texture.MarkUsed</c>), made the first time one comes.</summary>
	public MaterialAsks Asks
	{
		get
		{
			if ( Volatile.Read( ref asks ) is { } made ) return made;
			Interlocked.CompareExchange( ref asks, new MaterialAsks { Textures = [this] }, null );
			return asks;
		}
	}

	MaterialAsks asks;

	/// <summary>The streamer's frame it was last asked for in.</summary>
	public uint LastAsked { get; set; }

	/// <summary>When it was last asked for (or added), in <see cref="System.Diagnostics.Stopwatch"/> ticks.</summary>
	public long LastAskedTime { get; set; }

	/// <summary>
	/// Stopwatch timestamp of the last need for the finest resident mip. Requests for coarser mips do not extend its idle
	/// timeout.
	/// </summary>
	public long LastNeededTime { get; set; }

	/// <summary>A build in flight for it, or null.</summary>
	public TextureStreamer.Build Building { get; set; }

	/// <summary>
	/// The coarsest mip a build couldn't read, or -1.
	/// </summary>
	public int Unreadable { get; set; } = -1;

	/// <summary>
	/// The file the build that set <see cref="Unreadable"/> read (null for a package's), and its length then (-1 for none):
	/// once its path is found elsewhere or that file's length changes (a download went on), its finer mips are tried again.
	/// </summary>
	internal string UnreadableFile;

	/// <inheritdoc cref="UnreadableFile"/>
	internal long UnreadableLength = -1;

	/// <summary>The finest mip a build may start from: what it wants, coarser than any it couldn't read.</summary>
	public int Reachable => SourceClosed || Detached ? ResidentTop : Math.Max( Wanted, Unreadable + 1 );

	/// <summary>The finest mip it wants: what was asked for lately, or its tail, no finer than <see cref="Coarsest"/>.</summary>
	public int Wanted => Pinned ? 0 : Math.Max( Math.Min( Math.Min( Asked, AskedBefore ), TailTop ), Coarsest );

	/// <summary>The finest mip it may hold unless it's pinned: the first no larger than its streamer's <see cref="TextureStreamer.MaxSide"/>.</summary>
	public int Coarsest;

	/// <summary>The first of its mips no larger than <paramref name="maxSide"/> (0 for any), at most its tail.</summary>
	public int CoarsestFor( int maxSide )
	{
		if ( maxSide <= 0 ) return 0;
		var top = 0;
		while ( top < TailTop && (MaxSide >> top) > maxSide ) top++;
		return top;
	}

	/// <summary>Bytes of an image of mips <paramref name="top"/> to the last.</summary>
	public long BytesFrom( int top )
	{
		long bytes = 0;
		for ( int mip = top; mip < Mips; mip++ ) bytes += MipBytes[mip];
		return bytes;
	}

	/// <summary>The coarsest mip a draw asking for <paramref name="size"/> texels needs (native's required texture size).</summary>
	public int TopFor( int size )
	{
		if ( size <= 0 ) return TailTop;
		var top = 0;
		while ( top < TailTop && (MaxSide >> (top + 1)) >= size ) top++;
		return top;
	}
}

/// <summary>Something that names textures in what it binds (a material), and is told when they go, so it binds defaults.</summary>
internal interface IStreamDependent
{
	/// <summary>A texture it names is gone: move its version on.</summary>
	void TexturesChanged();
}

/// <summary>
/// A material's asks: the largest texture size its draws asked for in a frame, and its streamed textures. Draws on any
/// thread ask; the streamer reads them at the start of the next frame.
/// </summary>
internal sealed class MaterialAsks
{
	long packed;
	StreamedTexture[] textures = [];

	/// <summary>The material's streamed textures.</summary>
	public StreamedTexture[] Textures
	{
		get => Volatile.Read( ref textures );
		set => Volatile.Write( ref textures, value ?? [] );
	}

	/// <summary>The size asked for in the last frame asked in.</summary>
	public int Size => (int)(uint)Volatile.Read( ref packed );

	/// <summary>Ask for <paramref name="size"/> texels this frame; the first ask of a frame queues it.</summary>
	public void Ask( TextureStreamer streamer, int size )
	{
		if ( Volatile.Read( ref textures ).Length == 0 ) return;

		var frame = streamer.Frame;
		while ( true )
		{
			var old = Volatile.Read( ref packed );
			var oldFrame = (uint)(old >> 32);
			var oldSize = (int)(uint)old;
			if ( oldFrame == frame && oldSize >= size ) return;

			var next = ((long)frame << 32) | (uint)Math.Max( size, oldFrame == frame ? oldSize : 0 );
			if ( Interlocked.CompareExchange( ref packed, next, old ) != old ) continue;
			if ( oldFrame != frame ) streamer.Queue( this );
			return;
		}
	}
}

/// <summary>
/// Streams material textures from their mip tails toward the sizes requested by draws. Workers read replacement images,
/// then the frame thread uploads and swaps them within the memory budget.
/// </summary>
internal sealed class TextureStreamer
{
	readonly BackendDevice device;
	readonly List<StreamedTexture> textures = new();
	readonly ConcurrentQueue<MaterialAsks> asked = new();
	readonly ConcurrentQueue<StreamedTexture> added = new();
	readonly List<ITextureSizeSource> sources = new();
	readonly Action<GpuMaterial, int> ask;
	readonly List<Build> builds = new();
	readonly List<StreamedTexture> candidates = new();

	// Track candidates across frames so only textures whose growth eligibility may have changed need to rejoin the list.
	readonly List<StreamedTexture> growable = new();
	readonly List<StreamedTexture> touched = new();
	readonly ConcurrentQueue<StreamedTexture> rechecks = new();
	uint frame = 1;

	public TextureStreamer( BackendDevice device )
	{
		this.device = device;
		ask = device.AskTextures;
	}

	/// <summary>Take sizes from <paramref name="source"/> at the start of every <see cref="Update"/>, as draws' asks.</summary>
	public void AddSource( ITextureSizeSource source )
	{
		lock ( sources )
		{
			if ( !sources.Contains( source ) ) sources.Add( source );
		}
	}

	/// <summary>Stop taking sizes from <paramref name="source"/>: what it sized has gone with its render system.</summary>
	public void RemoveSource( ITextureSizeSource source )
	{
		lock ( sources ) sources.Remove( source );
	}

	/// <summary>The frame draws are asking in.</summary>
	public uint Frame => Volatile.Read( ref frame );

	/// <summary>Frames in each of the two windows asks are kept over.</summary>
	public int WindowFrames { get; set; } = 60;

	/// <summary>Builds in flight at once.</summary>
	public int MaxBuilds { get; set; } = 16;

	/// <summary>Bytes of mips uploaded each frame.</summary>
	public long UploadBytesPerFrame { get; set; } = 16 << 20;

	/// <summary>
	/// Whether a loading screen hides the frames (<see cref="BackendDevice.Loading"/>): builds go <see cref="LoadingMaxBuilds"/> at
	/// once and upload <see cref="LoadingUploadBytesPerFrame"/> a frame, so what the first frame after a load asks for is there.
	/// </summary>
	public bool Loading { get; set; }

	/// <summary>Builds in flight at once behind a loading screen.</summary>
	public int LoadingMaxBuilds { get; set; } = 64;

	/// <summary>Bytes of mips uploaded each frame behind a loading screen.</summary>
	public long LoadingUploadBytesPerFrame { get; set; } = 128 << 20;

	int BuildsAtOnce => Loading ? Math.Max( LoadingMaxBuilds, MaxBuilds ) : MaxBuilds;

	/// <summary>Bytes a frame uploads at most, by itself: its share of its device's <see cref="UploadBudget"/>.</summary>
	internal long UploadBytes => Loading ? Math.Max( LoadingUploadBytesPerFrame, UploadBytesPerFrame ) : UploadBytesPerFrame;

	/// <summary>
	/// Frames of uploads that builds read and decode ahead of, at most: their mips wait in pooled arrays
	/// (<see cref="ContentBuffers"/>) until they're written, and more than the pool keeps would be made and let go again.
	/// </summary>
	public int FramesAhead { get; set; } = 2;

	/// <summary>A budget in bytes for streamed textures, or 0 for as much as video memory has room for.</summary>
	public long BudgetBytes { get; set; }

	/// <summary>
	/// The largest side streamed textures' mips may have, or 0 for any (the texture quality's): set on any thread, taken at the
	/// next <see cref="Update"/>, where textures holding finer mips start giving them back, a few builds at a time.
	/// </summary>
	public int MaxSide
	{
		get => Volatile.Read( ref maxSide );
		set
		{
			if ( Interlocked.Exchange( ref maxSide, value ) != value ) Volatile.Write( ref maxSideChanged, true );
		}
	}

	int maxSide;
	bool maxSideChanged, capping;

	/// <summary>Mips given back for a smaller <see cref="MaxSide"/>, for tests.</summary>
	public int CappedBack { get; private set; }

	/// <summary>Streamed textures.</summary>
	public int Count => textures.Count;

	/// <summary>Bytes of streamed textures' images.</summary>
	public long ResidentBytes { get; private set; }

	/// <summary>Bytes they'd take at the mips they want: summed when asked, as only the window's title and reports read it.</summary>
	public long WantedBytes
	{
		get
		{
			long wanted = 0;
			foreach ( var texture in textures ) wanted += texture.BytesFrom( Math.Min( texture.Wanted, texture.ResidentTop ) );
			return wanted;
		}
	}

	/// <summary>Builds in flight.</summary>
	public int BuildsInFlight => builds.Count;

	/// <summary>The most bytes of mips builds have had read or waiting to be written at once so far, for stats.</summary>
	public long PeakAheadBytes { get; private set; }

	/// <summary>Textures that want mips they don't hold and there's room for: what deterministic runs wait on.</summary>
	public int Waiting { get; private set; }

	/// <summary>Mips given back for room so far.</summary>
	public int GivenBack { get; private set; }

	/// <summary>Seconds to retain unrequested fine mips when memory permits, so briefly looking away avoids a rebuild.</summary>
	public double IdleSeconds { get; set; } = 30;

	/// <summary>Textures shrunk to their tail after going unasked for <see cref="IdleSeconds"/>, for tests and soaks.</summary>
	public int IdleGivenBack { get; private set; }

	/// <summary>Textures shrunk to the mips asked for after being asked only for coarser ones for <see cref="IdleSeconds"/>, for tests and soaks.</summary>
	public int FinerGivenBack { get; private set; }

	/// <summary>Bytes of an image of a file's mips from <paramref name="top"/>.</summary>
	public static long Bytes( TextureFile file, int top )
	{
		long bytes = 0;
		for ( int mip = Math.Max( top, 0 ); mip < file.Mips; mip++ ) bytes += file.MipBytes( mip );
		return bytes;
	}

	/// <summary>Whether a texture file streams: a 2D texture of one slice, with mips above its tail.</summary>
	public static bool Streams( TextureFile file ) => file.Dimension == TextureDimension.Texture2D && file.Slices == 1 && file.Format != Format.Unknown && file.TailTop > 0;

	/// <summary>
	/// Keep a texture read from a file that doesn't stream (too small to, read whole, a volume) where it can be moved out of a
	/// block being emptied, from the next <see cref="Update"/>. Any thread.
	/// </summary>
	public void Keep( BackendTexture texture ) => keptAdded.Enqueue( texture );

	readonly ConcurrentQueue<BackendTexture> keptAdded = new();
	readonly List<BackendTexture> kept = new();

	/// <summary>
	/// Track a read-only engine image for relocation out of draining blocks. The image must remain in
	/// <see cref="ImageLayout.ShaderRead"/> until destroyed. Any thread.
	/// </summary>
	public void Keep( TextureHandle image ) => keptImagesAdded.Enqueue( image );

	readonly ConcurrentQueue<TextureHandle> keptImagesAdded = new();
	readonly List<TextureHandle> keptImages = new();

	/// <summary>Keep a texture made from a file's tail (or more) streaming, from the next <see cref="Update"/>. Any thread.</summary>
	public StreamedTexture Add( BackendTexture texture, ContentFiles content, string path, TextureFile file, Func<int, int, TextureFile> read = null )
	{
		var streamed = new StreamedTexture( texture, content, path, file );
		if ( read is not null ) streamed.Reader = new( read );
		added.Enqueue( streamed );
		return streamed;
	}

	internal void Queue( MaterialAsks asks ) => asked.Enqueue( asks );

	/// <summary>
	/// Process requests, uploads and residency changes between frames. The caller holds the
	/// <see cref="Device.DeferUploads"/> scope for the next submission.
	/// </summary>
	public void Update()
	{
		lock ( sources )
		{
			foreach ( var source in sources ) source.Take( ask );
		}

		var now = Frame;
		var updateTime = System.Diagnostics.Stopwatch.GetTimestamp();
		while ( keptAdded.TryDequeue( out var small ) ) kept.Add( small );
		while ( keptImagesAdded.TryDequeue( out var image ) ) keptImages.Add( image );
		if ( keptImages.Count > keptImagesLive * 2 + 64 ) ForgetDestroyedImages();
		while ( added.TryDequeue( out var texture ) )
		{
			texture.LastAskedTime = texture.LastNeededTime = updateTime;
			Volatile.Write( ref texture.Rechecks, rechecks );
			texture.Coarsest = texture.CoarsestFor( maxSide );
			textures.Add( texture );
			touched.Add( texture );
			ResidentBytes += texture.ResidentBytes;
		}

		if ( Volatile.Read( ref maxSideChanged ) )
		{
			Volatile.Write( ref maxSideChanged, false );
			var side = MaxSide;
			foreach ( var texture in textures )
			{
				var coarsest = texture.CoarsestFor( side );
				if ( coarsest < texture.Coarsest ) touched.Add( texture );
				texture.Coarsest = coarsest;
			}

			capping = true;
		}

		if ( now % (uint)Math.Max( WindowFrames, 1 ) == 0 )
		{
			foreach ( var texture in textures ) (texture.AskedBefore, texture.Asked) = (texture.Asked, int.MaxValue);
		}

		while ( asked.TryDequeue( out var asks ) )
		{
			var size = asks.Size;
			foreach ( var texture in asks.Textures )
			{
				var top = texture.TopFor( size );
				if ( top < texture.Asked )
				{
					texture.Asked = top;
					touched.Add( texture );
				}
				texture.LastAsked = now;
				texture.LastAskedTime = updateTime;
				if ( top <= texture.ResidentTop ) texture.LastNeededTime = updateTime;
			}
		}

		Volatile.Write( ref frame, now + 1 );

		Forget();
		if ( capping || now % IdleCheckFrames == 0 ) WithdrawCapped( capping );
		Upload();
		RecheckUnreadable( now );
		Measure( updateTime );
		GiveBack();
		GiveBackIdle( now, updateTime );
		GiveBackCapped();
		MoveOutOfSparseBlocks();
		MoveOutOfDrainingBlocks();
		Start();
	}

	/// <summary>Frames between looks for textures idle for <see cref="IdleSeconds"/>: a look walks every streamed texture.</summary>
	const uint IdleCheckFrames = 16;

	// Textures unasked for IdleSeconds back to their tail, and those asked only for coarser mips than they hold for as long
	// back to what's asked, a few builds at a time, looked for every IdleCheckFrames frames
	void GiveBackIdle( uint frame, long now )
	{
		if ( IdleSeconds <= 0 || frame % IdleCheckFrames != 0 ) return;
		var idle = (long)(IdleSeconds * System.Diagnostics.Stopwatch.Frequency);
		foreach ( var texture in textures )
		{
			if ( texture.Pinned ) continue;
			if ( now - texture.LastAskedTime < idle )
			{
				// Only downgrade to a requested mip when the current or previous window contains a request.
				var wanted = texture.Wanted;
				if ( now - texture.LastNeededTime < idle || Math.Min( texture.Asked, texture.AskedBefore ) == int.MaxValue || wanted <= texture.ResidentTop
					|| builds.Count >= BuildsAtOnce || texture.Building is not null ) continue;
				StartBuild( texture, wanted, texture.BytesFrom( wanted ) );
				FinerGivenBack++;
				continue;
			}

			// The wall-clock idle timeout can expire before both frame-based ask windows roll over.
			texture.Asked = texture.AskedBefore = int.MaxValue;
			if ( builds.Count >= BuildsAtOnce || texture.Building is not null || texture.ResidentTop >= texture.TailTop ) continue;
			StartBuild( texture, texture.TailTop, texture.BytesFrom( texture.TailTop ) );
			IdleGivenBack++;
		}
	}

	// Textures whose new images wait to be swapped in (Device.Replace), with the mips, bytes and hash they held before
	readonly Dictionary<StreamedTexture, (TextureHandle Image, int Top, long Bytes, long Hash)> unpublished = new();
	readonly List<StreamedTexture> published = new();

	/// <summary>Replacements finer than a new cap taken back before they were swapped in (<see cref="WithdrawCapped"/>), for tests.</summary>
	public int CappedWithdrawn { get; private set; }

	/// <summary>
	/// Whether a texture's new image of mips from <paramref name="top"/> may still be swapped in: asked by the device on the
	/// thread that begins frames, so only what's safe to read there (its pin, the cap, its fixed sizes).
	/// </summary>
	Func<bool> PublishFor( StreamedTexture texture, int top ) => () => !texture.Detached && (texture.Pinned || top >= texture.CoarsestFor( MaxSide ));

	// Restore the previous residency if a tighter cap cancels a pending swap.
	void WithdrawCapped( bool capped )
	{
		if ( unpublished.Count == 0 ) return;
		var gpu = device.Gpu;
		foreach ( var (texture, before) in unpublished )
		{
			// A snapshot is valid only while its replacement is still waiting to swap.
			var handle = texture.Texture.Handle;
			if ( !texture.Texture.IsValid || !gpu.IsReplacingWith( handle, before.Image ) )
			{
				published.Add( texture );
				continue;
			}

			if ( !capped || texture.Pinned || texture.ResidentTop >= texture.Coarsest || !gpu.Withdraw( handle, before.Image ) ) continue;
			ResidentBytes += before.Bytes - texture.ResidentBytes;
			(texture.ResidentTop, texture.ResidentBytes, texture.ResidentHash) = (before.Top, before.Bytes, before.Hash);
			touched.Add( texture );
			published.Add( texture );
			CappedWithdrawn++;
		}

		foreach ( var texture in published ) unpublished.Remove( texture );
		published.Clear();
	}

	// After MaxSide shrank: textures holding mips finer than it allows go to its size, a few builds at a time, until none do
	void GiveBackCapped()
	{
		if ( !capping ) return;
		foreach ( var texture in textures )
		{
			if ( texture.Pinned || texture.ResidentTop >= texture.Coarsest ) continue;
			if ( builds.Count >= BuildsAtOnce || texture.Building is not null ) return;
			StartBuild( texture, texture.Coarsest, texture.BytesFrom( texture.Coarsest ) );
			CappedBack++;
		}

		capping = false;
	}

	/// <summary>Schedule relocation from sparse blocks so the allocator can return them to the driver.</summary>
	public void CompactSoon()
	{
		// Allow pending destruction and idle mip releases to finish first.
		compactAt = 0;
		compactAfter = System.Diagnostics.Stopwatch.GetTimestamp() + (long)((Math.Max( IdleSeconds, 0 ) + 5) * System.Diagnostics.Stopwatch.Frequency);
		compacting = true;
	}

	/// <summary>Streamed textures made again out of mostly empty memory blocks, for soaks and tests.</summary>
	public int Compacted { get; private set; }

	/// <summary>How full a block has to be for what's in it to stay put when compacting.</summary>
	const double SparseBlock = 0.25;

	bool compacting;
	int compactAt;
	long compactAfter;

	void MoveOutOfSparseBlocks()
	{
		if ( !compacting || System.Diagnostics.Stopwatch.GetTimestamp() < compactAfter ) return;
		var gpu = device.Gpu;
		for ( ; compactAt < textures.Count && builds.Count < MaxBuilds; compactAt++ )
		{
			var texture = textures[compactAt];
			if ( texture.Building is not null || !texture.Texture.IsValid || !gpu.InSparseBlock( texture.Texture.Handle, SparseBlock ) ) continue;
			StartBuild( texture, texture.ResidentTop, texture.ResidentBytes );
			Compacted++;
		}

		if ( compactAt >= textures.Count ) compacting = false;
	}

	/// <summary>Bytes of textures copied out of blocks being emptied each frame, at most (<see cref="Device.InDrainingBlock"/>).</summary>
	public long MoveBytesPerFrame { get; set; } = 32 << 20;

	/// <summary>Textures looked at each frame for being in a block that's being emptied, while one is.</summary>
	public int MoveChecksPerFrame { get; set; } = 256;

	/// <summary>Textures copied out of blocks being emptied so far, and their bytes.</summary>
	public int Moved { get; private set; }

	/// <inheritdoc cref="Moved"/>
	public long MovedBytes { get; private set; }

	int moveAt;

	// GPU copies move live images out of draining blocks. Replacement preserves their bindless indices and retires the old
	// images after in-flight frames finish.
	void MoveOutOfDrainingBlocks()
	{
		var gpu = device.Gpu;
		var count = textures.Count + kept.Count + keptImages.Count;
		if ( !gpu.Defragmenting || count == 0 ) return;

		long moved = 0;
		var checks = Math.Min( count, MoveChecksPerFrame );
		for ( int i = 0; i < checks && moved < MoveBytesPerFrame; i++ )
		{
			if ( moveAt >= count ) moveAt = 0;
			var index = moveAt++;
			if ( index >= textures.Count + kept.Count )
			{
				// A destroyed image forgotten this pass shortened the list: the pass ends with it
				var image = index - textures.Count - kept.Count;
				if ( image < keptImages.Count ) moved += MoveImage( gpu, image );
				continue;
			}

			var streamed = index < textures.Count ? textures[index] : null;
			var texture = streamed?.Texture ?? kept[index - textures.Count];
			if ( streamed?.Building is not null || !texture.IsValid || gpu.IsReplacing( texture.Handle ) || !gpu.InDrainingBlock( texture.Handle ) ) continue;

			TextureHandle copy;
			try
			{
				copy = gpu.Relocate( texture.Handle, texture.Layout );
			}
			catch ( GpuException e ) when ( e.Result == OutOfDeviceMemory )
			{
				OutOfMemory( streamed?.ResidentTop ?? 0 );
				return;
			}

			if ( !copy.IsValid ) continue;
			// Swapped in with the next replacements (Device.ReplaceAfterSeconds, or once their bytes are due), not at the next
			// frame: each swap is a wait for the GPU, and a block drains over many frames anyway
			var bytes = gpu.MemorySizeOf( copy );
			texture.Swap( copy );
			moved += bytes;
			Moved++;
			MovedBytes += bytes;
		}
	}

	// One of keptImages out of a block being emptied, swapped in under its handle; the bytes copied. A destroyed one is
	// forgotten (the last takes its place, looked at on a later pass)
	long MoveImage( Device gpu, int index )
	{
		var image = keptImages[index];
		if ( !gpu.IsAlive( image ) )
		{
			keptImages[index] = keptImages[^1];
			keptImages.RemoveAt( keptImages.Count - 1 );
			return 0;
		}

		if ( gpu.IsReplacing( image ) || !gpu.InDrainingBlock( image ) ) return 0;

		TextureHandle copy;
		try
		{
			copy = gpu.Relocate( image, ImageLayout.ShaderRead );
		}
		catch ( GpuException e ) when ( e.Result == OutOfDeviceMemory )
		{
			return 0;
		}

		if ( !copy.IsValid ) return 0;
		gpu.Replace( image, copy );
		var bytes = gpu.MemorySizeOf( copy );
		Moved++;
		MovedBytes += bytes;
		return bytes;
	}

	// keptImages alive at the last look for destroyed ones, which goes once as many more have been added: a map's load and
	// unload each add and destroy their own
	int keptImagesLive;

	void ForgetDestroyedImages()
	{
		var gpu = device.Gpu;
		var live = 0;
		for ( int i = 0; i < keptImages.Count; i++ )
		{
			if ( gpu.IsAlive( keptImages[i] ) ) keptImages[live++] = keptImages[i];
		}

		keptImages.RemoveRange( live, keptImages.Count - live );
		keptImagesLive = live;
	}

	// The device's textures disposed at the last look for disposed ones
	int disposedSeen = -1;

	/// <summary>Number of scans for disposed textures.</summary>
	public int ForgetScans { get; private set; }

	// Textures disposed since: looked for only once a texture of the device's has been disposed since the last look
	void Forget()
	{
		var disposed = Volatile.Read( ref device.TexturesDisposed );
		if ( disposed == disposedSeen ) return;
		disposedSeen = disposed;
		ForgetScans++;
		kept.RemoveAll( static texture => !texture.IsValid );
		for ( int i = textures.Count - 1; i >= 0; i-- )
		{
			var texture = textures[i];
			if ( texture.Texture.IsValid ) continue;
			ResidentBytes -= texture.ResidentBytes;
			texture.Forgotten = true;
			textures.RemoveAt( i );
		}
	}

	/// <summary>A new image of a texture's mips from <see cref="Top"/>: read on a worker, then made and uploaded over frames, then swapped in.</summary>
	internal sealed class Build
	{
		public StreamedTexture Texture;
		public int Top;
		public long Bytes;
		public Task<TextureFile> Read;
		public TextureHandle Image;
		public int NextMip = -1;

		/// <summary>The block row of <see cref="NextMip"/> to write next: a mip larger than a frame's bytes goes over several.</summary>
		public int NextRow;

		/// <summary>
		/// The first mip its read leaves undecoded: those the texture holds already, which a growth copies from its image
		/// (<see cref="CopyResidentMips"/>); decoded on the frame's thread only if the copy can't be made after all.
		/// </summary>
		public int UndecodedFrom = int.MaxValue;

		/// <summary>Even the mips already on the GPU could not be decoded from the replacement file.</summary>
		public bool BadHeldMip;

		/// <summary>The device its image is made on, on the worker that reads it.</summary>
		public Device Gpu;

		/// <summary>The budget its image is counted in (<see cref="UploadBudget.Hold"/>) from when it's made until it's swapped in or dropped.</summary>
		public UploadBudget Uploads;

		/// <summary>Bytes of its image counted in <see cref="Uploads"/>, until swapped in or dropped.</summary>
		public long HeldBytes;

		volatile bool made;

		/// <summary>
		/// Whether its image has been made (on the worker that read it, or the frame's thread), set once <see cref="Image"/>
		/// holds it: read before the heap is sampled, an image made since is still charged in full (<see cref="Measure"/>).
		/// </summary>
		public bool Made => made;

		/// <summary>
		/// Take <paramref name="image"/> as its image, counted as incoming until it's swapped in or dropped: in place of the
		/// <paramref name="reserved"/> bytes a worker reserved for it (<see cref="UploadBudget.TryHold"/>), or on top.
		/// </summary>
		public void Take( TextureHandle image, long reserved = 0 )
		{
			Image = image;
			HeldBytes = Gpu.MemorySizeOf( image );
			Uploads?.Hold( 0, HeldBytes - reserved );
			made = true;
		}

		/// <summary>Its image is swapped in or dropped: no longer incoming here (a swap counts it as replacing).</summary>
		public void LetGo()
		{
			Uploads?.Release( 0, HeldBytes );
			HeldBytes = 0;
		}

		/// <summary>Its image couldn't be made: video memory is full.</summary>
		public bool OutOfMemory;

		/// <summary>The file its read looked at and its length then, noted if the build fails (<see cref="StreamedTexture.UnreadableFile"/>).</summary>
		public string ReadFrom;

		/// <inheritdoc cref="ReadFrom"/>
		public long ReadLength = -1;

		/// <summary>
		/// On a worker: the texture's mips from <see cref="Top"/>, pooled until they're uploaded, and the image they go in. A
		/// big image is an allocation of its own from the driver, which takes milliseconds: not on the frame's thread.
		/// </summary>
		public static readonly Func<object, TextureFile> ReadFile = static state =>
		{
			var build = (Build)state;
			TextureFile file = null;
			long length = -1;
			try
			{
				file = build.Texture.Reader is not null
					? build.Texture.ReadRange( build.Top, build.UndecodedFrom )
					: ReadMips( build.Texture.Content, build.Texture.Path, build.Top, ref build.Texture.Source, out length, build.UndecodedFrom );

				// Between the read and the failure being noted: where a download that completes meanwhile would be seen if the
				// failure looked the file up afresh
				ReadForTests?.Invoke( build.Texture.Source );
			}
			finally
			{
				// Record the length at open so a concurrent download is visible to the retry check. Recorded for every read: a
				// build can still fail after it (a bad mip, another format), and the retry check needs the file it read then
				(build.ReadFrom, build.ReadLength) = (build.Texture.Source, length);
			}

			if ( file is null || file.TopMip != build.Top ) return file;

			// If the file changed, decode mips that cannot be copied on the worker so malformed data fails this read.
			if ( build.Texture.Reader is null && build.UndecodedFrom < file.Mips && file.ContentHash( build.UndecodedFrom ) != build.Texture.ResidentHash )
			{
				try
				{
					file.Decode();
				}
				catch ( InvalidDataException )
				{
					build.BadHeldMip = true;
					file.Release();
					return null;
				}
			}

			// Its image made here only with room among what workers hold (UploadBudget.TryHold); without, the frame makes it
			if ( build.Gpu is null || build.Uploads?.TryHold( 0, build.Bytes ) == false ) return file;
			var reserved = build.Uploads is null ? 0 : build.Bytes;
			try
			{
				build.Take( file.CreateEmpty( build.Gpu, build.Texture.Path ), reserved );
				reserved = 0;
			}
			catch ( GpuException e ) when ( e.Result == OutOfDeviceMemory )
			{
				build.OutOfMemory = true;
			}
			catch ( NotSupportedException )
			{
				// Made again on the frame's thread, which reports it
			}
			finally
			{
				if ( reserved > 0 ) build.Uploads.Release( 0, reserved );
			}

			return file;
		};

		/// <summary>The file it read, if it has, its mips given back: once they're uploaded, or it's dropped. The bytes it decoded.</summary>
		public long Release()
		{
			if ( Read is not { IsCompletedSuccessfully: true, Result: { } file } ) return 0;
			file.Release();
			return file.DecodedBytes;
		}
	}

	/// <summary>Bytes the last <see cref="Update"/> uploaded.</summary>
	public long Uploaded { get; private set; }

	void Upload()
	{
		var gpu = device.Gpu;
		long uploaded = 0;
		Uploaded = 0;
		var uploads = device.Uploads;
		var most = uploads.Share( UploadUse.Textures ) > 0 ? uploads.Room( UploadUse.Textures ) : UploadBytes;
		for ( int i = 0; i < builds.Count && uploaded < most; i++ )
		{
			var build = builds[i];
			if ( !build.Read.IsCompleted ) continue;

			var texture = build.Texture;
			if ( texture.Detached || (!texture.Pinned && build.Top < texture.Coarsest) )
			{
				Drop( build, i-- );
				continue;
			}

			if ( !texture.Texture.IsValid || !build.Read.IsCompletedSuccessfully || build.Read.Result is not { } file || file.TopMip != build.Top )
			{
				if ( texture.Texture.IsValid ) Failed( texture, build );
				Drop( build, i-- );
				continue;
			}

			if ( build.NextMip < 0 && build.OutOfMemory )
			{
				OutOfMemory( build.Top );
				Drop( build, i-- );
				continue;
			}

			if ( build.NextMip < 0 )
			{
				// A file rebuilt in another format can't take the live image's place (Device.ReplaceWhile): fail the build before
				// anything is written or counted
				if ( file.Format != gpu.InfoOf( texture.Texture.Handle ).Format )
				{
					Failed( texture, build );
					Drop( build, i-- );
					continue;
				}

				try
				{
					if ( !build.Made ) build.Take( file.CreateEmpty( gpu, texture.Path ) );
				}
				catch ( GpuException e ) when ( e.Result == OutOfDeviceMemory )
				{
					// Video memory is full: the texture keeps the mips it has, and nothing grows until room is measured again
					OutOfMemory( build.Top );
					Drop( build, i-- );
					continue;
				}

				build.NextMip = file.Mips - 1;

				// Growing: the mips it holds are copied from its image on the GPU, not decoded and written from the file again
				bool copy = CopyResidentMips && build.Top < texture.ResidentTop && HoldsResidentMips( gpu, texture, file );
				if ( texture.Reader is not null && build.UndecodedFrom < file.Mips && (!copy || build.UndecodedFrom != texture.ResidentTop) )
				{
					// A pending swap, withdrawal or policy change invalidated the planned copy.
					// Discard the partial build. The next worker can read the complete range.
					Drop( build, i-- );
					continue;
				}
				if ( copy )
				{
					var held = file.Mips - texture.ResidentTop;
					CopiedBytes += gpu.CopyMips( texture.Texture.Handle, texture.Texture.Layout, 0, build.Image, texture.ResidentTop - build.Top, held );
					MipsCopied += held;
					build.NextMip = texture.ResidentTop - 1;
				}
			}

			// Upload coarsest first, splitting large mips into rows. Admit at least one row in an empty frame so a narrow budget
			// can make progress.
			var bad = false;
			while ( build.NextMip >= build.Top )
			{
				int rows;
				long bytes;
				try
				{
					rows = file.WriteRows( gpu, build.Image, build.NextMip, build.NextRow, most - uploaded, uploaded == 0, out bytes );
				}
				catch ( InvalidDataException )
				{
					bad = true;
					break;
				}

				uploaded += bytes;
				build.NextRow += rows;
				if ( build.NextRow < file.MipRows( build.NextMip ) ) break;
				build.NextRow = 0;
				build.NextMip--;
			}

			if ( bad )
			{
				Failed( texture, build );
				Drop( build, i-- );
				continue;
			}

			Uploaded = uploaded;
			if ( build.NextMip >= build.Top ) continue;

			// Keep a snapshot of the live residency until the swap so a tighter cap can withdraw it. Replacing a pending swap
			// keeps its original snapshot. Nothing is counted until the swap is accepted.
			var handle = texture.Texture.Handle;
			var snapshot = unpublished.TryGetValue( texture, out var waiting ) && gpu.IsReplacingWith( handle, waiting.Image )
				? waiting with { Image = build.Image }
				: (build.Image, texture.ResidentTop, texture.ResidentBytes, texture.ResidentHash);
			texture.Texture.Swap( build.Image, PublishFor( texture, build.Top ) );

			// Every mip written with the frame's next submission, ahead of anything that samples it; the writes copied them
			file.Release();
			DecodedBytes += file.DecodedBytes;
			unpublished[texture] = snapshot;
			ResidentBytes += build.Bytes - texture.ResidentBytes;
			build.LetGo();
			if ( build.Top < texture.ResidentTop )
			{
				texture.LastNeededTime = System.Diagnostics.Stopwatch.GetTimestamp();
				if ( texture.Unreadable < 0 ) texture.ReaderFailures = 0;
			}
			texture.ResidentTop = build.Top;
			texture.ResidentBytes = build.Bytes;
			texture.ResidentHash = file.ContentHash( build.Top );
			texture.Building = null;
			touched.Add( texture );
			builds.RemoveAt( i-- );
		}

		uploads.Charge( UploadUse.Textures, uploaded );
		WrittenBytes += uploaded;
	}

	/// <summary>
	/// Whether a build growing a texture copies the mips it already holds from its image on the GPU (on), rather than reading
	/// them from the file again with the finer ones and writing them all (off: <c>-borealisvulkan-nomipcopy</c>).
	/// </summary>
	public bool CopyResidentMips { get; set; } = true;

	/// <summary>Mips builds copied from the images they replace (<see cref="CopyResidentMips"/>) so far, and their bytes.</summary>
	public long MipsCopied { get; private set; }

	/// <inheritdoc cref="MipsCopied"/>
	public long CopiedBytes { get; private set; }

	/// <summary>Bytes builds wrote from their files so far.</summary>
	public long WrittenBytes { get; private set; }

	/// <summary>Bytes of compressed mips builds decoded so far (<see cref="TextureFile.DecodedBytes"/>): a growth decodes only the mips it doesn't copy.</summary>
	public long DecodedBytes { get; private set; }

	// Copy resident mips only from the published image when its data matches the file.
	static bool HoldsResidentMips( Device gpu, StreamedTexture texture, TextureFile file )
	{
		// The file stores what the image holds: not rebuilt since (same size and format, other pixels), nor unknown
		if ( texture.Reader is null && (texture.ResidentHash == 0 || texture.ResidentHash != file.ContentHash( texture.ResidentTop )) ) return false;
		var handle = texture.Texture.Handle;
		if ( !texture.Texture.IsValid || texture.Texture.Layout == ImageLayout.Undefined || gpu.IsReplacing( handle ) ) return false;
		var info = gpu.InfoOf( handle );
		return info.Mips == file.Mips - texture.ResidentTop && info.Width == Math.Max( file.Width >> texture.ResidentTop, 1 ) && info.Height == Math.Max( file.Height >> texture.ResidentTop, 1 ) && info.Format == file.Format;
	}

	const int OutOfDeviceMemory = -2;

	/// <summary>Builds whose image couldn't be made because video memory was full, so far.</summary>
	public int OutOfMemoryBuilds { get; private set; }

	uint growAfter;

	// A build's image didn't fit video memory: measure again at once and start no growth for a window of frames, so what's
	// resident gives mips back (GiveBack) instead of more being asked for
	void OutOfMemory( int top )
	{
		OutOfMemoryBuilds++;
		device.Gpu.ReplaceSoon();
		growAfter = Frame + (uint)Math.Max( WindowFrames, 1 );
		if ( OutOfMemoryBuilds == 1 ) Console.Error.WriteLine( $"Borealis.Vulkan: streaming: video memory is full, so textures keep fewer mips (a build from mip {top} was dropped)" );
	}

	// A texture whose file couldn't give mips from top: not tried from there or finer again until its file changes, said once
	void Failed( StreamedTexture texture, Build build )
	{
		// Every finer request would reread and decode the same broken resident mip chain.
		var top = build.BadHeldMip ? build.UndecodedFrom : build.Top;
		texture.Unreadable = Math.Max( texture.Unreadable, top );
		(texture.UnreadableFile, texture.UnreadableLength) = (build.ReadFrom, build.ReadLength);
		if ( !texture.SourceClosed && !unreadable.Contains( texture ) ) unreadable.Add( texture );
		ReadFailures++;
		var name = texture.Path;
		if ( texture.Reader is not null )
		{
			// Retry after 1, 2, 4, ... windows. A bad archive stays recoverable without
			// being reopened every window. A coarser fallback doesn't clear the delay.
			texture.SkipWindows = (1 << texture.ReaderFailures) - 1;
			texture.ReaderFailures = Math.Min( texture.ReaderFailures + 1, 6 );
			if ( texture.ReaderFailures > 1 ) return;

			// Keep anonymous sources distinct without retaining their names after disposal.
			if ( name is null or "runtime" or "unnamed" ) name = $"runtime {texture.Texture.Width}x{texture.Texture.Height} #{texture.GetHashCode():x}";
		}
		else if ( !reportedUnreadable.Add( name ) ) return;
		Console.Error.WriteLine( $"Borealis.Vulkan: streaming {name}: its source can't give mips from {top}; it keeps the mips it has" );
	}

	readonly HashSet<string> reportedUnreadable = new( StringComparer.OrdinalIgnoreCase );

	// Textures with mips their file couldn't give, looked at again each window on a worker (finding a file makes paths, and
	// asks the file system): those whose file has changed since come back through readable, to be tried again
	readonly List<StreamedTexture> unreadable = new();
	readonly ConcurrentQueue<StreamedTexture> readable = new();
	StreamedTexture[] rechecking = [];
	int recheckCount;
	Task<bool> recheck;

	/// <summary>Retries after a file changed or a runtime reader's backoff elapsed.</summary>
	public int UnreadableRetried { get; private set; }

	/// <summary>Called on the worker once a build has read its file (the file it read), for the tests to change it then.</summary>
	internal static Action<string> ReadForTests;

	/// <summary>Called before each read of a file's start in <see cref="ReadMips(ContentFiles, string, int, ref string, out long, int)"/> (the path, which read), for the tests.</summary>
	internal static Action<string, int> PrefixReadForTests;

	/// <summary>Textures the last recheck's snapshot still holds: none once it's done, so nothing unloaded is kept.</summary>
	internal int RecheckingHeld
	{
		get
		{
			var held = 0;
			foreach ( var texture in rechecking ) held += texture is null ? 0 : 1;
			return held;
		}
	}

	/// <summary>Whether a recheck of unreadable textures' files is running.</summary>
	internal bool Rechecking => recheck is { IsCompleted: false };

	/// <summary>A file and its length, or no file and -1 when it's not there (or not named).</summary>
	static (string File, long Length) LengthOf( string file )
	{
		if ( file is null ) return (null, -1);
		var info = new FileInfo( file );
		return info.Exists ? (file, info.Length) : (file, -1);
	}

	// On a worker: which textures' files have changed since a read of them failed
	static readonly Func<object, bool> RecheckFiles = static state =>
	{
		var streamer = (TextureStreamer)state;
		try
		{
			for ( int i = 0; i < streamer.recheckCount; i++ )
			{
				var texture = streamer.rechecking[i];
				streamer.rechecking[i] = null;
				var (file, length) = LengthOf( texture.Content.Find( texture.Path ) );
				if ( file != texture.UnreadableFile || length != texture.UnreadableLength ) streamer.readable.Enqueue( texture );
			}
		}
		finally
		{
			// Nothing kept past the look: a texture unloaded meanwhile goes
			Array.Clear( streamer.rechecking, 0, streamer.recheckCount );
		}

		return true;
	};

	// Recheck failed files once per window and retry growth after a source changes.
	void RecheckUnreadable( uint now )
	{
		while ( readable.TryDequeue( out var texture ) )
		{
			if ( texture.Forgotten || texture.Unreadable < 0 ) continue;
			texture.Unreadable = -1;
			texture.Source = null;
			(texture.UnreadableFile, texture.UnreadableLength) = (null, -1);
			unreadable.Remove( texture );
			UnreadableRetried++;
			touched.Add( texture );
		}

		if ( unreadable.Count == 0 || now % (uint)Math.Max( WindowFrames, 1 ) != 0 || recheck is { IsCompleted: false } ) return;
		unreadable.RemoveAll( static texture => texture.Forgotten || texture.SourceClosed || texture.Unreadable < 0 );
		recheckCount = 0;
		foreach ( var texture in unreadable )
		{
			if ( texture.Reader is { } reader )
			{
				// Runtime readers have no file to stat. Only the actual read needs a worker.
				if ( texture.SkipWindows > 0 ) texture.SkipWindows--;
				else if ( reader.TryGetTarget( out _ ) ) readable.Enqueue( texture );
				continue;
			}

			if ( rechecking.Length <= recheckCount ) Array.Resize( ref rechecking, unreadable.Count * 2 );
			rechecking[recheckCount++] = texture;
		}
		if ( recheckCount > 0 ) recheck = BackendDevice.Read( RecheckFiles, this );
	}

	/// <summary>Builds whose file couldn't be read so far.</summary>
	public int ReadFailures { get; private set; }

	/// <summary>Builds started so far.</summary>
	public int BuildsStarted { get; private set; }

	/// <summary>
	/// Before the device goes: wait for the builds being read (their workers make images on it) and destroy the images of
	/// those not swapped in.
	/// </summary>
	public void Finish()
	{
		for ( int i = builds.Count - 1; i >= 0; i-- )
		{
			var build = builds[i];
			try
			{
				build.Read?.Wait();
			}
			catch ( AggregateException )
			{
				// A read that failed made nothing
			}

			Drop( build, i );
		}
	}

	void Drop( Build build, int index )
	{
		DecodedBytes += build.Release();
		build.LetGo();
		if ( build.Image.IsValid ) device.Gpu.Destroy( build.Image );
		build.Texture.Building = null;
		touched.Add( build.Texture );
		builds.RemoveAt( index );
	}

	// Both images occupy video memory until the swap retires. Charge the entire replacement against video headroom and
	// only the net growth against the residency budget.
	void Measure( long now )
	{
		// Which builds have no image yet, before the heap is sampled: one a worker makes in between is in the sample and
		// charged in full as unmade too, rather than in neither
		var uploads = device.Uploads;
		long unmade = 0, replaced = 0, growing = 0, shrinking = 0;
		foreach ( var build in builds )
		{
			if ( !build.Made ) unmade += build.Bytes;
			replaced += build.Texture.ResidentBytes;
			var change = build.Bytes - build.Texture.ResidentBytes;
			if ( change > 0 ) growing += change;
			else shrinking -= change;
		}

		LastUnmade = unmade;
		BeforeVideoSample?.Invoke();

		// Sample after uploads so their allocations count toward this frame's admission decisions.
		var (used, budget) = device.Gpu.DeviceLocalMemory();
		var headroom = Math.Max( uploads.HeadroomBytes, budget / 10 );
		var videoRoom = budget - used - headroom;

		var textureBudget = BudgetBytes;
		var budgetLeft = textureBudget > 0 ? textureBudget - ResidentBytes : long.MaxValue / 4;
		var budgetMargin = textureBudget > 0 ? textureBudget / 10 : 0;
		var returning = replaced + uploads.RetiringBytes;
		var room = videoRoom - unmade + returning;
		var projected = ResidentBytes + growing - shrinking;
		var limit = pool.Update( now, projected, room, headroom, budget / 10 );
		(available, videoGrow, budgetGrow) = Admit( videoRoom, budget / 10, unmade, returning, budgetLeft, budgetMargin, growing, shrinking, limit - ResidentBytes );
	}

	AdaptivePool pool;

	// CTextureStreamingHelper::UpdateTextureMemoryBudget. Leave initial loading unrestricted. Once under
	// pressure, contract from actual residency and recover more slowly, with a gap between the thresholds.
	internal struct AdaptivePool
	{
		long lastUpdate;
		long? limit;

		internal long? Update( long now, long resident, long room, long headroom, long margin )
		{
			var elapsed = lastUpdate == 0 ? 0.5 : System.Diagnostics.Stopwatch.GetElapsedTime( lastUpdate, now ).TotalSeconds;
			if ( elapsed >= 0.5 )
			{
				lastUpdate = now;
				elapsed = Math.Min( elapsed, 1 );
				if ( room < 0 )
				{
					var cut = Math.Min( -room, (long)(elapsed * (256L << 20)) );
					limit = Math.Max( 0, resident - cut );
				}
				else if ( limit is { } previous && room > margin )
				{
					var next = Math.Max( resident, previous ) + (long)(elapsed * (64L << 20));
					limit = next >= resident + room ? null : next;
				}
			}

			// Respond to an actual overshoot immediately, even between samples.
			if ( room < -headroom ) limit = Math.Min( limit ?? long.MaxValue, Math.Max( 0, resident + room + headroom ) );
			// Don't keep evicting to meet a stale limit when another resource has already freed the space.
			if ( room >= 0 && limit < resident ) limit = resident;
			return limit ?? (room < 0 ? resident : null);
		}
	}

	/// <summary>Bytes of builds the last <see cref="Measure"/> charged as having no image yet, for tests.</summary>
	internal long LastUnmade { get; private set; }

	/// <summary>Run between seeing which builds have images and sampling the heap, for tests that make one in between.</summary>
	internal Action BeforeVideoSample { get; set; }

	/// <summary>A build in flight a test made by hand (<see cref="BeforeVideoSample"/>), or forgotten again.</summary>
	internal void AddBuildForTests( Build build ) => builds.Add( build );

	/// <inheritdoc cref="AddBuildForTests"/>
	internal void RemoveBuildForTests( Build build ) => builds.Remove( build );

	/// <summary>
	/// Negative available bytes trigger eviction. Growth requires video room for the whole new image and texture-budget
	/// room for the increase in resident bytes.
	/// </summary>
	internal static (long Available, long VideoGrow, long BudgetGrow) Admit( long videoRoom, long growMargin, long unmade, long returning, long budgetLeft, long budgetMargin, long growing, long shrinking, long? poolLeft = null )
	{
		var left = videoRoom - unmade;
		// The adaptive pool paces video pressure. An explicit texture budget always applies immediately.
		var available = poolLeft is { } pool ? pool - growing + shrinking : left + returning;
		var grow = Math.Min( budgetLeft - budgetMargin, poolLeft ?? long.MaxValue );
		return (Math.Min( available, budgetLeft - growing + shrinking ), left - growMargin, grow - growing);
	}

	long available, videoGrow, budgetGrow;

	/// <summary>Room for growth this frame: the less of video memory's and the texture budget's (<see cref="Admit"/>).</summary>
	long GrowAvailable => Math.Min( videoGrow, budgetGrow );

	// Give back mips from textures this window hasn't asked for first, then from those with spare mips.
	void GiveBack()
	{
		if ( available >= 0 ) return;

		candidates.Clear();
		foreach ( var texture in textures )
		{
			if ( !texture.Detached && texture.Building is null && !texture.Pinned && texture.ResidentTop < texture.TailTop ) candidates.Add( texture );
		}

		candidates.Sort( static ( a, b ) =>
		{
			var aAsked = a.Asked != int.MaxValue;
			var bAsked = b.Asked != int.MaxValue;
			if ( aAsked != bAsked ) return aAsked ? 1 : -1;
			var aSpare = a.ResidentTop < a.Wanted;
			var bSpare = b.ResidentTop < b.Wanted;
			if ( aSpare != bSpare ) return aSpare ? -1 : 1;
			return a.LastAsked.CompareTo( b.LastAsked );
		} );

		foreach ( var texture in candidates )
		{
			if ( available >= 0 || builds.Count >= BuildsAtOnce ) break;
			var top = texture.SourceClosed ? texture.TailTop : Math.Max( texture.Wanted, texture.ResidentTop + 1 );
			var bytes = texture.BytesFrom( top );
			available += texture.ResidentBytes - bytes;
			StartBuild( texture, top, bytes );
			GivenBack++;
		}
	}

	// Builds for textures that want finer mips than they hold, largest shortfall first, while there's room above the margin
	void Start()
	{
		candidates.Clear();
		while ( rechecks.TryDequeue( out var pinned ) ) touched.Add( pinned );
		foreach ( var texture in touched )
		{
			if ( texture.Growable || texture.Forgotten ) continue;
			texture.Growable = true;
			growable.Add( texture );
		}

		touched.Clear();
		if ( Frame < growAfter || GrowAvailable <= 0 )
		{
			Waiting = builds.Count;
			return;
		}

		// What still wants finer mips than it holds and isn't being built; the rest leave the set until they're touched again
		var still = 0;
		for ( int i = 0; i < growable.Count; i++ )
		{
			var texture = growable[i];
			if ( !texture.Forgotten && texture.Building is null && texture.Reachable < texture.ResidentTop )
			{
				growable[still++] = texture;
				candidates.Add( texture );
			}
			else
			{
				// A build's end touches its texture again
				texture.Growable = false;
			}
		}

		growable.RemoveRange( still, growable.Count - still );

		var waiting = 0;
		if ( candidates.Count > 0 )
		{
			candidates.Sort( static ( a, b ) =>
			{
				var shortfall = (b.ResidentTop - b.Reachable).CompareTo( a.ResidentTop - a.Reachable );
				return shortfall != 0 ? shortfall : b.LastAsked.CompareTo( a.LastAsked );
			} );

			// Mips read or waiting to be written
			long ahead = 0;
			foreach ( var build in builds ) ahead += build.Bytes;

			waiting = AdmitGrowth( candidates, ref videoGrow, ref budgetGrow, builds.Count, BuildsAtOnce, ref ahead, UploadBytes * FramesAhead, admitted );
			foreach ( var (texture, top, bytes) in admitted ) StartBuild( texture, top, bytes );
			admitted.Clear();
			PeakAheadBytes = Math.Max( PeakAheadBytes, ahead );
		}

		Waiting = waiting + builds.Count;
	}

	// The growths one admission pass starts (AdmitGrowth)
	readonly List<(StreamedTexture Texture, int Top, long Bytes)> admitted = new();

	/// <summary>
	/// Admit candidates in order at the finest affordable mip. Reserve the full replacement in video memory and the
	/// increase in residency before considering the next texture.
	/// </summary>
	internal static int AdmitGrowth( List<StreamedTexture> candidates, ref long videoGrow, ref long budgetGrow, int builds, int buildsAtOnce, ref long ahead, long aheadMost,
		List<(StreamedTexture Texture, int Top, long Bytes)> admitted )
	{
		var waiting = 0;
		foreach ( var texture in candidates )
		{
			// Its whole image is new memory until the swap; the budget is charged what it adds to the resident bytes
			var top = FinestAffordable( texture.MipBytes, texture.Reachable, texture.ResidentTop, texture.ResidentBytes, videoGrow, budgetGrow, out var bytes );
			if ( top < 0 ) continue;
			waiting++;
			var running = builds + admitted.Count;
			if ( running >= buildsAtOnce || (running > 0 && ahead >= aheadMost) ) continue;
			videoGrow -= bytes;
			budgetGrow -= bytes - texture.ResidentBytes;
			ahead += bytes;
			admitted.Add( (texture, top, bytes) );
		}

		return waiting;
	}

	/// <summary>
	/// Return the finest requested mip whose image and residency increase fit their budgets, or -1 if none improves
	/// residency.
	/// </summary>
	internal static int FinestAffordable( long[] mipBytes, int top, int residentTop, long residentBytes, long videoGrow, long budgetGrow, out long bytes )
	{
		top = Math.Max( top, 0 );
		bytes = 0;
		for ( int mip = top; mip < mipBytes.Length; mip++ ) bytes += mipBytes[mip];
		while ( top < residentTop && (bytes > videoGrow || bytes - residentBytes > budgetGrow) ) bytes -= mipBytes[top++];
		return top < residentTop ? top : -1;
	}

	void StartBuild( StreamedTexture texture, int top, long bytes )
	{
		if ( texture.Detached ) return;
		var copy = CopyResidentMips && top < texture.ResidentTop && (texture.Reader is null || !device.Gpu.IsReplacing( texture.Texture.Handle ));
		var build = new Build { Texture = texture, Top = top, Bytes = bytes, Gpu = device.Gpu, Uploads = device.Uploads, UndecodedFrom = copy ? texture.ResidentTop : int.MaxValue };
		BuildsStarted++;
		build.Read = BackendDevice.Read( Build.ReadFile, build );
		texture.Building = build;
		builds.Add( build );
	}

	/// <summary>Read pooled mips from <paramref name="top"/>, or return null if unreadable. Release the returned file after upload.</summary>
	internal static TextureFile ReadMips( ContentFiles content, string path, int top )
	{
		string source = null;
		return ReadMips( content, path, top, ref source, out _ );
	}

	/// <summary>Prefer the cached source path and report the length at open, or -1 if unknown.</summary>
	internal static TextureFile ReadMips( ContentFiles content, string path, int top, ref string source, out long length ) => ReadMips( content, path, top, ref source, out length, int.MaxValue );

	/// <summary>Leave mips at or below the resolution of <paramref name="undecodedFrom"/> compressed for a resident-image copy.</summary>
	internal static TextureFile ReadMips( ContentFiles content, string path, int top, ref string source, out long length, int undecodedFrom )
	{
		length = -1;
		ContentBuffer data = default;
		try
		{
			// Inspect each prefix before rereading so the reported length matches the bytes examined.
			PrefixReadForTests?.Invoke( path, 0 );
			data = content.TryReadPrefixPooled( path, top < 0 ? TextureFile.TailBytes + 16384 : 16384, ref source, out length );
			for ( int i = 1; !data.IsNull; i++ )
			{
				var needed = TextureFile.PrefixNeeded( data.Span, top );
				if ( needed <= data.Length )
				{
					// Transfer ownership of the pooled prefix to the decoder.
					var file = data;
					data = default;
					var read = TextureFile.ReadPooledUndecodedFrom( file, top, undecodedFrom );
					if ( read is not null ) read.Source = source;
					return read;
				}

				// A complete loose file cannot supply a longer prefix. Package lengths can be unknown.
				if ( (length >= 0 && data.Length >= length) || i > 4 ) return null;

				ContentBuffers.Return( data );
				data = default;
				PrefixReadForTests?.Invoke( path, i );
				data = content.TryReadPrefixPooled( path, needed, ref source, out length );
			}

			return null;
		}
		catch ( InvalidDataException )
		{
			return null;
		}
		finally
		{
			ContentBuffers.Return( data );
		}
	}

	/// <summary>
	/// Read a texture that doesn't stream, whole: <paramref name="tail"/>, if it was read, says it's one and is released. A
	/// cube map (a sky) is read from the first mip within <paramref name="maxSide"/>, and as BC6H when it was
	/// compiled to half floats, as skies once were by default.
	/// </summary>
	internal static TextureFile ReadUnstreamed( ContentFiles content, string path, TextureFile tail, int maxSide, bool decode = true )
	{
		var cube = tail?.Dimension == TextureDimension.TextureCube;
		var top = cube ? tail.TopWithin( maxSide ) : 0;
		tail?.Release();
		var file = top > 0 ? ReadMips( content, path, top )?.WithoutFinerMips() : null;
		file ??= ReadWhole( content, path, decode );
		return cube ? file?.CompressHdr() : file;
	}

	/// <summary>
	/// Read every mip into pooled storage, or return null for a missing file. Disable decoding to let staging decompress
	/// directly into the upload buffer.
	/// </summary>
	internal static TextureFile ReadWhole( ContentFiles content, string path, bool decode = true )
	{
		var data = content.TryReadPrefixPooled( path, long.MaxValue );
		return data.IsNull ? null : TextureFile.ReadPooled( data, 0, decode );
	}
}
