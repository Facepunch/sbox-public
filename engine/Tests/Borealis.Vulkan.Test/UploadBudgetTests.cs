using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Content;
using Borealis.Source2.Materials;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>
/// The one admission budget content uploads share (<see cref="UploadBudget"/>), and what texture streaming admits by video
/// memory (<see cref="TextureStreamer.Admit"/>).
/// </summary>
[TestClass]
[DoNotParallelize]
public class UploadBudgetTests : GpuTest
{
	const long MiB = 1 << 20;

	[TestMethod]
	public void TexturePoolShrinksQuicklyAndRecoversWithHysteresis()
	{
		var pool = new TextureStreamer.AdaptivePool();
		var tick = System.Diagnostics.Stopwatch.Frequency / 2;
		long? Update( int step, int resident, int room ) => pool.Update( step * tick, resident * MiB, room * MiB, 256 * MiB, 100 * MiB );

		Assert.IsNull( Update( 2, 512, 500 ), "no throttle on initial load" );
		Assert.AreEqual( 512 * MiB, Update( 2, 512, -200 ), "wait for the next sample under soft pressure" );
		Assert.AreEqual( 384 * MiB, Update( 3, 512, -200 ), "shrink at 256 MiB/s" );
		Assert.AreEqual( 384 * MiB, Update( 4, 384, 90 ), "hold inside the growth margin" );
		Assert.AreEqual( 416 * MiB, Update( 5, 384, 200 ), "grow at 64 MiB/s" );
		Assert.AreEqual( 140 * MiB, Update( 5, 384, -500 ), "cover the overshoot immediately between samples" );
		Assert.AreEqual( 384 * MiB, Update( 5, 384, 30 ), "stop evicting as soon as the pressure clears" );
	}

	[TestMethod]
	public void AdaptivePoolAccountsForPendingSwapsAndExplicitLimits()
	{
		var (available, video, growth) = TextureStreamer.Admit( -200, 100, 30, 50, 20, 2, 10, 30, -128 );
		Assert.AreEqual( -108, available, "already shrinking by 20" );
		Assert.AreEqual( -330, video, "replacements still need full video room" );
		Assert.IsTrue( growth < 0 );
		Assert.AreEqual( -250, TextureStreamer.Admit( 100, 10, 0, 0, -250, 0, 0, 0, 500 ).Available );
	}

	/// <summary>
	/// A build growing a texture makes a whole new image beside the one it replaces, so video memory is charged the whole
	/// image until it's made, not what it adds to the resident bytes: charged the difference, a build of 8 MiB over a 2 MiB
	/// image left 4 MiB of a 10 MiB room for more growth, and the two overran it by the 2 MiB still held.
	/// </summary>
	[TestMethod]
	public void GrowthIsChargedItsWholeImage()
	{
		var (_, videoGrow, budgetGrow) = TextureStreamer.Admit( videoRoom: 10 * MiB, growMargin: 0, unmade: 8 * MiB, returning: 2 * MiB, budgetLeft: long.MaxValue / 4, budgetMargin: 0, growing: 6 * MiB, shrinking: 0 );
		Assert.AreEqual( 2 * MiB, videoGrow );
		Assert.IsTrue( budgetGrow > videoGrow, "no texture budget: video memory is what limits" );
	}

	/// <summary>
	/// The texture budget (<see cref="BackendDevice.TextureBudgetBytes"/>) is of resident bytes: a build is charged what it adds
	/// to them, so a texture that fits the budget once swapped in can still grow into it.
	/// </summary>
	[TestMethod]
	public void TextureBudgetIsChargedResidentBytes()
	{
		var (_, _, budgetGrow) = TextureStreamer.Admit( videoRoom: 1024 * MiB, growMargin: 0, unmade: 8 * MiB, returning: 2 * MiB, budgetLeft: 10 * MiB, budgetMargin: 0, growing: 6 * MiB, shrinking: 0 );
		Assert.AreEqual( 4 * MiB, budgetGrow );
	}

	/// <summary>
	/// Memory on its way back (images replacements replace, what's retiring) keeps mips from being given back for room that's
	/// coming anyway, but isn't room to grow into until it's free.
	/// </summary>
	[TestMethod]
	public void ReturningMemoryHoldsGiveBackButNotGrowth()
	{
		var (available, videoGrow, _) = TextureStreamer.Admit( videoRoom: -4 * MiB, growMargin: 0, unmade: 0, returning: 6 * MiB, budgetLeft: long.MaxValue / 4, budgetMargin: 0, growing: 0, shrinking: 0 );
		Assert.AreEqual( 2 * MiB, available, "nothing given back: 6 MiB is coming back for a 4 MiB shortfall" );
		Assert.IsTrue( videoGrow < 0, "and nothing grows meanwhile" );
	}

