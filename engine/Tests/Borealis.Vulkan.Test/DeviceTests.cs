using Borealis.Gpu;
using Borealis.Vulkan;
using BorealisVulkanSample;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace BorealisVulkanTests;

/// <summary>
/// Rendering, compute, copies, synchronisation and resource lifetime on a real device, offscreen, with the validation
/// layer checking every test.
/// </summary>
[TestClass]
public class DeviceTests : GpuTest
{
	TextureHandle Target( int width, int height ) => Device.CreateTexture( TextureInfo.RenderTarget( width, height, Format.RGBA8Unorm, name: "Target" ) );

	/// <summary>
	/// Binding a slot again with the bindings it last wrote binds that set again; other bindings write another, as does
	/// everything with the reuse off.
	/// </summary>
	/// <summary>
	/// Command lists' descriptor pools are the device's spares, given back reset when their frame retires and made ahead on a
	/// worker when few are left: recording takes one rather than making one (that cost ~70 ms in a map's first seconds).
	/// </summary>
	[TestMethod]
	public void DescriptorPoolsAreSharedAndMadeAhead()
	{
		var taken = new List<ulong>();
		void TakeAndGiveBack( int count )
		{
			for ( int i = 0; i < count; i++ ) taken.Add( Device.TakeDescriptorPool() );
			foreach ( var pool in taken ) Device.ReturnDescriptorPool( pool );
			taken.Clear();
		}

		// Warm: the spares made ahead
		TakeAndGiveBack( 1 );
		var clock = System.Diagnostics.Stopwatch.StartNew();
		while ( Device.DescriptorPoolsMade < 8 && clock.Elapsed.TotalSeconds < 10 ) System.Threading.Thread.Sleep( 5 );
		System.Threading.Thread.Sleep( 50 );

		var madeTaking = Device.DescriptorPoolsMadeTaking;
		for ( int round = 0; round < 10; round++ ) TakeAndGiveBack( 4 );
		Assert.AreEqual( madeTaking, Device.DescriptorPoolsMadeTaking, "taken from the spares, not made where asked" );
	}

	/// <summary>
	/// The device lists its live textures with their descriptions and memory (the editor's GPU resource viewer): a new one
	/// is listed with what it was made with and the memory it holds, and isn't once destroyed.
	/// </summary>
	[TestMethod]
	public void ListsLiveTextures()
	{
		var texture = Device.CreateTexture( TextureInfo.RenderTarget( 64, 32, Format.RGBA8Unorm, name: "Listed texture" ) );
		var listed = Device.ListTextures().Where( x => x.Info.Name == "Listed texture" ).ToList();
		Assert.AreEqual( 1, listed.Count );
		Assert.AreEqual( 64, listed[0].Info.Width );
		Assert.AreEqual( 32, listed[0].Info.Height );
		Assert.IsTrue( listed[0].Bytes >= 64 * 32 * 4, $"holds {listed[0].Bytes} bytes" );

		Device.Destroy( texture );
		Device.WaitIdle();
		Assert.IsFalse( Device.ListTextures().Any( x => x.Info.Name == "Listed texture" ) );
	}

	[TestMethod]
	public void SameBindingsReuseTheirSet()
	{
		var layout = Device.CreateBindingLayout( [new BindingSlot( 0, BindingType.UniformBuffer, ShaderStages.Vertex )] );
		var list = Device.BeginCommandList();
		var first = list.AllocateUpload( 256 );
		var (firstBuffer, firstOffset) = (first.Buffer, first.Offset);
		var second = list.AllocateUpload( 256 );
		var (secondBuffer, secondOffset) = (second.Buffer, second.Offset);

		list.SetBindings( 0, layout, [Binding.Uniform( 0, firstBuffer, firstOffset, 256 )] );
		list.SetBindings( 0, layout, [Binding.Uniform( 0, firstBuffer, firstOffset, 256 )] );
		Assert.AreEqual( 1, list.TransientSetsWritten, "the same bindings" );

		list.SetBindings( 0, layout, [Binding.Uniform( 0, secondBuffer, secondOffset, 256 )] );
		list.SetBindings( 0, layout, [Binding.Uniform( 0, secondBuffer, secondOffset, 256 )] );
		Assert.AreEqual( 2, list.TransientSetsWritten, "other bindings, then those again" );

		Device.ReusesTransientSets = false;
		try
		{
			list.SetBindings( 0, layout, [Binding.Uniform( 0, secondBuffer, secondOffset, 256 )] );
			Assert.AreEqual( 3, list.TransientSetsWritten, "reuse off" );
		}
		finally
		{
			Device.ReusesTransientSets = true;
		}

		Device.Wait( Device.Submit( list ) );
	}

	[TestMethod]
	public void BindingsWrittenEarlierInTheListReuseTheirSet()
	{
		var layout = Device.CreateBindingLayout( [new BindingSlot( 0, BindingType.UniformBuffer, ShaderStages.Vertex )] );
		var list = Device.BeginCommandList();
		var first = list.AllocateUpload( 256 );
		var (firstBuffer, firstOffset) = (first.Buffer, first.Offset);
		var second = list.AllocateUpload( 256 );
		var (secondBuffer, secondOffset) = (second.Buffer, second.Offset);

		list.SetBindings( 0, layout, [Binding.Uniform( 0, firstBuffer, firstOffset, 256 )] );
		list.SetBindings( 0, layout, [Binding.Uniform( 0, secondBuffer, secondOffset, 256 )] );
		list.SetBindings( 0, layout, [Binding.Uniform( 0, firstBuffer, firstOffset, 256 )] );
		list.SetBindings( 1, layout, [Binding.Uniform( 0, secondBuffer, secondOffset, 256 )] );
		Assert.AreEqual( 2, list.TransientSetsWritten, "each set of bindings written once, whichever slot binds it" );

		Device.Wait( Device.Submit( list ) );
		list = Device.BeginCommandList();
		var third = list.AllocateUpload( 256 );
		list.SetBindings( 0, layout, [Binding.Uniform( 0, third.Buffer, third.Offset, 256 )] );
		Assert.AreEqual( 1, list.TransientSetsWritten, "a list begun again keeps none" );
		Device.Wait( Device.Submit( list ) );
	}

