using Borealis.Backend;
using Sandbox.Diagnostics;
using Sandbox.Mounting;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace TextureTests;

[TestClass]
[DoNotParallelize]
public class TextureSourceTests
{
	[TestMethod]
	public void AuthoredAndGeneratedLevels()
	{
		int calls = 0;
		using var texture = Texture.Create( 8, 2 ).WithMipSource( 2, request =>
		{
			calls++;
			Assert.AreEqual( 2, request.Count );
			foreach ( var mip in request.Mips )
			{
				Assert.AreEqual( 8 >> mip.Level, mip.Width );
				Assert.AreEqual( 2 >> mip.Level, mip.Height );
				Assert.AreEqual( mip.Width * 4, mip.RowPitch );
				Assert.AreEqual( mip.RowPitch * mip.Height, mip.Data.Length );
				for ( int i = 0; i < mip.Width * mip.Height; i++ )
					mip.Data.Slice( i * 4, 4 ).Fill( (byte)(mip.Level * 10 + i * 2) );
			}
		} ).WithMips().Finish();

		Assert.AreEqual( 4, texture.Mips );
		Assert.AreEqual( 1, calls );
		Assert.IsNull( TextureStreamSource.SourceOf( texture ) );
		Assert.AreEqual( 2, texture.GetPixel( 1, 0 ).r );
		Assert.AreEqual( 12, texture.GetPixel( 1, 0, 1 ).r );
		Assert.AreEqual( 11, texture.GetPixel( 0, 0, 2 ).r );
		Assert.AreEqual( 13, texture.GetPixel( 0, 0, 3 ).r );
	}

	[TestMethod]
	public void OddSizeIncludesLastColumn()
	{
		using var texture = Texture.Create( 3, 1 ).WithPixelSource( pixels =>
		{
			pixels.Clear();
			pixels[8] = 90;
		} ).WithMips().Finish();
		Assert.AreEqual( 30, texture.GetPixel( 0, 0, 1 ).r );
	}

	[TestMethod]
	public void Bc2ExplicitAlpha()
	{
		using var texture = Texture.Create( 5, 3, ImageFormat.DXT3 ).WithMipSource( 1, request =>
		{
			var data = request[0].Data;
			data.Clear();
			data[0] = 0x73;
			data[9] = 0xf8;
			data[16 + 4] = 0x0f;
			data[16 + 8] = 0x1f;
		} ).Finish();
		Assert.AreEqual( new Color32( 255, 0, 0, 51 ), texture.GetPixel( 0, 0 ) );
		Assert.AreEqual( new Color32( 255, 0, 0, 119 ), texture.GetPixel( 1, 0 ) );
		Assert.AreEqual( new Color32( 0, 0, 255, 255 ), texture.GetPixel( 4, 2 ) );
	}

	[TestMethod]
	public void CompressedPartialChainAndNamedReuse()
	{
		string name = $"source-{Guid.NewGuid()}";
		using var texture = Texture.Create( 9, 5, ImageFormat.DXT1 ).WithName( name ).WithAnonymous( false )
			.WithMipSource( 3, request =>
			{
				Assert.AreEqual( 24, request[0].RowPitch );
				Assert.AreEqual( 48, request[0].Data.Length );
				Assert.AreEqual( 8, request[1].Data.Length );
				Assert.AreEqual( 8, request[2].Data.Length );
				foreach ( var mip in request.Mips ) mip.Data.Fill( (byte)(mip.Level + 1) );
			} ).Finish();

		Assert.AreEqual( 3, texture.Mips );
		var again = Texture.Create( 4, 4 ).WithName( name ).WithAnonymous( false )
			.WithPixelSource( _ => throw new Exception( "Read on cache hit" ) ).Finish();
		Assert.AreSame( texture, again );
		Assert.AreEqual( 64, texture.InitialPixels.Length );
		Assert.AreEqual( 3, texture.InitialPixels[0] );
		Assert.AreEqual( 1, texture.InitialPixels[^1] );
	}

	[TestMethod]
	public void NamedCreationKeepsTheOriginalPixelsBeforeFirstUse()
	{
		string name = $"named-{Guid.NewGuid()}";
		using var texture = Texture.Create( 1, 1 ).WithName( name ).WithAnonymous( false )
			.WithData( new byte[] { 9, 8, 7, 255 } ).Finish();
		var again = Texture.Create( 1, 1 ).WithName( name ).WithAnonymous( false )
			.WithData( new byte[] { 1, 2, 3, 255 } ).Finish();
		Assert.AreSame( texture, again );
		Assert.AreEqual( new Color32( 9, 8, 7, 255 ), texture.GetPixel( 0, 0 ) );
	}

	[TestMethod]
	public void InvalidSourcesFailBeforePublication()
	{
		var builder = Texture.Create( 8, 4 ).WithPixelSource( _ => { } );
		Assert.ThrowsException<InvalidOperationException>( () => builder.WithData( new byte[128] ).Finish() );
		Assert.ThrowsException<InvalidOperationException>( () => builder.WithUAVBinding().Finish() );
		Assert.ThrowsException<InvalidOperationException>( () => builder.WithMipSource( 1, _ => { } ) );
		Assert.ThrowsException<ArgumentException>( () => Texture.Create( 4, 4 ).WithMipSource( 4, _ => { } ).Finish() );
		Assert.ThrowsException<NotSupportedException>( () => Texture.Create( 8, 4, ImageFormat.DXT5 ).WithPixelSource( _ => { } ).WithMips().Finish() );
		Assert.ThrowsException<EndOfStreamException>( () => Texture.Create( 4, 4 ).WithPixelSource( _ => throw new EndOfStreamException() ).Finish() );
	}