	/// <summary>
	/// Short of room for the finest mip it can reach, a texture grows to the finest mip that fits, finer than what it holds:
	/// its whole new image within video memory's room, what that adds to the resident bytes within the texture budget's,
	/// each checked on its own, either alone the limit. What growths started take from each is seen through the streamer
	/// itself (TextureStreamingTests.ASecondTextureGrowsWithinWhatTheFirstLeft).
	/// </summary>
	[TestMethod]
	public void GrowthTakesTheFinestMipBothRoomsAfford()
	{
		// Mips of 64, 16, 4 and 1 MiB, holding the last
		long[] mips = [64 * MiB, 16 * MiB, 4 * MiB, 1 * MiB];
		const long Unlimited = long.MaxValue / 4;

		Assert.AreEqual( 0, TextureStreamer.FinestAffordable( mips, 0, 3, MiB, Unlimited, Unlimited, out var bytes ) );
		Assert.AreEqual( 85 * MiB, bytes, "room for all of it" );

		Assert.AreEqual( 1, TextureStreamer.FinestAffordable( mips, 0, 3, MiB, 25 * MiB, Unlimited, out bytes ), "video memory alone the limit" );
		Assert.AreEqual( 21 * MiB, bytes, "its whole image within video memory's room" );

		Assert.AreEqual( 2, TextureStreamer.FinestAffordable( mips, 0, 3, MiB, Unlimited, 10 * MiB, out bytes ), "the budget alone the limit" );
		Assert.AreEqual( 5 * MiB, bytes, "what it adds within the budget" );

		// Mip 1's image fits video memory's room, but what it adds doesn't fit the budget's
		Assert.AreEqual( 2, TextureStreamer.FinestAffordable( mips, 0, 3, MiB, 22 * MiB, 19 * MiB, out bytes ), "both checked" );
		Assert.AreEqual( 5 * MiB, bytes );

		Assert.AreEqual( -1, TextureStreamer.FinestAffordable( mips, 0, 3, MiB, MiB, Unlimited, out _ ), "nothing finer fits" );
		Assert.AreEqual( -1, TextureStreamer.FinestAffordable( mips, 3, 3, MiB, Unlimited, Unlimited, out _ ), "nothing finer wanted" );
		Assert.AreEqual( 1, TextureStreamer.FinestAffordable( mips, 1, 2, 5 * MiB, Unlimited, Unlimited, out bytes ), "from what it can reach" );
		Assert.AreEqual( 21 * MiB, bytes );
	}

	/// <summary>
	/// Each use uploads up to its share of the frame, the frame's bytes (<see cref="UploadBudget.FrameBytes"/>) cap them
	/// together, and a new frame starts with nothing spent; frames a use spent its whole share in are counted.
	/// </summary>
	[TestMethod]
	public void UsesShareTheFrame()
	{
		var budget = new UploadBudget( Device );
		budget.BeginFrame();
		budget.SetShare( UploadUse.Models, 32 * MiB );
		budget.SetShare( UploadUse.Textures, 16 * MiB );
		Assert.AreEqual( 32 * MiB, budget.Room( UploadUse.Models ) );
		Assert.AreEqual( 0, budget.Room( UploadUse.Meshlets ), "a use with no share uploads nothing" );

		budget.Charge( UploadUse.Textures, 12 * MiB );
		Assert.AreEqual( 4 * MiB, budget.Room( UploadUse.Textures ), "what's left of its share" );
		budget.Charge( UploadUse.Textures, 4 * MiB );
		Assert.AreEqual( 0, budget.Room( UploadUse.Textures ), "its share spent" );
		Assert.AreEqual( 32 * MiB, budget.Room( UploadUse.Models ), "the frame's 48 MiB less the 16 spent" );

		budget.FrameBytes = 20 * MiB;
		budget.SetShare( UploadUse.Models, 32 * MiB );
		Assert.AreEqual( 4 * MiB, budget.Room( UploadUse.Models ), "a frame's bytes cap the uses together" );

		budget.BeginFrame();
		Assert.AreEqual( 1, budget.FramesAtShare( UploadUse.Textures ) );
		Assert.AreEqual( 0, budget.FramesAtShare( UploadUse.Models ) );
		Assert.AreEqual( 16 * MiB, budget.Room( UploadUse.Textures ) );
		Assert.AreEqual( 16 * MiB, budget.Uploaded( UploadUse.Textures ) );
		Assert.AreEqual( 16 * MiB, budget.StagingBytes, "last frame's bytes may still be read by the GPU (an estimate: not checked for completion)" );

		// What a worker holds for an upload to come counts as staging (or incoming, for an image) until it's let go
		budget.Hold( 3 * MiB, 5 * MiB );
		Assert.AreEqual( 19 * MiB, budget.StagingBytes );
		Assert.AreEqual( Device.ReplacingBytes + 5 * MiB, budget.IncomingBytes );
		budget.Release( 3 * MiB, 5 * MiB );
		Assert.AreEqual( 16 * MiB, budget.StagingBytes );
	}

