using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.Runtime.CompilerServices;
using System.Threading;

namespace BorealisVulkanTests;

/// <summary>
/// A view's GPU-driven visibility resources (ids target, mask, stamps, compacted triangles) go once the view has: a game
/// that loads and closes maps makes new views each time, and kept their resources for good (~650 MiB a Construct round).
/// </summary>
[TestClass]
[DoNotParallelize]
public class ViewLifetimeTests : GpuTest
{
	[MethodImpl( MethodImplOptions.NoInlining )]
	static void UseAndDropView( BackendDevice backend )
	{
		var view = new object();
		var state = backend.VisibilityFor( view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) );
		backend.IdsTargetsFor( state );
		backend.PrepareIdsTargets( state );
		Assert.IsTrue( state.Mask.IsValid && state.Ids.IsValid );
	}

	[TestMethod]
	public void GoneViewsFreeTheirVisibility()
	{
		using var backend = new BackendDevice( Device );
		backend.BeginFrame();
		var (buffers, textures) = (Device.Buffers.Count, Device.Textures.Count);

		UseAndDropView( backend );
		Assert.IsTrue( Device.Buffers.Count > buffers, "the view made buffers" );

		GC.Collect();
		GC.WaitForPendingFinalizers();
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) backend.BeginFrame();

		Assert.AreEqual( 1, backend.VisibilityViewsFreed );
		Assert.AreEqual( buffers, Device.Buffers.Count, "buffers back to before" );
		Assert.AreEqual( textures, Device.Textures.Count, "textures back to before" );
	}

	/// <summary>
	/// A released view frees its set at once, without waiting for the GC: a grid of scene panels makes and drops a view per
	/// cell as it scrolls, tens of MB each.
	/// </summary>
	[TestMethod]
	public void ReleasedViewsFreeTheirVisibility()
	{
		using var backend = new BackendDevice( Device );
		backend.BeginFrame();
		var (buffers, textures) = (Device.Buffers.Count, Device.Textures.Count);

		var view = new object();
		MakeView( backend, view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) );
		Assert.IsTrue( Device.Buffers.Count > buffers, "the view made buffers" );

		backend.ReleaseView( view );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) backend.BeginFrame();

		Assert.AreEqual( 1, backend.VisibilityViewsFreed );
		Assert.AreEqual( buffers, Device.Buffers.Count, "buffers back to before" );
		Assert.AreEqual( textures, Device.Textures.Count, "textures back to before" );
		Assert.IsNull( backend.VisibilityFor( view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) ), "a released view isn't made again" );
		GC.KeepAlive( view );
	}

	/// <summary>A view released while a worker makes its set: the worker destroys what it made rather than keep it.</summary>
	[TestMethod]
	public void ViewReleasedWhileMadeAheadKeepsNothing()
	{
		using var backend = new BackendDevice( Device ) { AsyncModels = true };
		backend.BeginFrame();
		var (buffers, textures) = (Device.Buffers.Count, Device.Textures.Count);

		using var making = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();
		backend.MakingVisibilityForTests = _ =>
		{
			making.Set();
			release.Wait();
		};

		var view = new object();
		var depth = TextureInfo.RenderTarget( 64, 32, Format.D32Float );
		Assert.IsNull( backend.VisibilityFor( view, depth ), "made on a worker" );
		Assert.IsTrue( making.Wait( 10_000 ), "the worker started" );

		backend.ReleaseView( view );
		release.Set();
		for ( int i = 0; i < 5000 && backend.WorkItems.Running > 0; i++ ) Thread.Sleep( 1 );
		backend.MakingVisibilityForTests = null;
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) backend.BeginFrame();

		Assert.AreEqual( 0, backend.WorkItems.Running, "the worker finished" );
		Assert.AreEqual( buffers, Device.Buffers.Count, "buffers back to before" );
		Assert.AreEqual( textures, Device.Textures.Count, "textures back to before" );
		Assert.IsNull( backend.VisibilityFor( view, depth ), "a released view isn't made again" );
		GC.KeepAlive( view );
	}

	/// <summary>
	/// A view's visibility set, prepass buffers and ids targets made with each of their allocations failing in turn, on the
	/// frame's thread or a worker: what was made before the failure goes, so once the view is made again and dropped the
	/// device holds what it did before.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void FailedVisibilityAllocationsLeaveNothing( bool ahead )
	{
		using var backend = new BackendDevice( Device );
		backend.BeginFrame();
		var (buffers, textures) = (Device.Buffers.Count, Device.Textures.Count);
		for ( int fail = 0; ; fail++ )
		{
			var failed = MakeViewFailing( backend, fail, ahead );
			GC.Collect();
			GC.WaitForPendingFinalizers();
			for ( int i = 0; i <= Device.FramesInFlight; i++ ) backend.BeginFrame();

			Assert.AreEqual( buffers, Device.Buffers.Count, $"buffers back to before, allocation {fail} failing" );
			Assert.AreEqual( textures, Device.Textures.Count, $"textures back to before, allocation {fail} failing" );
			if ( !failed ) break;
			Assert.IsTrue( fail < 32 );
		}
	}

	// A view made with its allocation numbered fail failing, then made again in full and dropped: whether one failed
	[MethodImpl( MethodImplOptions.NoInlining )]
	static bool MakeViewFailing( BackendDevice backend, int fail, bool ahead )
	{
		var view = new object();
		var depth = TextureInfo.RenderTarget( 64, 32, Format.D32Float );
		var made = 0;
		backend.MakingVisibilityForTests = name =>
		{
			if ( Interlocked.Increment( ref made ) - 1 == fail ) throw new GpuException( $"{name}: out of memory (simulated)" );
		};

		backend.AsyncModels = ahead;
		try
		{
			MakeView( backend, view, depth );
		}
		catch ( GpuException )
		{
			// Made again below
		}
		finally
		{
			backend.MakingVisibilityForTests = null;
			backend.AsyncModels = false;
		}

		var state = MakeView( backend, view, depth );
		Assert.IsTrue( state.Ready && state.Mask.IsValid && state.PrepassCompacted.IsValid && state.IdsReady, $"made in full after allocation {fail} failed" );
		return Volatile.Read( ref made ) > fail;
	}

	// Its visibility set, prepass buffers and ids targets, waiting for workers that make them
	static BackendDevice.VisibilityView MakeView( BackendDevice backend, object view, TextureInfo depth )
	{
		BackendDevice.VisibilityView state = null;
		for ( int i = 0; i < 1000 && state is null; i++ )
		{
			state = backend.VisibilityFor( view, depth );
			if ( state is null ) Thread.Sleep( 2 );
		}

		Assert.IsNotNull( state, "the view's set was made" );
		backend.PrepassCompactedFor( state );
		for ( int i = 0; i < 1000 && !state.IdsReady; i++ )
		{
			backend.IdsTargetsFor( state );
			backend.PrepareIdsTargets( state );
			if ( !state.IdsReady ) Thread.Sleep( 2 );
		}

		return state;
	}

	/// <summary>
	/// A small view's set is sized to it (a triangle per sample in the compacted buffers), and a view unused for a while has
	/// its set freed, to be made again if it draws again.
	/// </summary>
	[TestMethod]
	public void SmallAndIdleViewsHoldLittle()
	{
		using var backend = new BackendDevice( Device );
		backend.BeginFrame();
		var view = new object();
		var state = backend.VisibilityFor( view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) );
		Assert.AreEqual( 1 << 16, state.CompactedCapacity, "a 64x32 view's compacted buffers hold the minimum" );
		Assert.AreEqual( 1L << 16, Device.SizeOf( state.Compacted ) / 4 );
		Assert.AreEqual( 1, backend.VisibilityMemory().Count, "the view is reported while it holds its set" );
		backend.PrepassCompactedFor( state );
		Assert.AreEqual( 1 << 12, state.JobCapacity, "a 64x32 view's meshlet copy jobs hold the fewest" );
		Assert.AreEqual( 16 + (1L << 12) * 16, Device.SizeOf( state.MeshletJobs ), "not the main view's 4 MiB" );
		Assert.AreEqual( BackendDevice.MeshletJobCapacity, BackendDevice.MeshletJobsFor( 1280, 720, 4 ), "a 1280x720 4x MSAA view's hold the most" );
		var buffers = Device.Buffers.Count;

		for ( int i = 0; i <= BackendDevice.IdleVisibilityFrames + 60; i++ ) backend.BeginFrame();
		Assert.AreEqual( 1, backend.VisibilityViewsIdled );
		Assert.IsFalse( state.Ready );
		Assert.IsTrue( Device.Buffers.Count < buffers, "its buffers were freed" );
		Assert.AreEqual( 0, backend.VisibilityMemory().Count, "a view whose set was let go isn't reported" );

		var again = backend.VisibilityFor( view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) );
		Assert.AreSame( state, again );
		Assert.IsTrue( again.Ready && again.Mask.IsValid, "made again when the view draws again" );
		Assert.AreEqual( 1, backend.VisibilityMemory().Count, "reported again once it holds its set again" );
		GC.KeepAlive( view );
	}

	/// <summary>
	/// A view's meshlet copy jobs follow its size: one first drawn small that grows to 1280x720 at 4x gets the most jobs
	/// (it kept its first 4,096 and drew the rest whole), and one that shrinks back lets them go again.
	/// </summary>
	[TestMethod]
	public void MeshletJobsFollowTheViewsSize()
	{
		using var backend = new BackendDevice( Device );
		backend.BeginFrame();
		var view = new object();
		var state = backend.VisibilityFor( view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) );
		backend.PrepassCompactedFor( state );
		Assert.AreEqual( 1 << 12, state.JobCapacity );

		Assert.AreSame( state, backend.VisibilityFor( view, TextureInfo.RenderTarget( 1280, 720, Format.D32Float, 4 ) ) );
		Assert.AreEqual( BackendDevice.MeshletJobCapacity, state.JobCapacity, "grown with the view" );
		Assert.AreEqual( 16 + (long)BackendDevice.MeshletJobCapacity * 16, Device.SizeOf( state.MeshletJobs ) );

		Assert.AreSame( state, backend.VisibilityFor( view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) ) );
		Assert.AreEqual( 1 << 12, state.JobCapacity, "shrunk with the view" );
		Assert.AreEqual( 16 + (1L << 12) * 16, Device.SizeOf( state.MeshletJobs ) );
		GC.KeepAlive( view );
	}

	/// <summary>
	/// borealislab's visibility memory report lists every view holding buffers, largest first, each with its bytes and its
	/// stamps', jobs' and compacted indices' (it kept only the first eight it met, so a ninth, largest view went missing).
	/// </summary>
	[TestMethod]
	public void VisibilityMemoryListsEveryViewLargestFirst()
	{
		using var backend = new BackendDevice( Device );
		backend.BeginFrame();
		var views = new object[9];
		for ( int i = 0; i < views.Length; i++ )
		{
			// Larger each time (more samples, more compacted indices), so the last made is the largest
			views[i] = new object();
			Assert.IsTrue( backend.VisibilityFor( views[i], TextureInfo.RenderTarget( 128, 200 + 40 * i, Format.D32Float ) ).Ready );
		}

		var rows = backend.VisibilityMemory();
		Assert.AreEqual( views.Length, rows.Count, "every view is listed" );
		Assert.AreEqual( 200 + 40 * (views.Length - 1), rows[0].Height, "the largest view, made last, comes first" );
		for ( int i = 1; i < rows.Count; i++ ) Assert.IsTrue( rows[i - 1].Bytes > rows[i].Bytes, "largest first" );
		Assert.AreEqual( views.Length, rows.Select( r => r.Order ).Distinct().Count(), "each view labelled apart" );
		foreach ( var row in rows )
		{
			Assert.IsTrue( row.Compacted > 0 && row.Compacted + row.Stamps + row.Jobs <= row.Bytes, "its parts are within its total" );
		}

		GC.KeepAlive( views );
	}

	/// <summary>
	/// Only a depth prepass's calls make a view's set: a view whose frames have none (the 3D skybox's at Low) never clears it,
	/// so a set its other calls made was let go as idle and made again every few dozen frames, holding ~40 MiB as it came and
	/// went. Its other calls draw plainly; once a prepass has made the set, they use it.
	/// </summary>
	[TestMethod]
	public void OnlyPrepassesMakeAViewsVisibility()
	{
		using var backend = new BackendDevice( Device );
		backend.BeginFrame();
		var view = new object();
		var depth = TextureInfo.RenderTarget( 64, 32, Format.D32Float );
		var buffers = Device.Buffers.Count;

		Assert.IsNull( backend.VisibilityFor( view, depth, make: false ), "a call that isn't a prepass makes none" );
		Assert.AreEqual( buffers, Device.Buffers.Count, "and no buffers" );

		var made = backend.VisibilityFor( view, depth );
		Assert.IsNotNull( made, "a prepass makes it" );
		Assert.AreSame( made, backend.VisibilityFor( view, depth, make: false ), "the other calls find it" );
		GC.KeepAlive( view );
	}

	/// <summary>
	/// A view its frames still clear (the depth prepass does each frame) but no GPU-driven call asks for (its map was unloaded
	/// under the camera) goes idle as one that stopped drawing does: Construct's main view kept ~130 MiB of prepass and
	/// compaction buffers at the menu.
	/// </summary>
	[TestMethod]
	public void AViewClearedButNotDrawnIsIdle()
	{
		using var backend = new BackendDevice( Device );
		backend.BeginFrame();
		var view = new object();
		var state = backend.VisibilityFor( view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) );
		var buffers = Device.Buffers.Count;

		for ( int i = 0; i <= BackendDevice.IdleVisibilityFrames + 60; i++ )
		{
			backend.BeginFrame();
			state.ClearedFrame = backend.GpuDrivenFrame;
		}

		Assert.AreEqual( 1, backend.VisibilityViewsIdled );
		Assert.IsFalse( state.Ready );
		Assert.IsTrue( Device.Buffers.Count < buffers, "its buffers were freed" );
		Assert.IsNull( backend.ExistingVisibility( view ), "its frames stop clearing it" );

		var again = backend.VisibilityFor( view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) );
		Assert.IsTrue( again.Ready && again.Mask.IsValid, "made again when a call draws with it" );
		Device.WaitIdle();
		GC.KeepAlive( view );
	}

	/// <summary>
	/// A view's ids targets are made only once a prepass call asks for them, before the view's next frame (so every call of a
	/// frame decides the same), at the view's size, and freed once no prepass has drawn ids for a while while the rest of its
	/// set stays: a view whose forward pass compacts but whose prepass draws no ids held 5.9 MB of targets at 1280x800.
	/// </summary>
	[TestMethod]
	public void IdsTargetsAreMadeOnlyForPrepassesThatDrawIds()
	{
		using var backend = new BackendDevice( Device );
		backend.BeginFrame();
		var view = new object();
		var textures = Device.Textures.Count;
		var state = backend.VisibilityFor( view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) );
		Assert.AreEqual( textures, Device.Textures.Count, "no targets made with the view" );

		// Nobody asked: none made before the next frame
		backend.PrepareIdsTargets( state );
		Assert.IsFalse( state.Ids.IsValid || state.IdsReady );

		// Asked: not there for this frame's calls, there for the next frame's
		Assert.IsFalse( backend.IdsTargetsFor( state ) );
		Assert.IsFalse( backend.IdsTargetsFor( state ), "the rest of the frame decides the same" );
		backend.BeginFrame();
		backend.PrepareIdsTargets( state );
		Assert.IsTrue( backend.IdsTargetsFor( state ) && state.Ids.IsValid && state.Scratch.IsValid );
		Assert.AreEqual( (64, 32), (Device.InfoOf( state.Ids ).Width, Device.InfoOf( state.Ids ).Height) );
		Assert.AreEqual( textures + 2, Device.Textures.Count );

		// The view kept clearing and its forward pass kept compacting, no prepass drawing ids: the targets go, the rest stays
		for ( int i = 0; i <= BackendDevice.IdleVisibilityFrames + 60; i++ )
		{
			backend.BeginFrame();
			state.ClearedFrame = backend.GpuDrivenFrame;
			backend.VisibilityFor( view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) );
		}

		Assert.AreEqual( 1, backend.VisibilityIdsIdled );
		Assert.AreEqual( 0, backend.VisibilityViewsIdled );
		Assert.IsTrue( state.Ready && state.Mask.IsValid && !state.IdsReady && !state.Ids.IsValid );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) backend.BeginFrame();
		Device.WaitIdle();
		Assert.AreEqual( textures, Device.Textures.Count, "its targets were freed" );
		GC.KeepAlive( view );
	}

	/// <summary>
	/// Visibility buffers made after the frame cleared the view's (its target grew: a child view drawn at another size inside
	/// a cube capture; its prepass's meshlet buffers, made at their first use) are cleared as that clear would have, before
	/// the frame's calls use them: otherwise their cursors hold whatever the memory last held, and compaction writes past
	/// the buffer. Made before the frame's clear, they're left to it.
	/// </summary>
	[TestMethod]
	public void BuffersMadeAfterTheFramesClearAreCleared()
	{
		using var backend = new BackendDevice( Device );
		backend.BeginFrame();
		var view = new object();
		var state = backend.VisibilityFor( view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) );
		Assert.AreEqual( 0, backend.VisibilityClearedMidFrame, "a new view's first frame draws without its set" );

		// Not cleared this frame yet: the frame's clear covers what's made now
		backend.BeginFrame();
		backend.VisibilityFor( view, TextureInfo.RenderTarget( 256, 256, Format.D32Float ) );
		Assert.AreEqual( 0, backend.VisibilityClearedMidFrame, "grown before the frame's clear" );

		// Cleared this frame (BeginGpuDrivenView), then grown and its prepass buffers made
		state.ClearedFrame = backend.GpuDrivenFrame;
		var capacity = state.CompactedCapacity;
		backend.VisibilityFor( view, TextureInfo.RenderTarget( 1024, 512, Format.D32Float ) );
		Assert.IsTrue( state.CompactedCapacity > capacity, "the compacted buffers grew" );
		Assert.AreEqual( 1, backend.VisibilityClearedMidFrame, "the grown buffers' cursors were set" );

		Assert.IsTrue( backend.PrepassCompactedFor( state ).IsValid );
		Assert.AreEqual( 2, backend.VisibilityClearedMidFrame, "the prepass buffers' cursors and stamps were cleared" );
		Assert.IsTrue( state.MeshletStampsCleared );

		// Smaller again: nothing made
		backend.VisibilityFor( view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) );
		Assert.AreEqual( 2, backend.VisibilityClearedMidFrame );
		Device.WaitIdle();
		GC.KeepAlive( view );
	}

	/// <summary>
	/// A view's prepass compacted buffers, forward's compacted buffer and its mask's dirty list start small and double, at a
	/// frame's start, while what its frames asked of them (their cursors, read back once the GPU has finished their frame)
	/// is over three quarters of them, up to their most: Construct's spawn view asks for ~0.5M prepass indices, ~154k
	/// compacted indices and ~10k dirty words, against the 12M, 4M and 3.7M its buffers held from the start (~100 MiB a view).
	/// </summary>
	[TestMethod]
	public void VisibilityBuffersGrowByWhatTheyAskFor()
	{
		using var backend = new BackendDevice( Device );
		for ( int i = 0; i < BackendDevice.DemandFrames + 1; i++ ) backend.BeginFrame();
		var view = new object();
		var state = backend.VisibilityFor( view, TextureInfo.RenderTarget( 1024, 1024, Format.D32Float ) );
		backend.PrepassCompactedFor( state );
		Assert.AreEqual( BackendDevice.InitialPrepassIndices, state.PrepassCapacity );
		Assert.AreEqual( BackendDevice.InitialPrepassIndices * 4L, Device.SizeOf( state.PrepassCompacted ) );
		Assert.AreEqual( BackendDevice.InitialCompactedIndices, state.CompactedCapacity );
		Assert.AreEqual( 3 * (1 << 20) + (int)BackendDevice.VisibilityView.CompactedCursorIndices, state.CompactedMost, "a triangle a sample at most" );
		Assert.AreEqual( BackendDevice.InitialDirtyWords, state.DirtyCapacity );

		// Asked for as the next frame's start reads them: prepass indices (past the cursor's own words) in the 16-bit buffer,
		// forward's compacted indices, dirty words
		void Ask( uint prepass, uint compacted, uint dirty )
		{
			var frame = backend.GpuDrivenFrame + 1 - (BackendDevice.DemandFrames - 1);
			var at = (int)(frame % BackendDevice.DemandFrames);
			var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( Device.Map( state.Demand ) ).Slice( at * 4, 4 );
			var cursor = BackendDevice.VisibilityView.CompactedCursorIndices;
			(words[0], words[1], words[2], words[3]) = (cursor, prepass + cursor, compacted + cursor, dirty);
			state.DemandFrame[at] = frame;
			state.DemandDeviceFrame[at] = 0; // a device frame long finished
			state.DemandKinds[at] = BackendDevice.DemandPrepass | BackendDevice.DemandCompacted | BackendDevice.DemandDirty;
			backend.BeginFrame();
		}

		var old = state.PrepassCompacted;
		Ask( 3 << 20, 1 << 20, 1 << 16 );
		Assert.AreEqual( 4 << 20, state.PrepassCapacity, "doubled until it asks for three quarters" );
		Assert.AreEqual( (4L << 20) * 2, Device.SizeOf( state.PrepassCompacted16 ) );
		Assert.AreNotEqual( old, state.PrepassCompacted );
		Assert.IsFalse( state.PrepassCursorsSet, "the new buffers' cursors are set by the frame's clear before they're read" );
		Assert.AreEqual( 2 << 20, state.CompactedCapacity );
		Assert.AreEqual( 1 << 17, state.DirtyCapacity );
		Assert.IsFalse( state.DirtyKept, "a new dirty list holds none of the mask's words: the next clear is whole" );
		Assert.AreEqual( (1, 1, 1), (backend.PrepassBuffersGrown, backend.CompactedBuffersGrown, backend.DirtyListsGrown) );

		// Asking for less keeps them; asking past the most grows them only to it
		Ask( 1 << 20, 1 << 10, 1 << 10 );
		Assert.AreEqual( (4 << 20, 2 << 20), (state.PrepassCapacity, state.CompactedCapacity) );
		Ask( 64 << 20, 64 << 20, 64 << 20 );
		Assert.AreEqual( BackendDevice.PrepassCompactedIndices, state.PrepassCapacity );
		Assert.AreEqual( state.CompactedMost, state.CompactedCapacity );
		Assert.AreEqual( state.DirtyMost, state.DirtyCapacity );
		Assert.AreEqual( (2, 2, 2), (backend.PrepassBuffersGrown, backend.CompactedBuffersGrown, backend.DirtyListsGrown) );
		Device.WaitIdle();
		GC.KeepAlive( view );
	}

	/// <summary>
	/// A view whose frames ask nothing of its visibility for <see cref="BackendDevice.EmptyVisibilityFrames"/> (no mask words
	/// set, no triangles compacted or kept: a 3D skybox whose prepass draws none of its GPU-driven fragments, ~59 MiB on
	/// rp_downtown at Ultra) lets its resources go and draws plainly; after <see cref="BackendDevice.PlainRetryFrames"/> a
	/// prepass makes them again. One that asks for anything keeps them.
	/// </summary>
	[TestMethod]
	public void ViewsThatAskNothingDrawPlainly()
	{
		using var backend = new BackendDevice( Device ) { PlainRetryFrames = 30 };
		var view = new object();
		var depth = TextureInfo.RenderTarget( 64, 32, Format.D32Float );
		var state = backend.VisibilityFor( view, depth );

		// What the frame that the next frame's start reads asked for: mask words its marks set, with no triangles
		void Frame( uint words )
		{
			Assert.IsNotNull( backend.VisibilityFor( view, depth ) );
			state.ClearedFrame = backend.GpuDrivenFrame;
			var frame = backend.GpuDrivenFrame + 1 - (BackendDevice.DemandFrames - 1);
			var at = (int)(frame % BackendDevice.DemandFrames);
			var slot = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( Device.Map( state.Demand ) ).Slice( at * 4, 4 );
			var cursor = BackendDevice.VisibilityView.CompactedCursorIndices;
			(slot[0], slot[1], slot[2], slot[3]) = (cursor, cursor, cursor, words);
			state.DemandFrame[at] = frame;
			state.DemandDeviceFrame[at] = 0; // a device frame long finished
			state.DemandKinds[at] = BackendDevice.DemandPrepass | BackendDevice.DemandCompacted | BackendDevice.DemandDirty;
			backend.BeginFrame();
		}

		for ( int i = 0; i < BackendDevice.DemandFrames + 1; i++ ) backend.BeginFrame();

		// Marks set words now and then: kept
		for ( int i = 0; i < BackendDevice.EmptyVisibilityFrames + 20; i++ ) Frame( i % 100 == 0 ? 1u : 0u );
		Assert.IsTrue( state.Ready, "a view that asks for something keeps its resources" );
		Assert.AreEqual( 0, backend.VisibilityViewsEmptied );

		// Nothing at all: let go, and no call makes them again for a while
		for ( int i = 0; i < BackendDevice.EmptyVisibilityFrames + 20 && state.Ready; i++ ) Frame( 0 );
		Assert.IsFalse( state.Ready );
		Assert.AreEqual( 1, backend.VisibilityViewsEmptied );
		Assert.IsNull( backend.VisibilityFor( view, depth ), "drawn plainly" );

		for ( int i = 0; i < 30; i++ ) backend.BeginFrame();
		Assert.IsNotNull( backend.VisibilityFor( view, depth ), "made again to look once more" );
		Device.WaitIdle();
		GC.KeepAlive( view );
	}

	/// <summary>
	/// A view's prepass buffers made on one thread while another records with the view: once its meshlet stamps say they're
	/// cleared, every prepass buffer is there. Recording threads read them without the lock, and a call that bound one
	/// before it was made threw "No buffer (a default handle)" in the middle of its list.
	/// </summary>
	[TestMethod]
	public void PrepassBuffersAreThereOnceMarkedCleared()
	{
		using var backend = new BackendDevice( Device );
		for ( int round = 0; round < 8; round++ )
		{
			backend.BeginFrame();
			var view = new object();
			var state = backend.VisibilityFor( view, TextureInfo.RenderTarget( 256, 256, Format.D32Float ) );
			state.ClearedFrame = backend.GpuDrivenFrame;

			var seen = 0;
			var broken = 0;
			var done = false;
			var watcher = new Thread( () =>
			{
				while ( !Volatile.Read( ref done ) )
				{
					if ( !state.MeshletStampsCleared ) continue;
					seen++;
					if ( !state.PrepassCompacted.IsValid || !state.PrepassCompacted16.IsValid || !state.MeshletStamps.IsValid ) broken++;
				}
			} );
			watcher.Start();
			backend.PrepassCompactedFor( state );
			Volatile.Write( ref done, true );
			watcher.Join();

			Assert.IsTrue( state.MeshletStampsCleared );
			Assert.AreEqual( 0, broken, $"round {round}: cleared before its buffers were made ({seen} reads)" );
			GC.KeepAlive( view );
		}

		Device.WaitIdle();
	}
}