	static void WithDevice( Action<BorealisVulkanRenderBackend> test )
	{
		TestGraphics.Require();
		var messages = new ConcurrentQueue<string>();
		using var backend = BorealisVulkanRenderBackend.Create( validation: true, message: m =>
		{
			if ( m.Severity == Borealis.Vulkan.MessageSeverity.Error ) messages.Enqueue( m.Text );
		} );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( backend );
		try
		{
			backend.Services.StreamTextures = true;
			backend.Device.ReplaceAfterSeconds = 0;
			test( backend );
			Assert.AreEqual( 0, backend.ValidationErrors, string.Join( Environment.NewLine, messages ) );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}
	}

	static void Frames( BorealisVulkanRenderBackend backend, Func<bool> done )
	{
		for ( int i = 0; i < 500 && !done(); ++i )
		{
			backend.NextFrame();
			Thread.Sleep( 2 );
		}
		Assert.IsTrue( done(), "Timed out waiting for texture streaming" );
	}

	[TestMethod]
	public void TailPromotionEvictionAndCopy() => WithDevice( backend =>
	{
		var calls = new ConcurrentQueue<(int First, int Last, int Thread)>();
		int caller = Environment.CurrentManagedThreadId;
		using var texture = Texture.Create( 512, 256 ).WithMipSource( 8, request =>
		{
			calls.Enqueue( (request[0].Level, request[request.Count - 1].Level, Environment.CurrentManagedThreadId) );
			foreach ( var mip in request.Mips ) mip.Data.Fill( (byte)(10 + mip.Level) );
		} ).Finish();
		using var copy = Texture.Create( 1, 1 ).Finish();
		copy.CopyFrom( texture );
		texture.Dispose();
		using var view = (BackendTexture)backend.BorealisViewOf( copy );
		var stream = view.Stream;
		var device = backend.Services;
		var streamer = device.Streamer;
		Assert.AreEqual( 512, view.Width );
		Assert.AreEqual( 256, view.Height );
		Assert.AreEqual( 8, view.Mips );
		Assert.AreEqual( 2, stream.ResidentTop );
		Assert.AreEqual( (2, 7, caller), calls.Single() );
		Assert.AreEqual( 11, copy.GetPixel( 0, 0, 1 ).r );
		Assert.AreEqual( (1, 1, caller), calls.Last() );

		copy.MarkUsed( copy.Width );
		void WaitFor( int top ) => Frames( backend, () => stream.ResidentTop == top && !backend.Device.IsReplacing( view.Handle ) );
		WaitFor( 0 );
		Assert.AreNotEqual( caller, calls.Last().Thread );
		Assert.AreEqual( 0, calls.Last().First );
		Assert.AreEqual( 1, calls.Last().Last );
		Assert.AreEqual( 6, streamer.MipsCopied );
		Assert.AreEqual( 10, copy.GetPixel( 1, 1 ).r );
		Assert.AreEqual( 17, copy.GetPixel( 0, 0, 7 ).r );

		streamer.MaxSide = 128;
		WaitFor( 2 );
		Assert.AreEqual( 3, calls.Count, "Evict to the prepared tail without a read" );
		streamer.MaxSide = 0;
		device.AskTexture( view, 512 );
		WaitFor( 0 );
		Assert.AreEqual( 4, calls.Count );
		copy.Update( new byte[] { 33, 22, 11, 255 }, 0, 0, 1, 1 );
		Assert.IsNull( TextureStreamSource.SourceOf( copy ) );
		Assert.AreEqual( (0, 0, caller), calls.Last(), "Partial updates only need the original base level" );
		Assert.AreEqual( 33, copy.GetPixel( 0, 0 ).r );
		Assert.AreEqual( 10, copy.GetPixel( 2, 2 ).r );
	} );

	[TestMethod]
	public void RepeatedFailuresBackOffAndRecover() => WithDevice( backend =>
	{
		int attempts = 0;
		using var texture = Levels( 256, 128, level =>
		{
			if ( level == 0 && Interlocked.Increment( ref attempts ) <= 4 ) throw new EndOfStreamException();
		} );
		using var view = (BackendTexture)backend.BorealisViewOf( texture );
		Assert.AreEqual( 1, view.Stream.TailTop );
		var streamer = backend.Services.Streamer;
		streamer.WindowFrames = 2;
		Frames( backend, () =>
		{
			backend.Services.AskTexture( view, 256 );
			return streamer.ReadFailures == 4;
		} );

		for ( int i = 0; i < 4 * streamer.WindowFrames; i++ )
		{
			backend.Services.AskTexture( view, 256 );
			backend.NextFrame();
		}
		Assert.AreEqual( 4, Volatile.Read( ref attempts ) );
		Assert.AreEqual( 1, view.Stream.ResidentTop );
		Frames( backend, () =>
		{
			backend.Services.AskTexture( view, 256 );
			return view.Stream.ResidentTop == 0 && !backend.Device.IsReplacing( view.Handle );
		} );
		Assert.AreEqual( 5, attempts );
		Assert.AreEqual( 10, texture.GetPixel( 0, 0 ).r );
	} );