	/// <summary>
	/// The peak of video memory in use covers what's made and freed between two frames' starts: a 64 MiB image made and
	/// destroyed with no frame between still shows in it (sampled at frames' starts it didn't).
	/// </summary>
	[TestMethod]
	public void PeakCoversWhatComesAndGoesBetweenFrames()
	{
		var budget = new UploadBudget( Device );
		budget.BeginFrame();
		budget.ResetPeak();
		var before = budget.PeakVideoUsed;
		var big = Device.CreateTexture( TextureInfo.Texture2D( 4096, 4096, Format.RGBA8Unorm, name: "Transient" ) );
		Device.Destroy( big );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Device.WaitIdle();
		Device.BeginFrame();
		budget.BeginFrame();
		Assert.IsTrue( budget.PeakVideoUsed >= before + (64L << 20), $"peak {budget.PeakVideoUsed >> 20} MiB, from {before >> 20} MiB" );
	}

	/// <summary>
	/// A build whose image a worker makes between the streamer seeing which builds have images and sampling the heap is
	/// charged in full as having none (the heap may or may not hold it yet), not in neither.
	/// </summary>
	[TestMethod]
	public void ABuildMadeWhileRoomIsMeasuredIsCharged()
	{
		var path = AStreamingTexture();
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var texture = (BackendTexture)backend.MaterialTextureFile( path );
		var stream = texture.Stream;
		var streamer = backend.Streamer;

		// Its read never finishes until the end: the build stays in flight. Cleaned up whatever the assertions find, or the
		// backend's disposal (Finish) would wait on the read for ever
		var read = new TaskCompletionSource<TextureFile>();
		var build = new TextureStreamer.Build { Texture = stream, Top = 0, Bytes = stream.BytesFrom( 0 ), Gpu = Device, Uploads = backend.Uploads, Read = read.Task };
		streamer.AddBuildForTests( build );
		var incoming = backend.Uploads.HeldIncomingBytes;
		try
		{
			streamer.BeforeVideoSample = () =>
			{
				if ( !build.Made ) build.Take( Device.CreateTexture( TextureInfo.Texture2D( texture.Width, texture.Height, Format.RGBA8Unorm, name: "Made meanwhile" ) ) );
			};

			backend.BeginFrame();
			Assert.IsTrue( build.Made );
			Assert.AreEqual( build.Bytes, streamer.LastUnmade, "charged as unmade: it had no image when the builds were looked at" );
			Assert.AreEqual( incoming + Device.MemorySizeOf( build.Image ), backend.Uploads.HeldIncomingBytes, "and counted as incoming once made" );

			streamer.BeforeVideoSample = null;
			backend.BeginFrame();
			Assert.AreEqual( 0, streamer.LastUnmade, "the next measure finds it made" );
		}
		finally
		{
			streamer.BeforeVideoSample = null;
			streamer.RemoveBuildForTests( build );
			build.LetGo();
			if ( build.Image.IsValid ) Device.Destroy( build.Image );
			read.TrySetResult( null );
		}

		Assert.AreEqual( incoming, backend.Uploads.HeldIncomingBytes );
		Device.WaitIdle();
	}

	/// <summary>
	/// A texture read ahead on a worker (a sky cube here) reserves the image and staging it makes there before it makes them,
	/// held in the budget as incoming and staging until it's made. Made, its staged copy is charged to the models' share once,
	/// exactly its staging's bytes; and a second one ready in a frame whose models' share is spent waits for the next.
	/// </summary>
	[TestMethod]
	public void ReadAheadHoldsItsImageUntilMade()
	{
		var root = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( root is null ) Missing.Content( "No game content" );
		var paths = new List<string>();
		foreach ( var file in Directory.EnumerateFiles( Path.Combine( root, "materials" ), "*.vtex_c", SearchOption.AllDirectories ).Order( StringComparer.Ordinal ) )
		{
			if ( new FileInfo( file ).Length < 1 << 20 ) continue;
			var read = TextureFile.Load( file );
			if ( read.Format == Format.Unknown || read.Dimension == TextureDimension.Texture3D || read.MipBytes( 0 ) < 1 << 20 ) continue;
			paths.Add( Path.GetRelativePath( root, file ).Replace( '\\', '/' )[..^2] );
			if ( paths.Count == 2 ) break;
		}

		if ( paths.Count < 2 ) Missing.Content( "No two textures big enough to be made ahead" );

		// Staged ahead from a 1 MiB top mip, not 4: the core content has none that big
		var stageAhead = BackendDevice.StageAheadBytes;
		BackendDevice.StageAheadBytes = 1 << 20;
		try
		{
			ReadAhead( paths[0], paths[1] );
		}
		finally
		{
			BackendDevice.StageAheadBytes = stageAhead;
		}
	}