	/// <summary>
	/// Two moves of one image with nothing recorded between (a block leaving its target readable, and the next drawing into
	/// it again) are one barrier, from where the first started to where the second ends: barriers in one call aren't ordered
	/// among themselves, so apart they'd race (synchronisation validation's write-after-write). A move of another image
	/// stays its own.
	/// </summary>
	[TestMethod]
	public void MovesOfOneImageInABatchJoin()
	{
		var target = Target( 64, 32 );
		var other = Target( 64, 32 );
		var list = Device.BeginCommandList();
		list.Barrier( TextureBarrier.Transition( target, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
		list.Barrier( TextureBarrier.Transition( other, ImageLayout.Undefined, ImageLayout.ShaderRead, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.FragmentShader, MemoryAccess.ShaderRead ) );
		list.BeginRendering( [ColorTarget.Of( target, new Vector4( 1, 0, 0, 1 ) )] );
		list.EndRendering();

		var before = list.Counts.Barriers;
		list.Barrier( TextureBarrier.Transition( target, ImageLayout.ColorTarget, ImageLayout.ShaderRead, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite, PipelineStage.FragmentShader, MemoryAccess.ShaderRead ) );
		list.Barrier( TextureBarrier.Transition( other, ImageLayout.ShaderRead, ImageLayout.ColorTarget, PipelineStage.FragmentShader, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
		list.Barrier( TextureBarrier.Transition( target, ImageLayout.ShaderRead, ImageLayout.ColorTarget, PipelineStage.FragmentShader, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetRead | MemoryAccess.ColorTargetWrite ) );
		list.BeginRendering( [ColorTarget.Of( target, new Vector4( 0, 1, 0, 1 ) ), ColorTarget.Of( other, new Vector4( 0, 0, 1, 1 ) )] );
		list.EndRendering();
		Assert.AreEqual( before + 1, list.Counts.Barriers, "one call for the batch" );
		Device.Wait( Device.Submit( list ) );

		Assert.AreEqual( ((byte)0, (byte)255, (byte)0, (byte)255), Pixel( ReadBack( target, ImageLayout.ColorTarget ), 64, 10, 10 ) );
		Assert.AreEqual( ((byte)0, (byte)0, (byte)255, (byte)255), Pixel( ReadBack( other, ImageLayout.ColorTarget ), 64, 10, 10 ) );
	}

	/// <summary>
	/// A scope's render area is the smallest of its targets, resolve targets included (a depth or resolve target a size behind
	/// its colour target while a view is resized); scissors and depth clears are cut to it at both ends, so a negative origin
	/// keeps only what's on the target and one wholly outside is empty.
	/// </summary>
	[TestMethod]
	public void TheRenderAreaIsTheSmallestTargetAndScissorsAreCutToIt()
	{
		var color = Target( 64, 48 );
		var depth = Device.CreateTexture( TextureInfo.RenderTarget( 40, 56, Format.D32Float, name: "Smaller depth" ) );
		var list = Device.BeginCommandList();
		list.Barrier( TextureBarrier.Transition( color, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
		list.Barrier( TextureBarrier.Transition( depth, ImageLayout.Undefined, ImageLayout.DepthTarget, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.EarlyFragmentTests | PipelineStage.LateFragmentTests, MemoryAccess.DepthTargetWrite ) );
		list.BeginRendering( [ColorTarget.Of( color, new Vector4( 1, 0, 0, 1 ) )], new DepthTarget { Texture = depth, Load = LoadOp.Clear, Store = StoreOp.Store } );
		Assert.AreEqual( (40, 48), list.RenderSize, "the narrower depth and the shorter colour" );
		Assert.AreEqual( (0, 0, 40u, 48u), list.ScissorForTests );

		list.SetScissor( -10, 5, 20, 100 );
		Assert.AreEqual( (0, 5, 10u, 43u), list.ScissorForTests, "both ends cut: 10 columns left of the negative origin, rows to the area's end" );
		list.SetScissor( 50, 60, 8, 8 );
		Assert.AreEqual( 0u, list.ScissorForTests.Width * list.ScissorForTests.Height, "wholly outside: empty" );
		list.SetScissor( int.MaxValue - 4, 0, int.MaxValue, 8 );
		Assert.AreEqual( 0u, list.ScissorForTests.Width, "no overflow past the area" );

		// A depth clear sized from the colour target, and one off its start
		list.ClearDepthRegion( 0, 0, 64, 48 );
		list.ClearDepthRegion( -8, -8, 16, 16 );
		list.ClearDepthRegion( 45, 0, 8, 8 );
		list.EndRendering();
		Device.Wait( Device.Submit( list ) );

		// Resolve targets count too
		var multisampled = Device.CreateTexture( TextureInfo.RenderTarget( 64, 48, Format.RGBA8Unorm, samples: 4, name: "Multisampled" ) );
		var resolve = Target( 32, 48 );
		list = Device.BeginCommandList();
		list.Barrier( TextureBarrier.Transition( multisampled, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
		list.Barrier( TextureBarrier.Transition( resolve, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
		list.BeginRendering( [ColorTarget.Of( multisampled, new Vector4( 0, 1, 0, 1 ) ) with { ResolveTarget = resolve }] );
		Assert.AreEqual( (32, 48), list.RenderSize, "the narrower resolve target" );
		list.EndRendering();
		Device.Wait( Device.Submit( list ) );

		Device.Destroy( color );
		Device.Destroy( depth );
		Device.Destroy( multisampled );
		Device.Destroy( resolve );
	}

	/// <summary>
	/// A dispatch of a negative count or past the device's group limit throws before it's recorded: Vulkan would read a
	/// negative count as billions of groups and keep the GPU busy until the device is lost.
	/// </summary>
	[TestMethod]
	public void DispatchOutsideTheGroupRangeThrows()
	{
		var list = Device.BeginCommandList();
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => list.Dispatch( -1 ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => list.Dispatch( 1, int.MaxValue ) );
		Device.Wait( Device.Submit( list ) );
	}

	/// <summary>
	/// A cleared target reads back as exactly the clear colour. The green is 128/255, not 0.5: 0.5 lands halfway between
	/// two 8-bit values, which Vulkan leaves to the driver (NVIDIA stores 127, AMD 128).
	/// </summary>
	[TestMethod]
	public void ClearReadsBack()
	{
		var target = Target( 64, 32 );
		var list = Device.BeginCommandList();
		list.Barrier( TextureBarrier.Transition( target, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
		// Choose an exactly representable UNORM value, not a tie between 127 and 128.
		list.BeginRendering( [ColorTarget.Of( target, new Vector4( 1, 128f / 255, 0, 1 ) )] );
		list.EndRendering();
		Device.Wait( Device.Submit( list ) );

		var pixels = ReadBack( target, ImageLayout.ColorTarget );
		Assert.AreEqual( 64 * 32 * 4, pixels.Length );
		Assert.AreEqual( ((byte)255, (byte)128, (byte)0, (byte)255), Pixel( pixels, 64, 0, 0 ) );
		Assert.AreEqual( ((byte)255, (byte)128, (byte)0, (byte)255), Pixel( pixels, 64, 63, 31 ) );
	}

	/// <summary>
	/// A scope one list suspends and the next resumes is one scope: the second's clear doesn't apply. Lists that don't pair
	/// (something recorded before the resume, or a resume with nothing suspended) get a scope of their own begun or ended
	/// between them, and validation, synchronisation included, stays clean.
	/// </summary>
	[TestMethod]
	public void SuspendedScopeResumesInTheNextList()
	{
		var target = Target( 64, 32 );
		var red = new Vector4( 1, 0, 0, 1 );
		var green = new Vector4( 0, 1, 0, 1 );
		var layout = ImageLayout.Undefined;

		(byte, byte, byte, byte) Draw( bool barrierFirst, bool suspend = true )
		{
			var first = Device.BeginCommandList();
			first.Barrier( TextureBarrier.Transition( target, layout, ImageLayout.ColorTarget, PipelineStage.Transfer, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
			first.BeginRendering( [ColorTarget.Of( target, red )], default, suspend ? RenderingFlags.Suspend : RenderingFlags.None );
			first.EndRendering();
			Device.SubmitLater( first );

			var second = Device.BeginCommandList();
			if ( barrierFirst ) second.Barrier( PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite );
			second.BeginRendering( [ColorTarget.Of( target, green )], default, RenderingFlags.Resume );
			second.EndRendering();
			Assert.AreEqual( barrierFirst ? 0 : 1, second.Counts.Resumed );
			Device.Wait( Device.Submit( second ) );

			var pixels = ReadBack( target, ImageLayout.ColorTarget );
			layout = ImageLayout.CopySource;
			return Pixel( pixels, 64, 10, 10 );
		}

		var pairings = Device.ScopePairings;
		Assert.AreEqual( ((byte)255, (byte)0, (byte)0, (byte)255), Draw( barrierFirst: false ), "the resumed scope kept what the suspended one cleared" );
		Assert.AreEqual( pairings, Device.ScopePairings, "they paired without help" );

		Assert.AreEqual( ((byte)0, (byte)255, (byte)0, (byte)255), Draw( barrierFirst: true ), "a barrier before the resume ends the suspended scope, and the next clears" );
		Assert.AreEqual( pairings + 1, Device.ScopePairings, "the suspended scope was ended by a list of its own" );

		Assert.AreEqual( ((byte)255, (byte)0, (byte)0, (byte)255), Draw( barrierFirst: false, suspend: false ), "a resume with nothing suspended loads what's there" );
		Assert.AreEqual( pairings + 2, Device.ScopePairings, "a scope was begun for it to resume" );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void AResumedDepthScopeCanSuspendAgain( bool endLocally )
	{
		var depth = Device.CreateTexture( TextureInfo.RenderTarget( 16, 16, Format.D32FloatS8Uint, name: "Carried depth" ) );
		var resume = Device.BeginCommandList();
		resume.BeginRendering( [], DepthTarget.Of( depth, 0.75f ) with { ClearStencil = 7 }, RenderingFlags.Resume | RenderingFlags.Suspend );
		resume.EndRendering();
		if ( endLocally )
			resume.Barrier( PipelineStage.LateFragmentTests, MemoryAccess.DepthTargetWrite, PipelineStage.Transfer, MemoryAccess.TransferRead );

		var first = Device.BeginCommandList();
		first.Barrier( TextureBarrier.Transition( depth, ImageLayout.Undefined, ImageLayout.DepthTarget, PipelineStage.TopOfPipe, MemoryAccess.None,
			PipelineStage.EarlyFragmentTests | PipelineStage.LateFragmentTests, MemoryAccess.DepthTargetWrite ) );
		first.BeginRendering( [], DepthTarget.Of( depth, 0.25f ) with { ClearStencil = 3 }, RenderingFlags.Suspend );
		first.EndRendering();

		var pairings = Device.ScopePairings;
		Device.SubmitLater( first );
		Device.SubmitLater( resume );
		Device.Flush();
		Assert.AreEqual( pairings + (endLocally ? 0 : 1), Device.ScopePairings, "the lists paired directly, then the chain was ended" );

		// The validation layer (1.4.321) misreads a list that resumes and suspends again in a vkQueueSubmit2: it sets the suspended
		// state from the list's suspend before clearing it for its resume, so the list ending the chain is reported as resuming
		// nothing (VUID-VkSubmitInfo2-commandBuffer-06192). The chain is valid; that one report is all that's allowed
		var errors = TakeValidationErrors();
		Assert.IsTrue( errors.All( e => !endLocally && e == "VUID-VkSubmitInfo2-commandBuffer-06192" ), string.Join( ", ", errors ) );
		var pixels = ReadBack( depth, ImageLayout.DepthTarget );
		Assert.AreEqual( 0.25f, BitConverter.ToSingle( pixels, (8 * 16 + 8) * sizeof( float ) ), "only the first depth clear took effect" );
	}

	[TestMethod]
	public void ScopesWithDifferentStoreOperationsDoNotPair()
	{
		var target = Target( 16, 16 );
		var first = Device.BeginCommandList();
		first.Barrier( TextureBarrier.Transition( target, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.TopOfPipe, MemoryAccess.None,
			PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetRead | MemoryAccess.ColorTargetWrite ) );
		first.BeginRendering( [ColorTarget.Of( target )], default, RenderingFlags.Suspend );
		first.EndRendering();
		Device.SubmitLater( first );

		var resume = Device.BeginCommandList();
		resume.BeginRendering( [ColorTarget.Of( target ) with { Store = StoreOp.DontCare }], default, RenderingFlags.Resume );
		resume.EndRendering();
		var pairings = Device.ScopePairings;
		Device.Wait( Device.Submit( resume ) );
		Assert.AreEqual( pairings + 2, Device.ScopePairings, "each scope needs its own matching helper" );
	}

	/// <summary>
	/// A resource destroyed while a frame records waits for the whole frame: a list recorded before the destroy and submitted
	/// after it still reads it, so it isn't freed once only what was submitted before the destroy has finished.
	/// </summary>
	[TestMethod]
	public void DestroyedResourcesWaitForTheirFrame()
	{
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Destroyed mid-frame" } );
		var list = Device.BeginCommandList();
		list.FillBuffer( buffer, 1 );
		Device.Destroy( buffer );
		var point = Device.Submit( list );
		Device.BeginFrame();
		Device.WaitIdle();
		Assert.IsTrue( Device.LastGarbageTag.Graphics >= point.Value, $"the buffer waits for the list that used it (tagged {Device.LastGarbageTag.Graphics}, the list is {point.Value})" );
	}

	/// <summary>
	/// A list still recording when its frame closes (a capture whose recording started a frame) goes with the next frame,
	/// which it's submitted in: recycled with its own frame's slot, its command buffer and upload data would be reused under
	/// it. Once that slot comes round again it still records, submits and uploads what it was given.
	/// </summary>
	[TestMethod]
	public void ListRecordingAcrossAFrameGoesWithTheNext()
	{
		var readback = Device.CreateBuffer( new BufferInfo { Size = 1024, Memory = MemoryLocation.Readback, Name = "Readback" } );
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 1024, Usage = BufferUsage.Storage, Name = "Written across frames" } );
		var others = Device.CreateBuffer( new BufferInfo { Size = 1024, Usage = BufferUsage.Storage, Name = "Written meanwhile" } );
		var data = Enumerable.Range( 0, 256 ).Select( i => (uint)(i * 7 + 1) ).ToArray();

		Device.BeginFrame();
		var carried = Device.ListsCarried;
		var list = Device.BeginCommandList( name: "Across frames" );
		list.UpdateBuffer<uint>( buffer, data );

		// Round to the slot it began in, with other lists' uploads in between
		for ( int i = 0; i < Device.FramesInFlight; i++ )
		{
			Device.BeginFrame();
			var other = Device.BeginCommandList();
			other.UpdateBuffer<uint>( others, new uint[256] );
			Device.Submit( other );
		}

		Assert.AreEqual( carried + 1, Device.ListsCarried, "carried once, into the frame after its own" );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead } );
		list.CopyBuffer( buffer, 0, readback, 0, 1024 );
		list.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		Device.Wait( Device.Submit( list ) );

		CollectionAssert.AreEqual( data, MemoryMarshal.Cast<byte, uint>( Device.Map( readback ) ).ToArray() );
	}

	/// <summary>
	/// A list submitted frames after the one it began in (a DeferUploads scope spanning frames) whose submission isn't done
	/// when its slot comes round isn't recycled under it: here it's sent with the next submission just as the slot is
	/// recycled, and still writes what it recorded. Recycled, its command buffer was reset and given to another list while
	/// the queue still held it (the game, Mow the Lawn's menu with validation, 2026-11-26).
	/// </summary>
	[TestMethod]
	public void ListSubmittedLateIsntRecycledUnderItsSubmission()
	{
		var readback = Device.CreateBuffer( new BufferInfo { Size = 1024, Memory = MemoryLocation.Readback, Name = "Readback" } );
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 1024, Usage = BufferUsage.Storage, Name = "Written late" } );
		var data = Enumerable.Range( 0, 256 ).Select( i => (uint)(i * 3 + 2) ).ToArray();

		Device.BeginFrame();
		var list = Device.BeginCommandList( name: "Submitted late" );
		list.UpdateBuffer<uint>( buffer, data );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead } );
		list.CopyBuffer( buffer, 0, readback, 0, 1024 );
		list.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );

		// Carried into the next frame's slot; submitted (to go with the next submission) as that slot is recycled
		for ( int i = 0; i < Device.FramesInFlight; i++ ) Device.BeginFrame();
		SyncPoint point = default;
		Device.FrameSwitchedForTests = () => point = Device.SubmitLater( list );
		try
		{
			Device.BeginFrame();
		}
		finally
		{
			Device.FrameSwitchedForTests = null;
		}

		Assert.IsTrue( point.IsValid, "submitted as the slot was recycled" );
		Device.Flush();
		Device.Wait( point );
		CollectionAssert.AreEqual( data, MemoryMarshal.Cast<byte, uint>( Device.Map( readback ) ).ToArray(), "the late list's copy ran" );
	}

	/// <summary>
	/// A list closed (<see cref="CommandList.Close"/>) but not yet submitted when its frame closes, as the parallel renderer's
	/// lists are, is still the caller's: it goes with the next frame like one still recording. Left in its own frame's slot,
	/// it was recycled (and given to another list) when that slot came round, under the caller's later submission.
	/// </summary>
	[TestMethod]
	public void ListClosedAcrossAFrameGoesWithTheNext()
	{
		var readback = Device.CreateBuffer( new BufferInfo { Size = 1024, Memory = MemoryLocation.Readback, Name = "Readback" } );
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 1024, Usage = BufferUsage.Storage, Name = "Written across frames" } );
		var others = Device.CreateBuffer( new BufferInfo { Size = 1024, Usage = BufferUsage.Storage, Name = "Written meanwhile" } );
		var data = Enumerable.Range( 0, 256 ).Select( i => (uint)(i * 5 + 3) ).ToArray();

		Device.BeginFrame();
		var carried = Device.ListsCarried;
		var list = Device.BeginCommandList( name: "Closed across frames" );
		list.UpdateBuffer<uint>( buffer, data );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead } );
		list.CopyBuffer( buffer, 0, readback, 0, 1024 );
		list.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		list.Close();

		// Round to the slot it began in and past it, with other lists (spares, possibly it) in between
		for ( int i = 0; i < Device.FramesInFlight + 1; i++ )
		{
			Device.BeginFrame();
			var other = Device.BeginCommandList();
			Assert.AreNotSame( list, other, "the closed list isn't a spare" );
			other.UpdateBuffer<uint>( others, new uint[256] );
			Device.Submit( other );
		}

		Assert.AreEqual( carried + 1, Device.ListsCarried, "carried once, into the frame after its own" );
		Device.Wait( Device.Submit( list ) );
		CollectionAssert.AreEqual( data, MemoryMarshal.Cast<byte, uint>( Device.Map( readback ) ).ToArray() );
	}

	/// <summary>
	/// What is destroyed while a list records waits for that list; with a different list crossing every frame boundary (a
	/// short-lived list begun just before each frame starts and submitted just after), it's still freed a few frames after
	/// the list that may use it is done. Waiting for no list to cross a boundary, it was held for as long as one did.
	/// </summary>
	[TestMethod]
	public void DestroyedResourcesAreFreedWhileOtherListsCrossFrames()
	{
		var freed = 0;
		var destroyed = 0;
		CommandList crossing = null;
		for ( int i = 0; i < Device.FramesInFlight * 4; i++ )
		{
			var next = Device.BeginCommandList( name: $"Crossing {i}" );
			Device.Defer( () => freed++ );
			destroyed++;

			if ( crossing is not null )
			{
				if ( i % 2 == 0 ) crossing.Discard();
				else Device.Submit( crossing );
			}

			Device.BeginFrame();
			crossing = next;
		}

		Assert.IsTrue( freed >= destroyed - Device.FramesInFlight - 2, $"{freed} of {destroyed} freed while lists kept crossing frames" );
		Device.Submit( crossing );
		Device.WaitIdle();
		for ( int i = 0; i < Device.FramesInFlight + 1; i++ ) Device.BeginFrame();
		Assert.AreEqual( destroyed, freed );
	}

	/// <summary>
	/// A list another thread begins while a frame starts (the game's frame thread starts frames while the main thread
	/// records), after the switch and before the slot's old lists are recycled, belongs to the new frame: it isn't recycled
	/// with the slot's old lists under its recording, and records, submits and uploads what it was given.
	/// </summary>
	[TestMethod]
	public void ListBegunOnAnotherThreadWhileAFrameStartsStays()
	{
		var readback = Device.CreateBuffer( new BufferInfo { Size = 1024, Memory = MemoryLocation.Readback, Name = "Readback" } );
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 1024, Usage = BufferUsage.Storage, Name = "Written by the other thread" } );
		var data = Enumerable.Range( 0, 256 ).Select( i => (uint)(i * 5 + 3) ).ToArray();

		// The slot the next frame takes has lists of its own to recycle
		for ( int i = 0; i < Device.FramesInFlight; i++ )
		{
			Device.BeginFrame();
			Device.Submit( Device.BeginCommandList( name: "Earlier" ) );
		}

		CommandList list = null;
		Device.FrameSwitchedForTests = () => list = System.Threading.Tasks.Task.Run( () => Device.BeginCommandList( name: "Begun meanwhile" ) ).Result;
		try
		{
			Device.BeginFrame();
		}
		finally
		{
			Device.FrameSwitchedForTests = null;
		}

		Assert.IsNotNull( list );
		list.UpdateBuffer<uint>( buffer, data );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead } );
		list.CopyBuffer( buffer, 0, readback, 0, 1024 );
		list.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		Device.Wait( Device.Submit( list ) );

		CollectionAssert.AreEqual( data, MemoryMarshal.Cast<byte, uint>( Device.Map( readback ) ).ToArray() );
		Device.Destroy( buffer );
		Device.Destroy( readback );
	}

	/// <summary>
	/// The validation layer is really checking: a copy into a buffer with no barrier after a fill of it is a write-after-write
	/// hazard, and gets reported. (Every other test passes only if nothing is reported.)
	/// </summary>
	[TestMethod]
	public void ValidationReportsHazards()
	{
		if ( !Device.ValidationEnabled ) Missing.Gpu( "The validation layer isn't installed" );

		var a = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage } );
		var b = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage } );
		var list = Device.BeginCommandList();
		list.FillBuffer( b, 1 );
		list.CopyBuffer( a, 0, b, 0, 256 );
		Device.Wait( Device.Submit( list ) );

		var errors = TakeValidationErrors();
		Assert.IsTrue( errors.Any( e => e.Contains( "SYNC-HAZARD" ) ), $"Reported: {string.Join( ", ", errors )}" );
	}

	/// <summary>
	/// A write to a buffer in one submission after a read of it in an earlier one is a hazard (submission order alone doesn't
	/// order them), reported by synchronization validation; the barrier a list of uploads begins with (the engine's, written
	/// outside a block while the last frame's draws may still read the buffer) orders it after the read.
	/// </summary>
	[TestMethod]
	public void WritesAfterAnEarlierSubmissionsReadWaitForIt()
	{
		if ( !Device.ValidationEnabled ) Missing.Gpu( "The validation layer isn't installed" );

		var buffer = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage | BufferUsage.CopySource | BufferUsage.CopyDestination, Name = "Read, then written" } );
		var copy = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Copy" } );
		var setup = Device.BeginCommandList();
		setup.UpdateBuffer<uint>( buffer, new uint[64] );
		setup.UpdateBuffer<uint>( copy, new uint[64] );
		Device.Wait( Device.Submit( setup ) );
		Assert.AreEqual( 0, TakeValidationErrors().Length );

		string[] ReadThenWrite( bool barrier )
		{
			var reads = Device.BeginCommandList( QueueType.Graphics, "Reads" );
			reads.CopyBuffer( buffer, 0, copy, 0, 256 );
			Device.Submit( reads );
			var writes = Device.BeginCommandList( QueueType.Graphics, "Writes" );
			if ( barrier ) writes.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite );
			writes.UpdateBuffer<uint>( buffer, new uint[64] );
			Device.Wait( Device.Submit( writes ) );
			return TakeValidationErrors();
		}

		var unordered = ReadThenWrite( barrier: false );
		Assert.IsTrue( unordered.Any( e => e.Contains( "SYNC-HAZARD-WRITE-AFTER-READ" ) ), $"Reported: {string.Join( ", ", unordered )}" );
		var ordered = ReadThenWrite( barrier: true );
		Assert.AreEqual( 0, ordered.Length, $"Reported: {string.Join( ", ", ordered )}" );

		Device.Destroy( buffer );
		Device.Destroy( copy );
	}

	/// <summary>
	/// The sample's scene, offscreen: the background is the clear colour, the triangle's corners are its vertex colours
	/// blended toward the middle, and both cubes - one sampling an uploaded checkerboard, one the compute pattern -
	/// cover the middle of their halves, in front of the background.
	/// </summary>
	[TestMethod]
	public void SampleSceneRenders()
	{
		const int width = 640, height = 400;
		var target = Target( width, height );
		using var scene = new SampleScene( Device, Format.RGBA8Unorm );

		var list = Device.BeginCommandList( QueueType.Graphics, "Scene" );
		scene.Render( list, target, ImageLayout.Undefined, ImageLayout.ShaderRead, 0.5f );
		Device.Wait( Device.Submit( list ) );

		var pixels = ReadBack( target, ImageLayout.ShaderRead );
		Save( pixels, width, height, "sample-scene" );

		var clear = ((byte)13, (byte)15, (byte)20, (byte)255);
		Assert.AreEqual( clear, Pixel( pixels, width, 2, 2 ), "the corner is background" );

		// The triangle: centred at (0, 0.55) in clip space, so near the top middle
		var triangle = Pixel( pixels, width, width / 2, (int)(height * (1 - 0.55f) / 2) );
		Assert.AreNotEqual( clear, triangle, "the triangle is drawn" );

		// Each cube covers the middle of its half: lit, and not the background
		var left = Pixel( pixels, width, width / 2 - 125, height / 2 + 10 );
		var right = Pixel( pixels, width, width / 2 + 125, height / 2 + 10 );
		Assert.AreNotEqual( clear, left, "the checkerboard cube is drawn" );
		Assert.AreNotEqual( clear, right, "the pattern cube is drawn" );
	}

	[TestMethod]
	public void DrawAndDispatchSharePartialPushConstantsAcrossBindPoints()
	{
		const int size = 8;
		var target = Target( size, size );
		var info = TextureInfo.Texture2D( size, size, Format.RGBA8Unorm, name: "Compute target" );
		info.Usage |= TextureUsage.Storage;
		var pattern = Device.CreateTexture( info );
		var triangle = Device.CreateGraphicsPipeline( new GraphicsPipelineInfo
		{
			VertexShader = Device.CreateShader( LoadShader( "triangle.vs.spv" ), "triangle vertex" ),
			VertexEntry = "MainVs",
			FragmentShader = Device.CreateShader( LoadShader( "triangle.ps.spv" ), "triangle fragment" ),
			FragmentEntry = "MainPs",
			Topology = PrimitiveTopology.TriangleList,
			Samples = 1,
			ColorFormats = [Format.RGBA8Unorm],
		} );
		var compute = Device.CreateComputePipeline( new ComputePipelineInfo
		{
			Shader = Device.CreateShader( LoadShader( "pattern.cs.spv" ), "pattern" ),
			Entry = "MainCs",
		} );
		if ( Device.Capabilities.PipelineLibraries )
			Assert.AreNotEqual( Device.Get( triangle ).Layout, Device.Get( compute ).Layout, "identical sets still need different layout flags" );

		var list = Device.BeginCommandList();
		list.Barrier( TextureBarrier.Transition( pattern, ImageLayout.Undefined, ImageLayout.General, PipelineStage.TopOfPipe, MemoryAccess.None,
			PipelineStage.ComputeShader, MemoryAccess.ShaderWrite ) );
		list.Barrier( TextureBarrier.Transition( target, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.TopOfPipe, MemoryAccess.None,
			PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
		list.SetPipeline( triangle );
		list.PushConstants( new PatternConstants { Target = (uint)Device.StorageIndex( pattern ), Width = size, Height = size } );
		list.SetPipeline( compute );
		list.Dispatch( 1 );

		// Reuse the same bytes as the triangle's constants: (Target's bits, Time) are effectively (0, 0).
		// Update Width's word into Scale without rebinding the graphics pipeline before drawing.
		list.PushConstants( 1f, 2 * sizeof( uint ) );
		list.BeginRendering( [ColorTarget.Of( target, Vector4.Zero )] );
		list.Draw( 3 );
		list.EndRendering();
		Device.Wait( Device.Submit( list ) );

		var computePixels = ReadBack( pattern, ImageLayout.General );
		Assert.AreEqual( (byte)255, Pixel( computePixels, size, 0, 0 ).A, "compute read the constants pushed against graphics" );
		Assert.AreNotEqual( Pixel( computePixels, size, 0, 0 ), Pixel( computePixels, size, 1, 0 ), "compute wrote the pattern" );
		var graphicsPixels = ReadBack( target, ImageLayout.ColorTarget );
		Assert.AreEqual( (byte)255, Pixel( graphicsPixels, size, size / 2, size / 2 ).A, "graphics read the scale pushed against compute" );
		Assert.AreEqual( (byte)0, Pixel( graphicsPixels, size, 0, 0 ).A, "graphics kept the rest of its push constants" );
	}

	/// <summary>
	/// Compute writes a texture through the bindless storage table, and the texture reads back as written.
	/// </summary>
	[TestMethod]
	public void ComputeWritesThroughBindlessStorage()
	{
		var info = TextureInfo.Texture2D( SampleScene.PatternSize, SampleScene.PatternSize, Format.RGBA8Unorm, name: "Compute target" );
		info.Usage |= TextureUsage.Storage;
		var texture = Device.CreateTexture( info );
		Assert.IsTrue( Device.StorageIndex( texture ) >= 0 );
		Assert.IsTrue( Device.BindlessIndex( texture ) >= 2, "texture index 0 means none to s&box's shaders" );

		var shader = Device.CreateShader( LoadShader( "pattern.cs.spv" ), "pattern" );
		var pipeline = Device.CreateComputePipeline( new ComputePipelineInfo { Shader = shader, Entry = "MainCs" } );

		var list = Device.BeginCommandList( QueueType.Graphics, "Pattern" );
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.General, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite ) );
		list.SetPipeline( pipeline );
		list.PushConstants( new PatternConstants { Target = (uint)Device.StorageIndex( texture ), Width = SampleScene.PatternSize, Height = SampleScene.PatternSize } );
		list.Dispatch( SampleScene.PatternSize / 8, SampleScene.PatternSize / 8 );
		Device.Wait( Device.Submit( list ) );

		var pixels = ReadBack( texture, ImageLayout.General );
		Save( pixels, SampleScene.PatternSize, SampleScene.PatternSize, "compute-pattern" );

		// Opaque everywhere, and not one flat colour
		var distinct = new HashSet<int>();
		for ( int i = 0; i < pixels.Length; i += 4 )
		{
			Assert.AreEqual( 255, pixels[i + 3] );
			distinct.Add( pixels[i] | pixels[i + 1] << 8 | pixels[i + 2] << 16 );
		}

		Assert.IsTrue( distinct.Count > 50, $"{distinct.Count} colours" );
	}

	[StructLayout( LayoutKind.Sequential )]
	struct PatternConstants
	{
		public uint Target;
		public float Time;
		public uint Width, Height;
	}

	static byte[] LoadShader( string name )
	{
		using var stream = typeof( SampleScene ).Assembly.GetManifestResourceStream( name );
		var bytes = new byte[stream.Length];
		stream.ReadExactly( bytes );
		return bytes;
	}

	/// <summary>
	/// Work on the async compute queue fills a buffer; the graphics queue waits for its sync point and copies it back.
	/// </summary>
	[TestMethod]
	public void QueuesSynchroniseThroughTimelines()
	{
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 4096, Usage = BufferUsage.Storage, Name = "Shared" } );
		var readback = Device.CreateBuffer( new BufferInfo { Size = 4096, Memory = MemoryLocation.Readback, Name = "Readback" } );

		var compute = Device.BeginCommandList( QueueType.Compute, "Fill" );
		compute.FillBuffer( buffer, 0xC0FFEE );
		var filled = Device.Submit( compute );

		var graphics = Device.BeginCommandList( QueueType.Graphics, "Copy" );
		graphics.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead } );
		graphics.CopyBuffer( buffer, 0, readback, 0, 4096 );
		graphics.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		var copied = Device.Submit( graphics, [filled] );

		Device.Wait( copied );
		Assert.IsTrue( Device.IsComplete( filled ) );
		Assert.IsTrue( MemoryMarshal.Cast<byte, uint>( Device.Map( readback ) ).ToArray().All( v => v == 0xC0FFEE ) );
	}

	/// <summary>
	/// A compute shader on the async compute queue writes a texture; once the CPU has seen that work complete, a graphics
	/// list still waits for its sync point (the queue's semaphore makes the writes available to the other queue, which the CPU
	/// seeing it done doesn't: the submission names the compute queue's timeline at the producer's value) and reads back what
	/// the same shader writes on the graphics queue.
	/// </summary>
	[TestMethod]
	public void CrossQueueReadAfterTheCpuSawCompletionReadsTheWrites()
	{
		if ( Device.QueueFor( QueueType.Compute ) == Device.QueueFor( QueueType.Graphics ) ) Assert.Inconclusive( "No separate compute queue" );

		const int size = SampleScene.PatternSize;
		var info = TextureInfo.Texture2D( size, size, Format.RGBA8Unorm, name: "Written on compute" );
		info.Usage |= TextureUsage.Storage;
		var written = Device.CreateTexture( info );
		var reference = Device.CreateTexture( info with { Name = "Written on graphics" } );
		var pipeline = Device.CreateComputePipeline( new ComputePipelineInfo { Shader = Device.CreateShader( LoadShader( "pattern.cs.spv" ), "pattern" ), Entry = "MainCs" } );

		SyncPoint Pattern( TextureHandle texture, QueueType queue )
		{
			var list = Device.BeginCommandList( queue, "Pattern" );
			list.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.General, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite ) );
			list.SetPipeline( pipeline );
			list.PushConstants( new PatternConstants { Target = (uint)Device.StorageIndex( texture ), Time = 0.25f, Width = size, Height = size } );
			list.Dispatch( size / 8, size / 8 );
			return Device.Submit( list );
		}

		var produced = Pattern( written, QueueType.Compute );
		Device.Wait( produced );
		Assert.IsTrue( Device.IsComplete( produced ), "the CPU saw the compute work complete" );

		var readback = Device.CreateBuffer( new BufferInfo { Size = size * size * 4, Memory = MemoryLocation.Readback, Name = "Readback" } );
		var read = Device.BeginCommandList( QueueType.Graphics, "Read the compute queue's writes" );
		read.Barrier( TextureBarrier.Transition( written, ImageLayout.General, ImageLayout.CopySource, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
		read.CopyTextureToBuffer( written, 0, 0, readback );
		read.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		var waited = new List<(ulong Semaphore, ulong Value)>();
		Device.QueueWaitForTests = ( semaphore, value ) => waited.Add( (semaphore, value) );
		try
		{
			Device.Wait( Device.Submit( read, [produced] ) );
		}
		finally
		{
			Device.QueueWaitForTests = null;
		}

		CollectionAssert.AreEqual( new[] { (Device.QueueFor( QueueType.Compute ).Timeline, produced.Value) }, waited, "the submission still waits for the compute queue's timeline at the producer's value" );
		var pixels = Device.Map( readback ).ToArray();

		Device.Wait( Pattern( reference, QueueType.Graphics ) );
		var expected = ReadBack( reference, ImageLayout.General );
		Assert.IsTrue( expected.Where( ( _, i ) => i % 4 != 3 ).Distinct().Count() > 50, "the pattern isn't one flat colour" );
		CollectionAssert.AreEqual( expected, pixels, "the graphics queue reads what compute wrote" );

		Device.Destroy( readback );
		Device.Destroy( pipeline );
		Device.Destroy( written );
		Device.Destroy( reference );
	}

	/// <summary>
	/// Barriers on the async compute queue that name graphics stages and accesses (a texture sampled by pixel and compute
	/// shaders, a buffer read as indices) keep only what that queue has, which validation accepts.
	/// </summary>
	[TestMethod]
	public void ComputeQueueBarriersKeepItsStages()
	{
		if ( !Device.Capabilities.AsyncCompute ) Assert.Inconclusive( "No async compute queue" );

		var texture = Device.CreateTexture( TextureInfo.RenderTarget( 16, 16, Format.RGBA8Unorm, name: "Moved" ) with { Usage = TextureUsage.ColorTarget | TextureUsage.Sampled | TextureUsage.Storage } );
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage | BufferUsage.Index, Name = "Read as indices" } );

		var list = Device.BeginCommandList( QueueType.Compute, "Graphics stages" );
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.General, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite,
			PipelineStage.VertexShader | PipelineStage.FragmentShader | PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite ) );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.VertexInput | PipelineStage.ComputeShader, SourceAccess = MemoryAccess.IndexRead | MemoryAccess.ShaderWrite, DestinationStage = PipelineStage.ComputeShader, DestinationAccess = MemoryAccess.ShaderRead } );
		list.Barrier( PipelineStage.AllGraphics, MemoryAccess.ColorTargetWrite, PipelineStage.EarlyFragmentTests | PipelineStage.LateFragmentTests, MemoryAccess.DepthTargetRead );
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.General, ImageLayout.ShaderRead, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite,
			PipelineStage.FragmentShader | PipelineStage.ComputeShader, MemoryAccess.ShaderRead ) );
		Device.Wait( Device.Submit( list ) );

		Device.Destroy( texture );
		Device.Destroy( buffer );
	}

	/// <summary>
	/// Writes in a deferred-uploads scope go with the next submission instead of waiting each, and work submitted after the
	/// scope reads them.
	/// </summary>
	[TestMethod]
	public void DeferredUploadsArriveBeforeLaterWork()
	{
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 4096, Usage = BufferUsage.Storage, Name = "Written" } );
		var readback = Device.CreateBuffer( new BufferInfo { Size = 4096, Memory = MemoryLocation.Readback, Name = "Readback" } );
		var values = Enumerable.Range( 0, 1024 ).Select( i => (uint)(i * 7 + 3) ).ToArray();

		var before = Device.Submissions;
		using ( Device.DeferUploads() ) Device.WriteBuffer<uint>( buffer, values );
		Assert.AreEqual( before, Device.Submissions, "a deferred write submits nothing by itself" );

		var copy = Device.BeginCommandList( QueueType.Graphics, "Copy" );
		copy.CopyBuffer( buffer, 0, readback, 0, 4096 );
		copy.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		Device.Wait( Device.Submit( copy ) );

		CollectionAssert.AreEqual( values, MemoryMarshal.Cast<byte, uint>( Device.Map( readback ) ).ToArray() );
	}

	/// <summary>
	/// Lists submitted later go to the GPU together, in order, in one submission: with the next list submitted normally,
	/// or when something waits for them.
	/// </summary>
	[TestMethod]
	public void ListsSubmittedLaterGoTogetherInOrder()
	{
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 4096, Usage = BufferUsage.Storage, Name = "Ordered" } );
		var readback = Device.CreateBuffer( new BufferInfo { Size = 4096, Memory = MemoryLocation.Readback, Name = "Readback" } );
		var transfer = new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead | MemoryAccess.TransferWrite };

		uint Run( bool waitForLast )
		{
			var before = Device.Submissions;
			SyncPoint last = default;
			for ( uint i = 1; i <= 3; i++ )
			{
				var list = Device.BeginCommandList( QueueType.Graphics, $"Fill {i}" );
				list.Barrier( transfer );
				list.FillBuffer( buffer, i );
				last = Device.SubmitLater( list );
			}

			Assert.AreEqual( before, Device.Submissions, "nothing reached the GPU yet" );
			Assert.IsFalse( Device.IsComplete( last ) );

			if ( !waitForLast )
			{
				var copy = Device.BeginCommandList( QueueType.Graphics, "Copy" );
				copy.Barrier( transfer );
				copy.CopyBuffer( buffer, 0, readback, 0, 4096 );
				copy.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
				Device.Wait( Device.Submit( copy ) );
				Assert.IsTrue( Device.IsComplete( last ) );
				Assert.AreEqual( before + 1, Device.Submissions, "the three went with the copy, in one submission" );
				return MemoryMarshal.Cast<byte, uint>( Device.Map( readback ) )[0];
			}

			Device.Wait( last );
			Assert.AreEqual( before + 1, Device.Submissions, "waiting sent the three in one submission" );
			return 0;
		}

		Run( waitForLast: true );
		Assert.AreEqual( 3u, Run( waitForLast: false ), "the last fill submitted is the one left" );
	}

	/// <summary>
	/// Per-frame uploads larger than a page, across more frames than are in flight, all arrive.
	/// </summary>
	[TestMethod]
	public void UploadsSpanPagesAndFrames()
	{
		const int count = 3 << 20;
		var buffer = Device.CreateBuffer( new BufferInfo { Size = count * 4L, Usage = BufferUsage.Storage, Name = "Big" } );
		var readback = Device.CreateBuffer( new BufferInfo { Size = count * 4L, Memory = MemoryLocation.Readback, Name = "Readback" } );
		var data = new uint[count];

		for ( int frame = 0; frame < 5; frame++ )
		{
			Device.BeginFrame();
			for ( int i = 0; i < count; i++ ) data[i] = (uint)(i * 3 + frame);

			var list = Device.BeginCommandList();
			list.UpdateBuffer<uint>( buffer, data.AsSpan( 0, count / 2 ) );
			list.UpdateBuffer<uint>( buffer, data.AsSpan( count / 2 ), count / 2 * 4L );
			list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead } );
			list.CopyBuffer( buffer, 0, readback, 0, count * 4L );
			list.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
			Device.Wait( Device.Submit( list ) );

			CollectionAssert.AreEqual( data, MemoryMarshal.Cast<byte, uint>( Device.Map( readback ) ).ToArray(), $"frame {frame}" );
		}
	}

	/// <summary>
	/// Destroyed resources are freed once the frames that used them are done, and their handles stop working at once.
	/// </summary>
	[TestMethod]
	public void DestructionWaitsForTheGpu()
	{
		Device.BeginFrame();
		var baseline = Device.MemoryUsage.Used;
		var texture = Device.CreateTexture( TextureInfo.RenderTarget( 512, 512, Format.RGBA16Float ) );
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 1 << 20, Usage = BufferUsage.Storage } );

		var list = Device.BeginCommandList();
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		list.ClearTexture( texture, Vector4.One );
		list.FillBuffer( buffer, 1 );
		Device.Submit( list );

		Device.Destroy( texture );
		Device.Destroy( buffer );
		Assert.IsFalse( Device.IsAlive( texture ) );
		Assert.ThrowsException<ArgumentException>( () => Device.InfoOf( texture ) );
		Assert.IsTrue( Device.MemoryUsage.Used > baseline, "the memory waits for the GPU" );

		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.AreEqual( baseline, Device.MemoryUsage.Used, "freed once its frame finished" );
	}

	/// <summary>
	/// The memory map lists every block the allocator holds with what's allocated in it, in address order: its blocks add up to
	/// what the device reserved and uses, and a new buffer is in one of them under its name.
	/// </summary>
	[TestMethod]
	public void TheMemoryMapListsWhatIsAllocated()
	{
		Device.BeginFrame();
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 1 << 20, Usage = BufferUsage.Storage, Name = "memory map test" } );

		var map = Device.MemoryMap();
		var (reserved, used) = Device.MemoryUsage;
		Assert.AreEqual( reserved, map.Sum( x => x.Size ), "the blocks are what's reserved" );
		Assert.AreEqual( used, map.Sum( x => x.Used ), "their allocations are what's used" );
		foreach ( var block in map )
		{
			Assert.AreEqual( block.Used, block.Allocations.Sum( x => x.Size ), "a block's allocations add up to its use" );
			for ( int i = 1; i < block.Allocations.Count; i++ )
				Assert.IsTrue( block.Allocations[i].Offset >= block.Allocations[i - 1].Offset + block.Allocations[i - 1].Size, "in address order, not overlapping" );
		}

		Assert.IsTrue( map.Any( x => !x.Images && x.Allocations.Any( a => a.Size >= 1 << 20 && a.Name == "memory map test" ) ), "the buffer is in a buffer block, named" );
		Device.Destroy( buffer );
	}

	/// <summary>
	/// Bindless slots are handed out in linear/sRGB pairs and reused once freed.
	/// </summary>
	[TestMethod]
	public void BindlessSlotsComeInPairs()
	{
		var a = Device.CreateTexture( TextureInfo.Texture2D( 4, 4, Format.RGBA8Unorm ) );
		var b = Device.CreateTexture( TextureInfo.Texture2D( 4, 4, Format.RGBA16Float ) );
		Assert.AreEqual( 0, Device.BindlessIndex( a ) % 2 );
		Assert.AreEqual( Device.BindlessIndex( a ) + 2, Device.BindlessIndex( b ) );

		var freed = Device.BindlessIndex( a );
		Device.Destroy( a );
		Device.WaitIdle();
		Device.BeginFrame();

		var c = Device.CreateTexture( TextureInfo.Texture2D( 4, 4, Format.RGBA8Unorm ) );
		Assert.AreEqual( freed, Device.BindlessIndex( c ) );
	}

	/// <summary>
	/// Inconclusive where the driver keeps nothing in a pipeline cache: its data is only the 32-byte header however many
	/// pipelines were made (Lavapipe), so there's nothing to save or load.
	/// </summary>
	static void RequireCachingDriver( byte[] data )
	{
		if ( data.Length <= 32 ) Assert.Inconclusive( "The driver keeps no pipelines in its pipeline cache (Lavapipe's data is only its header)" );
	}

	/// <summary>
	/// The pipeline cache comes back out non-empty, and a device made with it accepts it.
	/// </summary>
	[TestMethod]
	public void PipelineCacheRoundTrips()
	{
		using ( new SampleScene( Device, Format.RGBA8Unorm ) ) { }
		var data = Device.GetPipelineCacheData();
		RequireCachingDriver( data );
		Assert.IsTrue( data.Length > 32 );

		using var second = Device.Create( new DeviceOptions { Presentation = false, PipelineCacheData = data } );
		using ( new SampleScene( second, Format.RGBA8Unorm ) ) { }
		Assert.IsTrue( second.GetPipelineCacheData().Length >= data.Length / 2 );
	}

	[TestMethod]
	public void MenuCacheLeavesTheGameCacheUntilPrewarm()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-pipelines-{Guid.NewGuid():N}" );
		var options = new DeviceOptions { Presentation = false, PipelineCacheFolder = folder, DeferRecordedShaders = true, PipelinePartManifest = false };
		try
		{
			string menu, game;
			using ( var first = Device.Create( options ) )
			{
				menu = first.PipelineCachePath;
				using ( new SampleScene( first, Format.RGBA8Unorm ) ) { }
				RequireCachingDriver( first.GetPipelineCacheData() );
				first.PrewarmRecordedShaders();
				game = first.PipelineCachePath;
				Assert.AreNotEqual( menu, game );
				Assert.IsTrue( File.Exists( menu ) );
				Assert.IsFalse( first.PipelineCacheLoaded );
				using ( new SampleScene( first, Format.RGBA8Unorm ) ) { }
			}

			Assert.IsTrue( File.Exists( game ) );
			using var second = Device.Create( options );
			Assert.AreEqual( menu, second.PipelineCachePath );
			Assert.IsTrue( second.PipelineCacheLoaded );
			second.PrewarmRecordedShaders();
			second.PrewarmRecordedShaders();
			Assert.AreEqual( game, second.PipelineCachePath );
			Assert.IsTrue( second.PipelineCacheLoaded );
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A device with a pipeline cache folder saves its cache there when disposed, after making pipelines, and the next
	/// device for the same GPU loads it; a device that made none since loading doesn't write it again.
	/// </summary>
	[TestMethod]
	public void PipelineCacheFolderRoundTrips()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-pipelines-{Guid.NewGuid():N}" );
		try
		{
			string path;
			using ( var first = Device.Create( new DeviceOptions { Presentation = false, PipelineCacheFolder = folder } ) )
			{
				Assert.IsFalse( first.PipelineCacheLoaded, "nothing to load the first time" );
				using ( new SampleScene( first, Format.RGBA8Unorm ) ) { }
				Assert.IsTrue( first.PipelineCreation.Made > 0, "the sample made pipelines" );
				RequireCachingDriver( first.GetPipelineCacheData() );
				path = first.PipelineCachePath;
			}

			Assert.IsTrue( File.Exists( path ), "saved when the device was disposed" );
			var written = File.GetLastWriteTimeUtc( path );

			using ( var second = Device.Create( new DeviceOptions { Presentation = false, PipelineCacheFolder = folder } ) )
			{
				Assert.IsTrue( second.PipelineCacheLoaded, "the next device loads it" );
				Assert.IsFalse( second.SavePipelineCache(), "nothing new to save" );
			}

			Assert.AreEqual( written, File.GetLastWriteTimeUtc( path ), "not written again" );
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Saving the pipeline cache reads it into native memory, not a managed array: a map's cache runs to hundreds of MiB,
	/// and each save in the game put that much on the large object heap. The file is written through its handle, so a save
	/// allocates only its paths and file handle, 1 to 5 KiB whatever the cache's size, where a copy is the whole cache (AMD's
	/// driver sizes the sample's at 6.5 KiB, others at 25 to 33, so on AMD only a whole copy stands out from the paths). The
	/// part manifest, which the same call writes as lines of text (about 12 KiB for the sample), is off here: its lines are
	/// its own allocations, not a copy of the cache.
	/// </summary>
	[TestMethod]
	public void SavingThePipelineCacheAllocatesNoCopyOfIt()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-pipelines-{Guid.NewGuid():N}" );
		try
		{
			// A save on a device of its own first pays for the process's one-time setup (JIT, statics), so the save measured
			// below costs what every save does
			using ( var warm = Device.Create( new DeviceOptions { Presentation = false, PipelineCacheFolder = Path.Combine( folder, "warm" ), PipelinePartManifest = false } ) )
			{
				using ( new SampleScene( warm, Format.RGBA8Unorm ) ) { }
				warm.SavePipelineCache();
			}

			using var device = Device.Create( new DeviceOptions { Presentation = false, PipelineCacheFolder = folder, PipelinePartManifest = false } );
			using ( new SampleScene( device, Format.RGBA8Unorm ) ) { }
			RequireCachingDriver( device.GetPipelineCacheData() );

			var before = GC.GetAllocatedBytesForCurrentThread();
			Assert.IsTrue( device.SavePipelineCache(), "the sample's pipelines are saved" );
			var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

			var saved = new FileInfo( device.PipelineCachePath ).Length;
			Assert.IsTrue( allocated < Math.Min( saved, 8192 ), $"saving a {saved} B cache allocated {allocated} B" );
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// When pipeline cache synchronization is enabled (Intel Windows), <see cref="Device.SavePipelineCache"/> excludes
	/// concurrent graphics and compute pipeline builds while reading cache data, while pipeline builds still run in parallel
	/// with each other.
	/// </summary>
	[TestMethod]
	public void PipelineCacheSaveExcludesConcurrentPipelineBuildsWhenSynchronized()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-pipelines-{Guid.NewGuid():N}" );
		try
		{
			using var device = Device.Create( new DeviceOptions { Presentation = false, PipelineCacheFolder = folder, PipelinePartManifest = false } );
			Assert.AreEqual( OperatingSystem.IsWindows() && device.Adapter.VendorId == 0x8086, device.SyncPipelineCache, "enabled by default only on Intel Windows" );
			device.SyncPipelineCache = true;

			var vs = device.CreateShader( LoadShader( "triangle.vs.spv" ), "triangle vertex" );
			var ps = device.CreateShader( LoadShader( "triangle.ps.spv" ), "triangle fragment" );
			var cs = device.CreateShader( LoadShader( "pattern.cs.spv" ), "pattern" );
			device.CreateComputePipeline( new ComputePipelineInfo { Shader = cs, Entry = "MainCs", Name = "Seed" } );

			int activeBuilds = 0, activeSaves = 0, overlap = 0, buildsEntered = 0;
			using var build1Entered = new System.Threading.ManualResetEventSlim();
			using var build2Entered = new System.Threading.ManualResetEventSlim();
			using var releaseBuild1 = new System.Threading.ManualResetEventSlim();
			using var saveEntered = new System.Threading.ManualResetEventSlim();

			device.PipelineCacheAccessForTests = isSave =>
			{
				if ( isSave )
				{
					System.Threading.Interlocked.Increment( ref activeSaves );
					try
					{
						if ( System.Threading.Volatile.Read( ref activeBuilds ) != 0 ) System.Threading.Interlocked.Increment( ref overlap );
						saveEntered.Set();
					}
					finally
					{
						System.Threading.Interlocked.Decrement( ref activeSaves );
					}
				}
				else
				{
					System.Threading.Interlocked.Increment( ref activeBuilds );
					try
					{
						if ( System.Threading.Volatile.Read( ref activeSaves ) != 0 ) System.Threading.Interlocked.Increment( ref overlap );
						var n = System.Threading.Interlocked.Increment( ref buildsEntered );
						if ( n == 1 )
						{
							build1Entered.Set();
							releaseBuild1.Wait( 10_000 );
						}
						else if ( n == 2 )
						{
							build2Entered.Set();
						}
					}
					finally
					{
						System.Threading.Interlocked.Decrement( ref activeBuilds );
					}
				}
			};

			try
			{
				// Phase 1: a graphics pipeline build holds the read lock; a concurrent compute build proceeds in parallel,
				// while SavePipelineCache waits until all in-flight builds release the read lock.
				var build1 = System.Threading.Tasks.Task.Run( () => device.CreateGraphicsPipeline( new GraphicsPipelineInfo
				{
					VertexShader = vs,
					VertexEntry = "MainVs",
					FragmentShader = ps,
					FragmentEntry = "MainPs",
					Topology = PrimitiveTopology.TriangleList,
					Samples = 1,
					ColorFormats = [Format.RGBA8Unorm],
					Name = "Concurrent graphics",
				} ) );
				Assert.IsTrue( build1Entered.Wait( 10_000 ), "graphics build entered cache read lock" );

				var build2 = System.Threading.Tasks.Task.Run( () => device.CreateComputePipeline( new ComputePipelineInfo { Shader = cs, Entry = "MainCs", Name = "Parallel compute" } ) );
				Assert.IsTrue( build2Entered.Wait( 10_000 ), "a second pipeline build runs in parallel under the shared read lock" );
				Assert.IsTrue( build2.Wait( 10_000 ), "parallel compute build completed while graphics build held read lock" );

				var save1 = System.Threading.Tasks.Task.Run( device.SavePipelineCache );
				Assert.IsFalse( saveEntered.Wait( 200 ), "SavePipelineCache waited while a pipeline build held the cache read lock" );

				releaseBuild1.Set();
				Assert.IsTrue( build1.Wait( 10_000 ), "graphics build completed" );
				Assert.IsTrue( save1.Wait( 10_000 ), "SavePipelineCache completed after builds finished" );
				Assert.IsTrue( saveEntered.IsSet, "SavePipelineCache entered its write lock" );
				Assert.AreEqual( 0, overlap, "save and pipeline builds never overlapped" );

				// Phase 2: SavePipelineCache holds the write lock; a pipeline build waits until vkGetPipelineCacheData finishes.
				device.PipelineCacheAccessForTests = null;
				device.CreateComputePipeline( new ComputePipelineInfo { Shader = cs, Entry = "MainCs", Name = "Trigger second save" } );

				using var save2Entered = new System.Threading.ManualResetEventSlim();
				using var releaseSave2 = new System.Threading.ManualResetEventSlim();
				using var build3Entered = new System.Threading.ManualResetEventSlim();

				device.PipelineCacheAccessForTests = isSave =>
				{
					if ( isSave )
					{
						System.Threading.Interlocked.Increment( ref activeSaves );
						try
						{
							if ( System.Threading.Volatile.Read( ref activeBuilds ) != 0 ) System.Threading.Interlocked.Increment( ref overlap );
							save2Entered.Set();
							releaseSave2.Wait( 10_000 );
						}
						finally
						{
							System.Threading.Interlocked.Decrement( ref activeSaves );
						}
					}
					else
					{
						System.Threading.Interlocked.Increment( ref activeBuilds );
						try
						{
							if ( System.Threading.Volatile.Read( ref activeSaves ) != 0 ) System.Threading.Interlocked.Increment( ref overlap );
							build3Entered.Set();
						}
						finally
						{
							System.Threading.Interlocked.Decrement( ref activeBuilds );
						}
					}
				};

				var save2 = System.Threading.Tasks.Task.Run( device.SavePipelineCache );
				try
				{
					Assert.IsTrue( save2Entered.Wait( 10_000 ), "second save entered write lock" );

					var build3 = System.Threading.Tasks.Task.Run( () => device.CreateComputePipeline( new ComputePipelineInfo { Shader = cs, Entry = "MainCs", Name = "Blocked compute" } ) );
					Assert.IsFalse( build3Entered.Wait( 200 ), "pipeline build waited while SavePipelineCache held the write lock" );

					releaseSave2.Set();
					Assert.IsTrue( save2.Wait( 10_000 ), "second save completed" );
					Assert.IsTrue( build3.Wait( 10_000 ), "blocked compute build completed after save released the write lock" );
					Assert.IsTrue( build3Entered.IsSet, "blocked compute build entered after write lock release" );
					Assert.AreEqual( 0, overlap, "save and pipeline builds never overlapped in either direction" );
				}
				finally
				{
					releaseSave2.Set();
				}
			}
			finally
			{
				releaseBuild1.Set();
				device.PipelineCacheAccessForTests = null;
			}
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// <see cref="Device.SavePipelineCache"/> holds a worker lease so <see cref="Device.Dispose"/> waits for an in-flight
	/// save before destroying the device, and calls after disposal return false/empty without touching destroyed handles.
	/// </summary>
	[TestMethod]
	public void SavePipelineCacheWaitsForTeardownAndReturnsFalseOnceDisposed()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-pipelines-{Guid.NewGuid():N}" );
		try
		{
			var device = Device.Create( new DeviceOptions { Presentation = false, PipelineCacheFolder = folder, PipelinePartManifest = false } );
			using var inSave = new System.Threading.ManualResetEventSlim();
			using var releaseSave = new System.Threading.ManualResetEventSlim();
			try
			{
				using ( new SampleScene( device, Format.RGBA8Unorm ) ) { }
				device.PipelineCacheAccessForTests = isSave =>
				{
					if ( !isSave ) return;
					inSave.Set();
					releaseSave.Wait( 10_000 );
				};

				var save = System.Threading.Tasks.Task.Run( device.SavePipelineCache );
				Assert.IsTrue( inSave.Wait( 10_000 ), "background save entered" );

				var dispose = System.Threading.Tasks.Task.Run( device.Dispose );
				Assert.IsFalse( dispose.Wait( 200 ), "Dispose waited while SavePipelineCache held a device lease" );
				Assert.IsFalse( device.IsTornDown, "device is still alive while SavePipelineCache runs" );

				device.PipelineCacheAccessForTests = null;
				releaseSave.Set();
				Assert.IsTrue( save.Wait( 10_000 ), "in-flight save finished" );
				Assert.IsTrue( dispose.Wait( 10_000 ), "Dispose finished once save released its lease" );
				Assert.IsTrue( device.IsTornDown );

				Assert.IsFalse( device.SavePipelineCache(), "saving after disposal returns false" );
				Assert.AreEqual( 0, device.GetPipelineCacheData().Length, "reading cache data after disposal returns empty" );
			}
			finally
			{
				releaseSave.Set();
				device.PipelineCacheAccessForTests = null;
				device.Dispose();
			}
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A cache the size of a big map's (Construct's runs to about 300 MiB) is within what's saved, and a large one is saved
	/// and loaded without a managed copy. 64 MiB shows a copy as plainly as 300
	/// did (any copy is the whole size) and writes a fifth of the file: 300 MiB took 9 s.
	/// </summary>
	[TestMethod]
	public unsafe void AMapSizedPipelineCacheLoadsAndSavesWithoutAManagedCopy()
	{
		var mapSized = 300 << 20;
		Assert.IsTrue( mapSized <= PipelineCacheFile.MaxBytes, "a map's cache is within the cap" );
		const int size = 64 << 20;
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-pipelines-{Guid.NewGuid():N}" );
		var data = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc( size );
		try
		{
			var span = new Span<byte>( data, size );
			for ( int i = 0; i < size; i += 4096 ) span[i] = (byte)(i >> 12);

			var path = Path.Combine( folder, "cache.bin" );
			var before = GC.GetAllocatedBytesForCurrentThread();
			Assert.IsTrue( PipelineCacheFile.Save( path, span ), "saved" );
			var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
			Assert.IsTrue( allocated < 1 << 20, $"saving {size} B allocated {allocated} B" );

			before = GC.GetAllocatedBytesForCurrentThread();
			var loaded = PipelineCacheFile.Load( path, bytes =>
			{
				Assert.IsTrue( new ReadOnlySpan<byte>( data, size ).SequenceEqual( bytes ), "as saved" );
			}, out var problem );
			allocated = GC.GetAllocatedBytesForCurrentThread() - before;
			Assert.IsTrue( loaded, problem );
			Assert.IsTrue( allocated < 1 << 20, $"loading {size} B allocated {allocated} B" );
		}
		finally
		{
			System.Runtime.InteropServices.NativeMemory.Free( data );
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, true );
		}
	}

	/// <summary>A pipeline cache file that's truncated, corrupted or not one loads as nothing; a good one as what was saved.</summary>
	[TestMethod]
	public void DamagedPipelineCacheFilesLoadAsNothing()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-pipelines-{Guid.NewGuid():N}" );
		try
		{
			var path = Path.Combine( folder, "cache.bin" );
			var data = new byte[1000];
			new Random( 3 ).NextBytes( data );
			Assert.IsTrue( PipelineCacheFile.Save( path, data ) );
			CollectionAssert.AreEqual( data, PipelineCacheFile.Load( path ), "a good file loads as saved" );
			Assert.IsFalse( PipelineCacheFile.Load( path, _ => Assert.Fail( "an obsolete cache reached the driver" ), out var problem, generation: 1 ) );
			Assert.IsNull( problem, "updating the compiler is not file corruption" );

			var bytes = File.ReadAllBytes( path );
			bytes[^1] ^= 1;
			File.WriteAllBytes( path, bytes );
			Assert.IsNull( PipelineCacheFile.Load( path ), "a flipped bit" );

			File.WriteAllBytes( path, bytes[..^10] );
			Assert.IsNull( PipelineCacheFile.Load( path ), "a truncated file" );

			File.WriteAllBytes( path, data );
			Assert.IsNull( PipelineCacheFile.Load( path ), "not a cache file" );
			Assert.IsNull( PipelineCacheFile.Load( Path.Combine( folder, "missing.bin" ) ), "no file" );
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Many frames of the sample through the frame ring don't grow memory: command lists, upload pages and descriptor
	/// pools are recycled.
	/// </summary>
	[TestMethod]
	public void FramesRecycle()
	{
		using var scene = new SampleScene( Device, Format.RGBA8Unorm );
		var target = Target( 256, 256 );
		var layout = ImageLayout.Undefined;
		long reserved = 0;

		for ( int frame = 0; frame < 60; frame++ )
		{
			Device.BeginFrame();
			var list = Device.BeginCommandList();
			scene.Render( list, target, layout, ImageLayout.ShaderRead, frame / 60f );
			layout = ImageLayout.ShaderRead;
			Device.Submit( list );
			if ( frame == 10 ) reserved = Device.MemoryUsage.Reserved;
		}

		Device.WaitIdle();
		Assert.AreEqual( reserved, Device.MemoryUsage.Reserved, "steady frames allocate no more memory" );
	}

	/// <summary>
	/// Writes made outside any frame (loading textures before the first one) give their upload memory back as soon as
	/// they've finished, rather than keeping it until the next frame begins.
	/// </summary>
	[TestMethod]
	public void WritesBeforeTheFirstFrameReuseUploadMemory()
	{
		var pixels = new byte[1024 * 1024 * 4];
		var textures = new List<TextureHandle>();
		textures.Add( Device.CreateTexture( TextureInfo.Texture2D( 1024, 1024, Format.RGBA8Unorm, name: "Loaded 0" ) ) );
		Device.WriteTexture( textures[0], pixels );
		var after = Device.MemoryUsage.Reserved;

		for ( int i = 1; i < 32; i++ )
		{
			var texture = Device.CreateTexture( TextureInfo.Texture2D( 1024, 1024, Format.RGBA8Unorm, name: $"Loaded {i}" ) );
			Device.WriteTexture( texture, pixels );
			textures.Add( texture );
		}

		// 31 more textures of 4 MB each; without reuse, each write's 4 MB of upload memory would stay as well
		var grown = Device.MemoryUsage.Reserved - after;
		Assert.IsTrue( grown < 31 * pixels.Length * 3 / 2, $"{grown >> 20} MB reserved for 124 MB of textures" );
		foreach ( var texture in textures ) Device.Destroy( texture );
	}

	/// <summary>
	/// A 1280x720 4x MSAA depth target, the game window's at 4x: without a stencil it takes less video memory than with one.
	/// </summary>
	[TestMethod]
	public void DepthWithoutStencilTakesLessMemory()
	{
		var plain = Device.CreateTexture( TextureInfo.RenderTarget( 1280, 720, Format.D32Float, samples: 4, name: "D32" ) );
		var stencil = Device.CreateTexture( TextureInfo.RenderTarget( 1280, 720, Format.D32FloatS8Uint, samples: 4, name: "D32S8" ) );
		try
		{
			var plainBytes = (long)Device.Get( plain ).Memory.Size;
			var stencilBytes = (long)Device.Get( stencil ).Memory.Size;
			TestContext.WriteLine( $"1280x720 4x: D32Float {plainBytes / 1024.0 / 1024:F2} MiB, D32FloatS8Uint {stencilBytes / 1024.0 / 1024:F2} MiB" );
			Assert.IsTrue( plainBytes < stencilBytes );
		}
		finally
		{
			Device.Destroy( plain );
			Device.Destroy( stencil );
		}
	}

	/// <summary>
	/// With validation (the option; the layer needn't be there), a submitted barrier whose old layout isn't where the lists submitted before left the texture is
	/// reported: its old layout was taken when it was recorded, which a list recorded beside another can get wrong.
	/// </summary>
	[TestMethod]
	public void ABarrierFromTheWrongLayoutIsReported()
	{
		var texture = Device.CreateTexture( TextureInfo.Texture2D( 4, 4, Format.RGBA8Unorm, name: "Moved twice" ) );
		var first = Device.BeginCommandList( name: "Makes it readable" );
		first.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.ShaderRead, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.FragmentShader, MemoryAccess.ShaderRead ) );
		Device.Wait( Device.Submit( first ) );
		Assert.AreEqual( 0, TakeValidationErrors().Length );

		var second = Device.BeginCommandList( name: "Thinks it's a copy destination" );
		second.Barrier( TextureBarrier.Transition( texture, ImageLayout.CopyDestination, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.FragmentShader, MemoryAccess.ShaderRead ) );
		Device.Wait( Device.Submit( second ) );

		// The validation layer may report the layout too, from its own tracking
		CollectionAssert.Contains( TakeValidationErrors(), "Borealis.Vulkan.BarrierOldLayout" );
		Assert.AreEqual( ImageLayout.ShaderRead, Device.LayoutOf( texture ) );
	}

	/// <summary>
	/// A frame is complete once it has closed and the GPU has finished what was submitted up to then; the current frame never
	/// is. What a frame's lists copied to the CPU is read only then.
	/// </summary>
	[TestMethod]
	public void FramesAreCompleteOnceClosedAndFinished()
	{
		Device.BeginFrame();
		var frame = Device.FrameNumber;
		var target = Target( 64, 64 );
		var list = Device.BeginCommandList();
		list.Barrier( TextureBarrier.Transition( target, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
		list.BeginRendering( [ColorTarget.Of( target, new Vector4( 1, 0, 0, 1 ) )] );
		list.EndRendering();
		var point = Device.Submit( list );
		Device.Wait( point );
		Assert.IsFalse( Device.IsFrameComplete( frame ), "the current frame, though its work is done" );
		Assert.IsFalse( Device.IsFrameComplete( frame + 1 ), "a frame not begun" );

		Device.BeginFrame();
		Device.WaitIdle();
		Assert.IsTrue( Device.IsFrameComplete( frame ), "closed and finished" );
		Assert.IsFalse( Device.IsFrameComplete( frame + 1 ) );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.IsTrue( Device.IsFrameComplete( frame ), "and still, frames on" );
	}

	/// <summary>
	/// Threads waiting at once for one submission, or for an earlier or later one, all return once the GPU reaches theirs
	/// (the present thread and the latency watcher both wait for each frame).
	/// </summary>
	[TestMethod]
	public void ThreadsWaitingTogetherAllReturn()
	{
		var target = Target( 256, 256 );
		SyncPoint Clears()
		{
			var list = Device.BeginCommandList();
			// After the other list's clears of the same target: its writes come first
			list.Barrier( TextureBarrier.Transition( target, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
			for ( int i = 0; i < 64; i++ )
			{
				list.BeginRendering( [ColorTarget.Of( target, new Vector4( i / 64f, 0, 0, 1 ) )] );
				list.EndRendering();
			}

			return Device.Submit( list );
		}

		var first = Clears();
		var second = Clears();
		var points = new[] { second, first, second, first, second };
		var reached = new bool[points.Length];
		var threads = new System.Threading.Thread[points.Length];
		for ( int i = 0; i < points.Length; i++ )
		{
			var n = i;
			threads[n] = new System.Threading.Thread( () =>
			{
				// A throw here would end the test host: say what happened through reached instead
				try
				{
					var waited = true;
					if ( n % 2 == 0 ) Device.Wait( points[n] );
					else waited = Device.TryWait( points[n], TimeSpan.FromSeconds( 10 ) );
					reached[n] = waited && Device.IsComplete( points[n] );
				}
				catch ( Exception )
				{
					reached[n] = false;
				}
			} );
			threads[n].Start();
		}

		foreach ( var thread in threads ) Assert.IsTrue( thread.Join( 20_000 ), "a waiting thread returned" );
		CollectionAssert.AreEqual( new[] { true, true, true, true, true }, reached );
	}

	/// <summary>
	/// A frame starts while another thread presents on the graphics queue (the swap chain's present thread holding the queue
	/// for <c>vkQueuePresentKHR</c>): with nothing held to submit, the frame switch only keeps the queue's books and doesn't
	/// wait for the present. A frame with lists held does wait, as Vulkan wants, and submits them once the queue is free.
	/// </summary>
	[TestMethod]
	public void AFrameStartsWhileAPresentHoldsTheQueue()
	{
		var queue = Device.QueueFor( QueueType.Graphics );
		Device.BeginFrame();
		using var holding = new System.Threading.ManualResetEventSlim();
		using var release = new System.Threading.ManualResetEventSlim();
		var presenter = new System.Threading.Thread( () =>
		{
			lock ( queue.HandleLock )
			{
				holding.Set();
				release.Wait( 10_000 );
			}
		} );
		presenter.Start();
		Assert.IsTrue( holding.Wait( 10_000 ), "the presenting thread holds the queue" );

		try
		{
			var started = System.Threading.Tasks.Task.Run( Device.BeginFrame );
			Assert.IsTrue( started.Wait( 5_000 ), "the frame started while the queue was presenting" );

			// Held lists go to the queue: that waits for the present
			var list = Device.BeginCommandList( QueueType.Graphics, "Held" );
			var submitted = Device.SubmitLater( list );
			var held = System.Threading.Tasks.Task.Run( Device.BeginFrame );
			Assert.IsFalse( held.Wait( 200 ), "a frame with lists to submit waits for the queue" );
			release.Set();
			Assert.IsTrue( held.Wait( 10_000 ), "and starts once the present let it go" );
			Device.Wait( submitted );
		}
		finally
		{
			release.Set();
			presenter.Join();
		}
	}

	/// <summary>
	/// A wait for the whole device (<see cref="Device.WaitIdle"/>, a swap chain's resize, an upscaler's change) while another
	/// thread presents on the graphics queue: <c>vkDeviceWaitIdle</c> uses every queue, which Vulkan wants externally
	/// synchronised, so it runs once the present lets the queue go, not beside it.
	/// </summary>
	[TestMethod]
	public void WaitIdleWaitsForAPresentHoldingTheQueue()
	{
		var queue = Device.QueueFor( QueueType.Graphics );
		using var holding = new System.Threading.ManualResetEventSlim();
		using var release = new System.Threading.ManualResetEventSlim();
		var presenter = new System.Threading.Thread( () =>
		{
			lock ( queue.HandleLock )
			{
				holding.Set();
				release.Wait( 10_000 );
			}
		} );
		presenter.Start();
		Assert.IsTrue( holding.Wait( 10_000 ), "the presenting thread holds the queue" );

		try
		{
			using var calling = new System.Threading.ManualResetEventSlim();
			var idle = System.Threading.Tasks.Task.Factory.StartNew( () =>
			{
				calling.Set();
				Device.WaitIdle();
			}, System.Threading.Tasks.TaskCreationOptions.LongRunning );
			Assert.IsTrue( calling.Wait( 10_000 ), "the wait began" );
			Assert.IsFalse( idle.Wait( 1_000 ), "vkDeviceWaitIdle ran while the present held the queue" );
			release.Set();
			Assert.IsTrue( idle.Wait( 10_000 ), "and runs once the present let it go" );
		}
		finally
		{
			release.Set();
			presenter.Join();
		}

		Assert.IsFalse( Device.IsLost );
	}
}