	[TestMethod]
	public void FailedReadRetriesAndDisposalDropsInFlightRead() => WithDevice( backend =>
	{
		using var started = new ManualResetEventSlim();
		using var resume = new ManualResetEventSlim();
		int attempts = 0;
		using var texture = Texture.Create( 512, 512 ).WithMipSource( 10, request =>
		{
			if ( request[0].Level == 0 )
			{
				if ( Interlocked.Increment( ref attempts ) == 1 ) throw new IOException( "Temporary failure" );
				started.Set();
				resume.Wait( 5000 );
			}
			foreach ( var mip in request.Mips ) mip.Data.Fill( 42 );
		} ).Finish();
		using var view = (BackendTexture)backend.BorealisViewOf( texture );
		var device = backend.Services;
		var streamer = device.Streamer;
		streamer.WindowFrames = 4;
		int resident;
		long written;
		try
		{
			Frames( backend, () =>
			{
				device.AskTexture( view, 512 );
				return started.IsSet;
			} );
			Assert.IsTrue( streamer.ReadFailures > 0 );
			Assert.IsTrue( streamer.UnreadableRetried > 0 );
			// An intermediate level may have succeeded while the finest was waiting to retry.
			resident = view.Stream.ResidentTop;
			written = streamer.WrittenBytes;
			texture.Dispose();
			Assert.IsNull( TextureStreamSource.SourceOf( texture ) );
		}
		finally
		{
			resume.Set();
		}
		Frames( backend, () => streamer.BuildsInFlight == 0 );
		Assert.AreEqual( resident, view.Stream.ResidentTop, "A retained view must not publish a disposed owner's promotion" );
		Assert.AreEqual( written, streamer.WrittenBytes );
	} );

	static Texture Levels( int width = 512, int height = 256, Action<int> onRead = null ) =>
		Texture.Create( width, height ).WithMipSource( 8, request =>
		{
			onRead?.Invoke( request[0].Level );
			foreach ( var mip in request.Mips ) mip.Data.Fill( (byte)(10 + mip.Level) );
		} ).Finish();

	[TestMethod]
	public void CopyUsesLogicalMipsAndPreservesDestinationLevels() => WithDevice( backend =>
	{
		var reads = new ConcurrentQueue<int>();
		using var texture = Levels( onRead: reads.Enqueue );
		using var destination = Texture.Create( 512, 256 ).WithMipSource( 8, request =>
		{
			Assert.AreNotEqual( 0, request[0].Level );
			foreach ( var mip in request.Mips ) mip.Data.Fill( 55 );
		} ).Finish();
		using var view = (BackendTexture)backend.BorealisViewOf( texture );
		backend.BeginBlock();
		try
		{
			backend.CopyTexture( texture, destination, 0, 0, 0, 0 );
			backend.CopyTexture( texture, destination, 3, 0, 3, 0 );
		}
		finally
		{
			backend.EndBlock();
		}
		Frames( backend, () => backend.PendingCopies == 0 );
		Assert.IsNull( TextureStreamSource.SourceOf( destination ) );
		Assert.AreEqual( 10, destination.GetPixel( 0, 0 ).r );
		Assert.AreEqual( 10, destination.GetPixel( 511, 255 ).r );
		Assert.AreEqual( 55, destination.GetPixel( 0, 0, 1 ).r );
		Assert.AreEqual( 13, destination.GetPixel( 63, 31, 3 ).r );
		CollectionAssert.AreEqual( new[] { 2, 0 }, reads.ToArray() );
		Assert.AreEqual( 2, view.Stream.ResidentTop );
	} );

	[TestMethod]
	public void UnrelatedGraphicsCompletesWhileBothCopyReadsAreBlocked() => WithDevice( backend =>
	{
		using var started = new CountdownEvent( 2 );
		using var resume = new ManualResetEventSlim();
		int timedOut = 0;
		void HoldRead( int level )
		{
			if ( level >= 2 ) return; // initial tail
			started.Signal();
			if ( !resume.Wait( 5000 ) ) Interlocked.Increment( ref timedOut );
		}

		using var texture = Levels( onRead: HoldRead );
		using var destination = Levels( onRead: HoldRead );
		using var next = Texture.Create( 512, 256 ).WithData( new byte[512 * 256 * 4] ).Finish();
		try
		{
			backend.BeginBlock();
			try
			{
				backend.CopyTexture( texture, destination, 0, 0, 0, 0 );
				backend.CopyTexture( destination, next, 0, 0, 0, 0 );
			}
			finally
			{
				backend.EndBlock();
			}
			Assert.IsTrue( started.Wait( 3000 ), "Both reads should run independently" );
			var gpu = backend.Device;
			var point = gpu.Submit( gpu.BeginCommandList( name: "Unrelated graphics" ) );
			Assert.IsTrue( gpu.TryWait( point, TimeSpan.FromSeconds( 1 ) ), "The graphics queue stalled behind mount IO" );
			for ( int i = 0; i <= gpu.FramesInFlight; i++ ) backend.NextFrame();
			Assert.AreEqual( 0, next.GetPixel( 511, 255 ).r, "The previous contents remain visible" );
			Assert.IsNotNull( TextureStreamSource.SourceOf( destination ) );
			Assert.AreEqual( 0, Volatile.Read( ref timedOut ), "Recording or submitting waited on the archive" );
			texture.Dispose();
		}
		finally
		{
			resume.Set();
		}
		Frames( backend, () => backend.PendingCopies == 0 );
		Assert.AreEqual( 10, next.GetPixel( 511, 255 ).r );
		Assert.AreEqual( 11, destination.GetPixel( 255, 127, 1 ).r );
	} );