	void ReadAhead( string path, string second )
	{
		using var backend = new BackendDevice( Device );
		var uploads = backend.Uploads;
		var (staging, incoming) = (uploads.HeldStagingBytes, uploads.HeldIncomingBytes);
		backend.BeginFrame();
		Assert.IsNull( backend.LoadTextureAsync( path, out var pending ) );
		Assert.IsTrue( pending );
		for ( int i = 0; i < 400 && uploads.HeldStagingBytes == staging; i++ ) Thread.Sleep( 5 );
		Assert.IsTrue( uploads.HeldIncomingBytes > incoming, "its image, made on the worker, is incoming" );
		Assert.IsTrue( uploads.HeldStagingBytes > staging, "and its staged mips staging" );
		Assert.IsTrue( uploads.StagingBytes >= uploads.HeldStagingBytes );
		var staged = uploads.HeldStagingBytes - staging;

		object made = null;
		var models = uploads.Uploaded( UploadUse.Models );
		for ( int i = 0; i < 400 && made is null; i++ )
		{
			backend.BeginFrame();
			made = backend.LoadTextureAsync( path, out _ );
			if ( made is null ) Thread.Sleep( 5 );
		}

		Assert.IsNotNull( made );
		Assert.AreEqual( staged, uploads.Uploaded( UploadUse.Models ) - models, "its staged copy is charged once, its staging's bytes" );
		Assert.AreEqual( incoming, uploads.HeldIncomingBytes, "made: no longer held" );
		Assert.AreEqual( staging, uploads.HeldStagingBytes );

		// The second, read and ready, in a frame whose models' share is spent: it waits
		backend.BeginFrame();
		Assert.IsNull( backend.LoadTextureAsync( second, out pending ) );
		for ( int i = 0; i < 400 && uploads.HeldStagingBytes == staging; i++ ) Thread.Sleep( 5 );
		Thread.Sleep( 200 );
		backend.BeginFrame();
		uploads.Charge( UploadUse.Models, 1L << 40 );
		Assert.IsNull( backend.LoadTextureAsync( second, out pending ), "no room: not made" );
		Assert.IsTrue( pending );
		backend.BeginFrame();
		Assert.IsNotNull( backend.LoadTextureAsync( second, out _ ), "made the next frame" );
		Device.WaitIdle();
	}

	/// <summary>
	/// Two workers reserving what they'll make ahead (<see cref="UploadBudget.TryHold"/>) under a limit: the second waits for room
	/// while the first holds it, gets it once the first lets go, and one alone always gets room, however big.
	/// </summary>
	[TestMethod]
	public void WorkersReserveBeforeTheyMake()
	{
		var budget = new UploadBudget( Device ) { HeldLimitBytes = 10 * MiB };
		Assert.IsTrue( budget.TryHold( 8 * MiB, 0 ), "the first has room" );
		Assert.IsFalse( budget.TryHold( 0, 4 * MiB ), "the second doesn't while the first holds it" );
		Assert.AreEqual( 1, budget.HoldsRefused );
		budget.Release( 8 * MiB, 0 );
		Assert.IsTrue( budget.TryHold( 0, 4 * MiB ), "and has once it's let go" );
		budget.Release( 0, 4 * MiB );
		Assert.IsTrue( budget.TryHold( 64 * MiB, 0 ), "one alone gets room, however big" );
		budget.Release( 64 * MiB, 0 );
		Assert.AreEqual( 64 * MiB, budget.PeakHeldBytes );
		Assert.AreEqual( 0, budget.HeldStagingBytes + budget.HeldIncomingBytes );
	}