	[TestMethod]
	public void CopyKeepsPromotedDestinationMipsOnTheGpu() => WithDevice( backend =>
	{
		int reads = 0;
		using var destination = Levels( onRead: _ => Interlocked.Increment( ref reads ) );
		using var view = (BackendTexture)backend.BorealisViewOf( destination );
		backend.Services.AskTexture( view, 512 );
		Frames( backend, () => view.Stream.ResidentTop == 0 && !backend.Device.IsReplacing( view.Handle ) );
		var before = reads;
		using var source = Texture.Create( 512, 256 ).WithPixelSource( data => data.Fill( 99 ) ).Finish();
		Graphics.CopyTexture( source, destination );
		Assert.AreEqual( 99, destination.GetPixel( 511, 255 ).r );
		Assert.AreEqual( 11, destination.GetPixel( 255, 127, 1 ).r );
		Assert.AreEqual( before, reads );
	} );

	[TestMethod]
	public void CopyMissingCompressedMipUsesBlockPitch() => WithDevice( backend =>
	{
		using var source = Texture.Create( 513, 259, ImageFormat.DXT5 ).WithMipSource( 3, request =>
		{
			foreach ( var mip in request.Mips ) mip.Data.Fill( (byte)(77 + mip.Level) );
		} ).Finish();
		using var destination = Texture.Create( 513, 259, ImageFormat.DXT5 ).WithMipSource( 3, request =>
		{
			foreach ( var mip in request.Mips ) mip.Data.Fill( 33 );
		} ).Finish();
		Graphics.CopyTexture( source, destination );
		Frames( backend, () => backend.PendingCopies == 0 );
		var pixels = backend.ReadBytes( destination, 0 );
		Assert.AreEqual( 129 * 65 * 16, pixels.Length );
		Assert.AreEqual( 77, pixels[^1] );
		Assert.AreEqual( 33, backend.ReadBytes( destination, 1 )[0] );
	} );

	[TestMethod]
	public void FailedCopyLeavesThePreviousContentsIntact() => WithDevice( backend =>
	{
		using var texture = Levels( onRead: level =>
		{
			if ( level == 0 ) throw new IOException( "Archive lost" );
		} );
		using var destination = Texture.Create( 512, 256 ).WithPixelSource( pixels => pixels.Fill( 97 ) ).Finish();
		Graphics.CopyTexture( texture, destination );
		Frames( backend, () => backend.PendingCopies == 0 );
		Assert.AreEqual( 97, destination.GetPixel( 511, 255 ).r );
		using var good = Levels();
		Graphics.CopyTexture( good, destination );
		Frames( backend, () => backend.PendingCopies == 0 );
		Assert.AreEqual( 10, destination.GetPixel( 511, 255 ).r );
	} );

	[TestMethod]
	public void LateCopyDoesNotOverwriteANewerWriteOrBlockAnotherTarget() => WithDevice( backend =>
	{
		using var resume = new ManualResetEventSlim();
		using var started = new ManualResetEventSlim();
		int calls = 0;
		using var slow = Levels( onRead: level =>
		{
			if ( level != 0 ) return;
			Interlocked.Increment( ref calls );
			started.Set();
			resume.Wait( 5000 );
		} );
		using var first = Texture.Create( 512, 256 ).WithPixelSource( pixels => pixels.Fill( 41 ) ).Finish();
		using var chained = Texture.Create( 512, 256 ).WithPixelSource( pixels => pixels.Fill( 42 ) ).Finish();
		using var other = Texture.Create( 512, 256 ).WithPixelSource( pixels => pixels.Fill( 43 ) ).Finish();
		using var fast = Levels();
		using var replacement = Texture.Create( 512, 256 ).WithPixelSource( pixels => pixels.Fill( 87 ) ).Finish();
		try
		{
			Graphics.CopyTexture( slow, first );
			Assert.IsTrue( started.Wait( 2000 ) );
			Graphics.CopyTexture( slow, first );
			Graphics.CopyTexture( first, chained );
			Graphics.CopyTexture( replacement, first );
			Graphics.CopyTexture( fast, other );
			Frames( backend, () => backend.PendingCopies == 1 );
			Assert.AreEqual( 87, first.GetPixel( 0, 0 ).r );
			Assert.AreEqual( 42, chained.GetPixel( 0, 0 ).r );
			Assert.AreEqual( 10, other.GetPixel( 0, 0 ).r );
		}
		finally
		{
			resume.Set();
		}
		Frames( backend, () => backend.PendingCopies == 0 );
		Assert.AreEqual( 1, calls );
		Assert.AreEqual( 87, first.GetPixel( 0, 0 ).r );
		Assert.AreEqual( 10, chained.GetPixel( 0, 0 ).r );
	} );

	[TestMethod]
	public void ViewWriteStillSupersedesPendingCopyAfterHandBack() => WithDevice( backend =>
	{
		using var source = Levels();
		using var target = Texture.CreateRenderTarget().WithSize( 512, 256 ).WithFormat( ImageFormat.RGBA8888 ).Create();
		using var other = Texture.Create( 512, 256 ).WithData( new byte[512 * 256 * 4] ).Finish();
		target.Clear( Color.Green );
		Graphics.CopyTexture( source, target );
		Graphics.CopyTexture( target, other );
		Assert.AreEqual( 2, backend.PendingCopies );

		// The view took ownership and returned it before the next PublishCopies.
		target.MarkDrawnByView( true );
		target.DrawnByView = false;
		Frames( backend, () => backend.PendingCopies == 0 );
		Assert.AreEqual( new Color32( 0, 255, 0, 255 ), target.GetPixel( 0, 0 ) );
		Assert.AreEqual( 10, other.GetPixel( 0, 0 ).r, "The other destination still owns the shared read" );
	} );

	[TestMethod]
	public void BindingAPendingDestinationWarnsOnceAndKeepsTheVisiblePixels() => WithDevice( backend =>
	{
		using var source = Levels();
		using var target = Texture.CreateRenderTarget().WithSize( 512, 256 ).WithFormat( ImageFormat.RGBA8888 ).Create();
		using var renderTarget = RenderTarget.From( target );
		int warnings = 0;
		void Emitted( LogEvent e )
		{
			if ( e.Level == LogLevel.Warn && e.Message.Contains( "cancelled a pending texture copy" ) ) warnings++;
		}

		Logging.OnEmitted += Emitted;
		backend.BeginBlock();
		try
		{
			Graphics.CopyTexture( source, target );
			backend.ClearTexture( target, Color.Red );
			Assert.AreEqual( 0, warnings, "Whole writes supersede the copy silently" );
			for ( int i = 0; i < 2; i++ )
			{
				Graphics.CopyTexture( source, target );
				backend.BindRenderTarget( renderTarget );
				Assert.AreEqual( 0, backend.PendingCopies );
			}
			Assert.AreEqual( 1, warnings );
		}
		finally
		{
			backend.EndBlock();
			Logging.OnEmitted -= Emitted;
		}
		backend.NextFrame();
		Assert.AreEqual( new Color32( 255, 0, 0, 255 ), target.GetPixel( 0, 0 ) );
	} );

	[TestMethod]
	public void OmittedUpdateSizeExtendsToTheTextureEdges() => WithDevice( backend =>
	{
		using var texture = Levels();
		var source = TextureStreamSource.SourceOf( texture );
		var version = texture.DirtyVersion;
		var pixels = new byte[2 * 3 * 4];
		pixels.AsSpan().Fill( 42 );
		Assert.ThrowsException<ArgumentException>( () => texture.Update( pixels ) );
		Assert.ThrowsException<ArgumentException>( () => texture.Update( pixels, 509, 253 ) );
		Assert.AreSame( source, TextureStreamSource.SourceOf( texture ) );
		Assert.AreEqual( version, texture.DirtyVersion );

		texture.Update( pixels, 510, 253 );
		Assert.AreEqual( 42, texture.GetPixel( 510, 253 ).r );
		Assert.AreEqual( 42, texture.GetPixel( 511, 255 ).r );
		Assert.AreEqual( 10, texture.GetPixel( 509, 253 ).r );
	} );

	[TestMethod]
	public void DisposalAndCpuUpdatesCancelPendingCopies() => WithDevice( backend =>
	{
		using var resume = new ManualResetEventSlim();
		using var started = new CountdownEvent( 2 );
		using var source = Levels( onRead: level =>
		{
			if ( level != 0 ) return;
			started.Signal();
			resume.Wait( 5000 );
		} );
		using var disposed = Texture.Create( 512, 256 ).WithPixelSource( pixels => pixels.Clear() ).Finish();
		using var updated = Texture.Create( 512, 256 ).WithPixelSource( pixels => pixels.Fill( 17 ) ).Finish();
		int warnings = 0;
		void Emitted( LogEvent e )
		{
			if ( e.Level == LogLevel.Warn && e.Message.Contains( "cancelled a pending texture copy" ) ) warnings++;
		}

		Logging.OnEmitted += Emitted;
		try
		{
			Graphics.CopyTexture( source, disposed );
			Graphics.CopyTexture( source, updated );
			Assert.IsTrue( started.Wait( 2000 ) );
			disposed.Dispose();
			updated.Update( new byte[] { 77, 66, 55, 255 }, 0, 0, 1, 1 );
			backend.NextFrame();
			Assert.AreEqual( 0, backend.PendingCopies );
			Assert.AreEqual( 1, warnings );
		}
		finally
		{
			Logging.OnEmitted -= Emitted;
			resume.Set();
		}
		backend.NextFrame();
		Assert.AreEqual( 77, updated.GetPixel( 0, 0 ).r );
		Assert.AreEqual( 17, updated.GetPixel( 1, 1 ).r );
	} );

	[TestMethod]
	public void OutsideBlockCopyReadsOneMissingLevel() => WithDevice( backend =>
	{
		using var texture = Levels();
		using var destination = Texture.Create( 512, 256 ).WithData( new byte[512 * 256 * 4] ).Finish();
		var budget = backend.Services.Uploads;
		var before = budget.Uploaded( UploadUse.Textures );
		Graphics.CopyTexture( texture, destination );
		Frames( backend, () => backend.PendingCopies == 0 );
		Assert.AreEqual( before + 512 * 256 * 4, budget.Uploaded( UploadUse.Textures ) );
		Assert.AreEqual( 10, destination.GetPixel( 511, 255 ).r );
	} );