	/// <summary>
	/// With no room to hold anything ahead, a streamed texture's build makes its image on the frame's thread instead of the
	/// worker's, and still grows to every mip.
	/// </summary>
	[TestMethod]
	public void WithNoRoomToHoldABuildsImageTheFrameMakesIt()
	{
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		backend.Uploads.HeldLimitBytes = 0;
		var blocker = backend.Uploads.TryHold( 1, 0 );
		Assert.IsTrue( blocker );
		var texture = (BackendTexture)backend.MaterialTextureFile( AStreamingTexture() );
		var stream = texture.Stream;
		using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );
		for ( int frame = 0; frame < 200 && stream.ResidentTop > 0; frame++ )
		{
			backend.AskTextures( material, TextureSizes.All );
			backend.BeginFrame();
			Thread.Sleep( 5 );
		}

		Assert.AreEqual( 0, stream.ResidentTop );
		Assert.IsTrue( backend.Uploads.HoldsRefused > 0, "the worker was refused" );
		backend.Uploads.Release( 1, 0 );
		Device.WaitIdle();
	}

	/// <summary>
	/// A unit that can't be split (a meshlet range, a LOD chain) goes only if it fits what's left of the frame, shared with
	/// the other uses: with 1 MiB left after another use's uploads, an 8 MiB chain waits. One bigger than its use's whole
	/// share goes, alone, in a frame nothing has uploaded in yet, and the frame counts as over the share.
	/// </summary>
	[TestMethod]
	public void UnitsWaitForRoomTheFrameHasLeft()
	{
		var budget = new UploadBudget( Device ) { FrameBytes = 17 * MiB };
		budget.BeginFrame();
		budget.SetShare( UploadUse.Meshlets, 16 * MiB );
		budget.SetShare( UploadUse.Lods, 16 * MiB );
		budget.Charge( UploadUse.Meshlets, 16 * MiB );
		Assert.AreEqual( 1 * MiB, budget.Room( UploadUse.Lods ) );
		Assert.IsFalse( budget.Admits( UploadUse.Lods, 0, 8 * MiB ), "an 8 MiB chain waits: 1 MiB of the frame is left" );
		Assert.IsTrue( budget.Admits( UploadUse.Lods, 0, 1 * MiB ) );
		Assert.IsFalse( budget.Admits( UploadUse.Lods, 0, 20 * MiB ), "too big for its share, but the frame isn't empty" );

		budget.BeginFrame();
		Assert.IsTrue( budget.Admits( UploadUse.Lods, 0, 8 * MiB ), "the next frame it fits" );
		Assert.IsTrue( budget.Admits( UploadUse.Lods, 0, 20 * MiB ), "bigger than the whole share: alone in an empty frame" );
		Assert.IsFalse( budget.Admits( UploadUse.Lods, 1, 20 * MiB ), "but not after anything else of its own" );
		budget.Charge( UploadUse.Lods, 20 * MiB );
		budget.BeginFrame();
		Assert.AreEqual( 1, budget.FramesOverShare( UploadUse.Lods ) );
	}

	/// <summary>
	/// A material made for a model or a sky (<see cref="BackendDevice.ModelMaterialAsync"/>) counts what its textures upload in
	/// the models' share, as a model does: a model made after it in the frame has that much less.
	/// </summary>
	[TestMethod]
	public void ModelMaterialsAreChargedToTheModelsShare()
	{
		var root = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( root is null ) Missing.Content( "No game content" );
		using var backend = new BackendDevice( Device );
		var uploaded = backend.Uploads.Uploaded( UploadUse.Models );
		foreach ( var file in Directory.EnumerateFiles( Path.Combine( root, "materials" ), "*.vmat_c", SearchOption.AllDirectories ).Order( StringComparer.Ordinal ).Take( 20 ) )
		{
			var path = Path.GetRelativePath( root, file ).Replace( '\\', '/' )[..^2];
			for ( int i = 0; i < 200; i++ )
			{
				backend.BeginFrame();
				backend.ModelMaterialAsync( path, out var pending );
				if ( !pending ) break;
				Thread.Sleep( 5 );
			}

			if ( backend.Uploads.Uploaded( UploadUse.Models ) > uploaded ) break;
		}

		Assert.IsTrue( backend.Uploads.Uploaded( UploadUse.Models ) > uploaded, "its textures' uploads were charged" );
		Device.WaitIdle();
	}

	static string AStreamingTexture()
	{
		var root = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( root is null ) Missing.Content( "No game content" );
		foreach ( var file in Directory.EnumerateFiles( Path.Combine( root, "materials" ), "*.vtex_c", SearchOption.AllDirectories ).Order( StringComparer.Ordinal ) )
		{
			if ( new FileInfo( file ).Length < 256 << 10 ) continue;
			if ( TextureStreamer.Streams( TextureFile.Load( file ) ) ) return Path.GetRelativePath( root, file ).Replace( '\\', '/' )[..^2];
		}

		Missing.Content( "No streaming textures in the core content" );
		return null;
	}
}