	[TestMethod]
	public void MarkUsedWithoutSizeKeepsOnlyTheTail() => WithDevice( backend =>
	{
		using var texture = Levels();
		texture.MarkUsed();
		using var view = (BackendTexture)backend.BorealisViewOf( texture );
		backend.NextFrame();
		Assert.AreEqual( view.Stream.TailTop, view.Stream.Asked );
		Assert.AreEqual( view.Stream.TailTop, view.Stream.ResidentTop );

		texture.MarkUsed( 256 );
		backend.NextFrame();
		Assert.AreEqual( 1, view.Stream.Asked );
	} );

	[TestMethod]
	public void MarkUsedBeforeFirstViewRequestsPromotion() => WithDevice( backend =>
	{
		using var texture = Levels();
		texture.MarkUsed( texture.Width );
		using var view = (BackendTexture)backend.BorealisViewOf( texture );
		texture.MarkUsed();
		backend.NextFrame();
		Assert.AreEqual( 0, view.Stream.Asked );
		Frames( backend, () => view.Stream.ResidentTop == 0 );
	} );

	[TestMethod]
	public void ReadFailureAtOddEdgesUsesLastResidentTexel() => WithDevice( backend =>
	{
		using var texture = Levels( 513, 257, level =>
		{
			if ( level == 0 ) throw new IOException();
		} );
		Assert.AreEqual( 12, texture.GetPixel( 512, 256 ).r );
	} );

	[TestMethod]
	public void FullOverwriteNeedsNoSource() => WithDevice( backend =>
	{
		using var texture = Levels( onRead: level => Assert.AreEqual( 2, level ) );
		var pixels = new byte[512 * 256 * 4];
		pixels.AsSpan().Fill( 82 );
		texture.Update( pixels );
		Assert.IsNull( TextureStreamSource.SourceOf( texture ) );
		Assert.AreEqual( 82, texture.GetPixel( 511, 255 ).r );
		Assert.AreEqual( 82, texture.GetPixel( 0, 0, 7 ).r );
	} );

	[TestMethod]
	public void CompressedOverwriteKeepsThePreparedTail() => WithDevice( backend =>
	{
		using var texture = Texture.Create( 512, 512, ImageFormat.DXT1 ).WithMipSource( 3, request =>
		{
			Assert.AreEqual( 1, request[0].Level, "The overwritten level should never be requested" );
			foreach ( var mip in request.Mips )
			{
				mip.Data.Clear();
				for ( int i = 0; i < mip.Data.Length; i += 8 ) mip.Data[i + 1] = 0xf8;
			}
		} ).Finish();
		texture.Update( new byte[131072] );
		Assert.AreEqual( 0, texture.GetPixel( 0, 0 ).r );
		Assert.AreEqual( 255, texture.GetPixel( 0, 0, 1 ).r );
		Assert.AreEqual( 255, texture.GetPixel( 0, 0, 2 ).r );
	} );

	[TestMethod]
	public void DisposedReaderIsClosedAcrossCopies() => WithDevice( backend =>
	{
		int calls = 0;
		using var texture = Levels( onRead: level =>
		{
			calls++;
			if ( level == 0 ) throw new ObjectDisposedException( "archive" );
		} );
		using var copy = Texture.Create( 1, 1 ).Finish();
		copy.CopyFrom( texture );
		Assert.AreEqual( 12, texture.GetPixel( 0, 0 ).r );
		Assert.AreEqual( 12, texture.GetPixel( 0, 0 ).r );
		Assert.AreEqual( 12, copy.GetPixel( 0, 0 ).r );
		Assert.AreEqual( 2, calls );
	} );

	sealed class MountedSource : ResourceLoader<TestGameMount>
	{
		internal int Reads;

		protected override object Load() => Texture.Create( 512, 512 ).WithMipSource( 10, request =>
		{
			Interlocked.Increment( ref Reads );
			foreach ( var mip in request.Mips ) mip.Data.Fill( 59 );
		} ).Finish();
	}

	[TestMethod]
	public void UnmountStopsReadsThroughCopies() => WithDevice( backend =>
	{
		var loader = new MountedSource();
		using var host = new MountHost( new Configuration() );
		TestGameMount.OnMount = ( _, context ) => context.Add( ResourceType.Texture, "source", loader );
		try
		{
			host.Initialize( typeof( TestGameMount ), null );
			host.Mount( "testgame" ).GetAwaiter().GetResult();
			host.GetSource( "testgame" ).EnsureResources();
			using var texture = (Texture)loader.GetOrCreate().GetAwaiter().GetResult();
			using var copy = Texture.Create( 1, 1 ).Finish();
			copy.CopyFrom( texture );
			host.Unmount( "testgame" );
			using var view = (BackendTexture)backend.BorealisViewOf( copy );
			Assert.AreEqual( 59, copy.GetPixel( 0, 0, view.Stream.TailTop ).r );
			int version = copy.DirtyVersion;
			var source = TextureStreamSource.SourceOf( copy );
			var failure = Assert.ThrowsException<InvalidOperationException>( () => copy.Update( new byte[4], 0, 0, 1, 1 ) );
			Assert.IsInstanceOfType<ObjectDisposedException>( failure.InnerException );
			Assert.AreEqual( version, copy.DirtyVersion );
			Assert.AreSame( source, TextureStreamSource.SourceOf( copy ) );
			Assert.AreEqual( 59, copy.GetPixel( 0, 0, view.Stream.TailTop ).r );
			backend.Services.AskTexture( view, 512 );
			Frames( backend, () => backend.Services.Streamer.ReadFailures > 0 );
			Assert.AreEqual( 1, loader.Reads );
		}
		finally
		{
			TestGameMount.OnMount = null;
		}
	} );

	[TestMethod]
	public void GeneratedTailAndPromotion() => WithDevice( backend =>
	{
		int calls = 0;
		using var texture = Texture.Create( 256, 512 ).WithPixelSource( data =>
		{
			calls++;
			for ( int row = 0; row < 512; ++row ) data.Slice( row * 1024, 1024 ).Fill( (byte)(row % 2 * 100) );
		} ).WithMips().Finish();
		using var view = (BackendTexture)backend.BorealisViewOf( texture );
		Assert.AreEqual( 50, texture.GetPixel( 0, 0, 9 ).r );
		backend.Services.AskTexture( view, 512 );
		Frames( backend, () => view.Stream.ResidentTop == 0 && !backend.Device.IsReplacing( view.Handle ) );
		Assert.AreEqual( 1, calls, "Promotion should reuse the decode that made the tail" );
		Assert.AreEqual( 100, texture.GetPixel( 0, 1 ).r );
		Assert.AreEqual( 50, texture.GetPixel( 0, 1, 1 ).r );
	} );

	[TestMethod]
	public void LargeGeneratedTailUsesBaseAsScratch() => WithDevice( backend =>
	{
		// The decoded chain is larger than the opportunistic cache limit.
		using var texture = Texture.Create( 2048, 512 ).WithPixelSource( pixels =>
		{
			pixels[..(pixels.Length / 2)].Fill( 20 );
			pixels[(pixels.Length / 2)..].Fill( 80 );
		} ).WithMips().Finish();
		using var view = (BackendTexture)backend.BorealisViewOf( texture );
		Assert.AreEqual( 4, view.Stream.TailTop );
		Assert.AreEqual( 20, texture.GetPixel( 0, 0, 4 ).r );
		Assert.AreEqual( 80, texture.GetPixel( 127, 31, 4 ).r );
		Assert.AreEqual( 50, texture.GetPixel( 0, 0, 11 ).r );
		Assert.AreEqual( 80, texture.GetPixel( 511, 127, 2 ).r );
	} );

	[TestMethod]
	public void UnsupportedCompressionFailsWithoutReading() => WithDevice( backend =>
	{
		backend.SampledFormats = _ => false;
		Assert.ThrowsException<NotSupportedException>( () => Texture.Create( 512, 512, ImageFormat.DXT1 )
			.WithMipSource( 10, _ => Assert.Fail( "The device cannot sample this format" ) ).Finish() );
	} );

	[TestMethod]
	public void DisabledStreamingUsesOneCompleteRead() => WithDevice( backend =>
	{
		backend.Services.StreamTextures = false;
		int calls = 0;
		using var texture = Texture.Create( 256, 512 ).WithPixelSource( pixels => { calls++; pixels.Fill( 91 ); } ).WithMips().Finish();
		Assert.IsNull( TextureStreamSource.SourceOf( texture ) );
		Assert.AreEqual( 91, texture.GetPixel( 0, 0, 9 ).r );
		Assert.AreEqual( 1, calls );
	} );

	sealed class CountingStream( byte[] data, Action<int> count ) : MemoryStream( data, writable: false )
	{
		public override int Read( Span<byte> buffer )
		{
			int read = base.Read( buffer );
			count( read );
			return read;
		}
	}

	sealed class ForwardStream( byte[] data ) : MemoryStream( data, writable: false )
	{
		public override bool CanSeek => false;
		public override long Position { get => base.Position; set => throw new NotSupportedException(); }
	}

	[TestMethod]
	public void RgbSourceExpandsRequestedLevelsBeforeGeneratingMips() => WithDevice( backend =>
	{
		using var texture = Texture.Create( 512, 256, ImageFormat.RGB888 ).WithMipSource( 3, request =>
		{
			foreach ( var mip in request.Mips )
			{
				Assert.AreEqual( mip.Width * 3, mip.RowPitch );
				Assert.AreEqual( mip.RowPitch * mip.Height, mip.Data.Length );
				for ( int i = 0; i < mip.Data.Length; i += 3 )
				{
					mip.Data[i] = (byte)(11 + mip.Level);
					mip.Data[i + 1] = 22;
					mip.Data[i + 2] = 33;
				}
			}
		} ).WithMips().Finish();

		Assert.AreEqual( ImageFormat.RGBA8888, texture.ImageFormat );
		using var view = (BackendTexture)backend.BorealisViewOf( texture );
		Assert.AreEqual( 2, view.Stream.ResidentTop );
		Assert.AreEqual( new Color32( 13, 22, 33, 255 ), texture.GetPixel( 0, 0, 9 ) );
		texture.MarkUsed( 512 );
		Frames( backend, () => view.Stream.ResidentTop == 0 && !backend.Device.IsReplacing( view.Handle ) );
		Assert.AreEqual( new Color32( 11, 22, 33, 255 ), texture.GetPixel( 511, 255 ) );
		Assert.AreEqual( new Color32( 12, 22, 33, 255 ), texture.GetPixel( 0, 0, 1 ) );
	} );

	[TestMethod]
	public void DdsExpandsPaddedBgrRowsAndMips() => WithDevice( backend =>
	{
		var bytes = new byte[128 + 8 + 4];
		void Field( int offset, int value ) => BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( offset ), value );
		Field( 0, 0x20534444 );
		Field( 4, 124 );
		Field( 8, 0x2100f );
		Field( 12, 1 );
		Field( 16, 2 );
		Field( 20, 8 );
		Field( 28, 2 );
		Field( 76, 32 );
		Field( 80, 0x40 );
		Field( 88, 24 );
		Field( 92, 0xff0000 );
		Field( 96, 0xff00 );
		Field( 100, 0xff );
		new byte[] { 1, 2, 3, 4, 5, 6, 99, 99, 7, 8, 9, 99 }.CopyTo( bytes, 128 );
		foreach ( bool streaming in new[] { true, false } )
		{
			backend.Services.StreamTextures = streaming;
			using var texture = TextureLoader.FromDds( () => new MemoryStream( bytes ) );
			Assert.AreEqual( new Color32( 3, 2, 1, 255 ), texture.GetPixel( 0, 0 ) );
			Assert.AreEqual( new Color32( 6, 5, 4, 255 ), texture.GetPixel( 1, 0 ) );
			Assert.AreEqual( new Color32( 9, 8, 7, 255 ), texture.GetPixel( 0, 0, 1 ) );
		}
	} );

	[TestMethod]
	public void DdsDx10FloatFormatsMatchForEagerAndReopenableSources()
	{
		var bytes = new byte[148 + 4];
		void Field( int offset, int value ) => BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( offset ), value );
		Field( 0, 0x20534444 );
		Field( 4, 124 );
		Field( 8, 0x1007 );
		Field( 12, 1 );
		Field( 16, 1 );
		Field( 76, 32 );
		Field( 80, 4 );
		"DX10"u8.CopyTo( bytes.AsSpan( 84 ) );
		Field( 132, 3 );
		Field( 140, 1 );
		foreach ( var (dxgi, expected) in new[] { (34, ImageFormat.RG1616F), (41, ImageFormat.R32F), (54, ImageFormat.R16F) } )
		{
			Field( 128, dxgi );
			using var eager = TextureLoader.FromDds( bytes );
			using var source = TextureLoader.FromDds( () => new MemoryStream( bytes ) );
			Assert.AreEqual( expected, eager.ImageFormat );
			Assert.AreEqual( expected, source.ImageFormat );
		}
	}

	[TestMethod]
	public void DdsPaddedRowsAndLevels()
	{
		var bytes = new byte[128 + 12];
		void Field( int offset, int value ) => BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( offset ), value );
		Field( 0, 0x20534444 );
		Field( 4, 124 );
		Field( 8, 0x2100f );
		Field( 12, 2 );
		Field( 16, 3 );
		Field( 20, 4 );
		Field( 28, 2 );
		Field( 76, 32 );
		Field( 80, 0x20000 );
		Field( 88, 8 );
		Field( 92, 255 );
		Field( 108, 0x1000 );
		new byte[] { 1, 2, 3, 99, 4, 5, 6, 99, 7, 99, 99, 99 }.CopyTo( bytes, 128 );
		var expected = new byte[] { 7, 1, 2, 3, 4, 5, 6 };
		using var eager = TextureLoader.FromDds( bytes );
		using var seekable = TextureLoader.FromDds( () => new MemoryStream( bytes ) );
		using var forward = TextureLoader.FromDds( () => new ForwardStream( bytes ) );
		foreach ( var texture in new[] { eager, seekable, forward } )
			CollectionAssert.AreEqual( expected, texture.InitialPixels );

		Field( 20, 2 );
		Assert.ThrowsException<InvalidDataException>( () => TextureLoader.FromDds( bytes ) );
	}

	[TestMethod]
	public void DdsSeeksPastUnrequestedLevels() => WithDevice( backend =>
	{
		var bytes = new byte[128 + 131072 + 32768 + 8192];
		void Field( int offset, uint value ) => BinaryPrimitives.WriteUInt32LittleEndian( bytes.AsSpan( offset ), value );
		Field( 0, 0x20534444 );
		Field( 4, 124 );
		Field( 8, 0x20000 );
		Field( 12, 512 );
		Field( 16, 512 );
		Field( 28, 3 );
		Field( 76, 32 );
		Field( 80, 4 );
		Field( 84, 0x31545844 );
		// Solid red BC1 blocks in level 0.
		for ( int i = 128; i < 128 + 131072; i += 8 ) bytes[i + 1] = 0xf8;
		int read = 0;
		using var texture = TextureLoader.FromDds( () => new CountingStream( bytes, n => read += n ) );
		Assert.AreEqual( 128 + 32768 + 8192, read );
		Assert.AreEqual( new Color32( 255, 0, 0 ), texture.GetPixel( 0, 0 ) );
		Assert.AreEqual( bytes.Length, read );
		using var view = (BackendTexture)backend.BorealisViewOf( texture );
		backend.Services.AskTexture( view, 512 );
		Frames( backend, () => view.Stream.ResidentTop == 0 && !backend.Device.IsReplacing( view.Handle ) );
		Assert.AreEqual( bytes.Length + 131072, read );
		using var forward = TextureLoader.FromDds( () => new ForwardStream( bytes ) );
		Assert.AreEqual( new Color32( 255, 0, 0 ), forward.GetPixel( 0, 0 ) );
		Assert.ThrowsException<EndOfStreamException>( () => TextureLoader.FromDds( () => new MemoryStream( bytes, 0, bytes.Length - 1 ) ) );
		using var eager = TextureLoader.FromDds( bytes );
		Assert.AreEqual( eager.GetPixel( 0, 0 ), texture.GetPixel( 0, 0 ) );
	} );
}
