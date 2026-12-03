using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Shaders;
using System.Numerics;
using System.Runtime.InteropServices;

namespace BorealisVulkanTests;

/// <summary>
/// A shader drawn on its own through <see cref="ShaderDrawer"/> by a draw that's redrawn every frame (a scene's custom
/// object, <see cref="Borealis.RedrawnEveryFrame"/>) doesn't wait for its pipeline: workers make it and the draw is skipped
/// meanwhile, and its variant is made on a worker first. Any other draw of the same shader still waits for its own and draws.
/// </summary>
[TestClass]
public class RedrawnDrawTests : GpuTest
{
	const int Size = 32;

	[StructLayout( LayoutKind.Sequential )]
	struct BoxInstance
	{
		public Vector4 Rect, Color, BorderRadius, BorderRadiusV, BorderSize, BorderColorL, BorderColorT, BorderColorR, BorderColorB;
		public int TextureIndex, SamplerIndex;
		public float BackgroundAngle;
		public Vector4 BackgroundRect, BackgroundTint;
		public int BorderImageIndex, BorderImageSamplerIndex;
		public Vector4 BorderImageSlice, BorderImageTint;
		public uint Flags;
		public int ScissorIndex, TransformIndex, InverseScissorIndex, TextMaskIndex, TextMaskSamplerIndex;
		public Vector4 BackgroundClipRect;
		public int ShapeIndex;
	}

	[TestMethod]
	public void RedrawnDrawsSkipUntilWorkersMakeTheirPipeline()
	{
		using var backend = new BackendDevice( Device, ShaderFileTests.Files );
		using var defaults = new ShaderDefaults( Device );
		var shader = backend.Shaders.Load( "shaders/ui/ui_cssbox_batched.shader" );
		if ( shader is null ) Missing.Content( "ui_cssbox_batched isn't built" );
		using var drawer = new ShaderDrawer( Device, backend.Shaders, defaults );
		Device.SkipDrawsUntilReady = true;

		BoxInstance[] boxes = [new() { Rect = new Vector4( 0, 0, Size, Size ), Color = new Vector4( 1, 0, 0, 1 ), ScissorIndex = -1, InverseScissorIndex = -1, ShapeIndex = -1 }];
		var instances = Buffer( MemoryMarshal.AsBytes<BoxInstance>( boxes ) );
		var transforms = Buffer( MemoryMarshal.AsBytes<Matrix4x4>( [Matrix4x4.Identity] ) );
		var indices = Device.CreateBuffer( new BufferInfo { Size = 6 * 4, Usage = BufferUsage.Index } );
		Device.WriteBuffer<uint>( indices, [0, 1, 2, 0, 2, 3] );
		var attributes = new ShaderAttributes();
		attributes.Set( "BoxInstances", instances );
		attributes.Set( "TransformBuffer", transforms );
		attributes.Set( "LayerMat", ShaderDefaults.Floats( Matrix4x4.Identity ) );
		attributes.Set( "UIGammaOutput", 1 );
		attributes.SetCombo( "D_BLENDMODE", 0 );

		var color = Device.CreateTexture( TextureInfo.RenderTarget( Size, Size, Format.RGBA8Unorm, name: "Redrawn" ) );
		var layout = ImageLayout.Undefined;
		void DrawBoxes( CommandList list ) => drawer.DrawIndexedInstanced( list, shader, attributes, Format.RGBA8Unorm, 1, indices, 6, boxes.Length, new Vector4( 0, 0, Size, Size ) );
		(byte, byte, byte, byte) Draw( bool redrawn, out int skipped )
		{
			var list = Device.BeginCommandList( QueueType.Graphics, "Redrawn" );
			list.Barrier( TextureBarrier.Transition( color, layout, ImageLayout.ColorTarget, PipelineStage.ColorTargetOutput, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
			layout = ImageLayout.ColorTarget;
			list.BeginRendering( [ColorTarget.Of( color, Vector4.Zero )] );
			if ( redrawn )
			{
				using ( Borealis.RedrawnEveryFrame.Begin() ) DrawBoxes( list );
			}
			else DrawBoxes( list );
			list.EndRendering();
			skipped = list.SkippedDraws;
			Device.Wait( Device.Submit( list ) );
			var pixels = ReadBack( color, ImageLayout.ColorTarget );
			layout = ImageLayout.CopySource;
			return Pixel( pixels, Size, Size / 2, Size / 2 );
		}

		// Redrawn: its variant is made on a worker (ShaderDrawer.MakeVariantsAside), nothing drawn or asked of the device meanwhile
		Assert.AreEqual( ((byte)0, (byte)0, (byte)0, (byte)0), Draw( redrawn: true, out _ ) );
		Assert.AreEqual( 0, Device.DeferredPipelines.Made + Device.DeferredPipelines.Pending, "the variant wasn't made where it was asked for" );
		Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => drawer.VariantsBeingMadeAside == 0, TimeSpan.FromSeconds( 60 ) ) );

		// Then the pipeline goes to the workers (very rarely they make it before the draw)
		Draw( redrawn: true, out var skippedFirst );
		var stats = Device.DeferredPipelines;
		Assert.AreEqual( 1, stats.Made + stats.Pending, "the redrawn draw's pipeline was made on the workers, not where it was asked for" );
		Assert.IsTrue( skippedFirst <= 1 );

		// Not redrawn: a pipeline of its own, waited for, drawn now
		Assert.AreEqual( ((byte)255, (byte)0, (byte)0, (byte)255), Draw( redrawn: false, out var skippedOther ) );
		Assert.AreEqual( 0, skippedOther );

		// The redrawn one draws once the workers are done
		Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
		Assert.AreEqual( ((byte)255, (byte)0, (byte)0, (byte)255), Draw( redrawn: true, out var skippedAfter ) );
		Assert.AreEqual( 0, skippedAfter );
		Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ) );
	}

	/// <summary>
	/// A .shader draw redrawn every frame whose own variant is still being made on a worker, then whose own pipeline a builder
	/// is still making, draws with its stand-in (<see cref="ShaderDrawer.StandIns"/>): the box shader's generic form, which reads
	/// <c>D_PAINTER_SCREENPIXELS</c> at run time and drops what it discards by its coverage, linked at once from its parts. It
	/// draws the same pixels as the box's own variant, with the combo off and on, once its stand-in's parts are made.
	/// </summary>
	[TestMethod]
	public void RedrawnDrawsDrawWithTheirStandInWhileTheirOwnIsMade()
	{
		if ( !ShaderDrawer.MakeVariantsAside || !ShaderDrawer.StandIns ) Assert.Inconclusive( "Variants aren't made aside or stand-ins are off" );
		if ( !Device.Capabilities.PipelineLibraries ) Assert.Inconclusive( "Stand-ins link from parts: the device has no pipeline libraries" );
		using var backend = new BackendDevice( Device, ShaderFileTests.Files );
		using var defaults = new ShaderDefaults( Device );
		var shader = backend.Shaders.Load( "shaders/ui/ui_cssbox_batched.shader" );
		if ( shader is null ) Missing.Content( "ui_cssbox_batched isn't built" );
		using var drawer = new ShaderDrawer( Device, backend.Shaders, defaults );
		Device.SkipDrawsUntilReady = true;

		// A box rounded at its corners (the pixel stage discards outside them), in a painter viewport twice the target's: with
		// D_PAINTER_SCREENPIXELS it's drawn at half its size
		BoxInstance[] boxes = [new() { Rect = new Vector4( 0, 0, Size, Size ), Color = new Vector4( 1, 0, 0, 1 ), BorderRadius = new Vector4( 8 ), BorderRadiusV = new Vector4( 8 ), ScissorIndex = -1, InverseScissorIndex = -1, ShapeIndex = -1 }];
		var instances = Buffer( MemoryMarshal.AsBytes<BoxInstance>( boxes ) );
		var transforms = Buffer( MemoryMarshal.AsBytes<Matrix4x4>( [Matrix4x4.Identity] ) );
		var indices = Device.CreateBuffer( new BufferInfo { Size = 6 * 4, Usage = BufferUsage.Index } );
		Device.WriteBuffer<uint>( indices, [0, 1, 2, 0, 2, 3] );
		var attributes = new ShaderAttributes();
		attributes.Set( "BoxInstances", instances );
		attributes.Set( "TransformBuffer", transforms );
		attributes.Set( "LayerMat", ShaderDefaults.Floats( Matrix4x4.Identity ) );
		attributes.Set( "UIGammaOutput", 1 );
		attributes.Set( "PainterScreenViewport", 0, 0, Size * 2, Size * 2 );
		attributes.SetCombo( "D_BLENDMODE", 0 );

		var color = Device.CreateTexture( TextureInfo.RenderTarget( Size, Size, Format.RGBA8Unorm, name: "Stand-in" ) );
		var layout = ImageLayout.Undefined;
		byte[] Draw( int screenPixels, out int skipped )
		{
			attributes.SetCombo( "D_PAINTER_SCREENPIXELS", screenPixels );
			var list = Device.BeginCommandList( QueueType.Graphics, "Stand-in" );
			list.Barrier( TextureBarrier.Transition( color, layout, ImageLayout.ColorTarget, PipelineStage.ColorTargetOutput, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
			layout = ImageLayout.ColorTarget;
			list.BeginRendering( [ColorTarget.Of( color, Vector4.Zero )] );
			using ( Borealis.RedrawnEveryFrame.Begin() ) drawer.DrawIndexedInstanced( list, shader, attributes, Format.RGBA8Unorm, 1, indices, 6, boxes.Length, new Vector4( 0, 0, Size, Size ) );
			list.EndRendering();
			skipped = list.SkippedDraws;
			Device.Wait( Device.Submit( list ) );
			var pixels = ReadBack( color, ImageLayout.ColorTarget );
			layout = ImageLayout.CopySource;
			return pixels;
		}

		static int Drawn( byte[] pixels ) => Enumerable.Range( 0, Size * Size ).Count( i => pixels[i * 4 + 3] != 0 );
		using var gate = new System.Threading.ManualResetEventSlim( false );
		ShaderDrawer.MakingAsideGate = gate;
		try
		{
			// Its own variant held on its worker, its stand-in not made yet either: nothing drawn
			Assert.AreEqual( 0, Drawn( Draw( 1, out _ ) ) );
			Assert.AreEqual( 1, drawer.VariantsBeingMadeAside );
			Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => drawer.StandInsBeingMade == 0, TimeSpan.FromSeconds( 120 ) ), "the stand-in is made" );
			Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 120 ) ), "its parts are made" );

			// Then the stand-in draws while the variant is still held, with the combo on, and (its stand-in made at once from
			// the same stages) off
			var standInOn = Draw( 1, out var skippedOn );
			Assert.AreEqual( 0, skippedOn, "drawn with the stand-in" );
			Assert.AreEqual( 1, drawer.VariantsBeingMadeAside, "its own variant is still being made" );
			var standInOff = Draw( 0, out _ );
			Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => drawer.StandInsBeingMade == 0, TimeSpan.FromSeconds( 60 ) ) );
			standInOff = Draw( 0, out var skippedOff );
			Assert.AreEqual( 0, skippedOff, "drawn with the stand-in" );
			Assert.IsTrue( drawer.StandInDraws >= 2 );
			Assert.IsTrue( Drawn( standInOn ) > 0, "the stand-in drew the box" );
			Assert.IsTrue( Drawn( standInOff ) > Drawn( standInOn ) * 3, $"the combo is read at run time: {Drawn( standInOff )} pixels off, {Drawn( standInOn )} on" );
			Assert.AreEqual( 0, Pixel( standInOff, Size, 0, 0 ).A, "the rounded corner is dropped" );

			// Its own variants made, their pipelines from the builders: then the box's own pixels are the stand-in's
			gate.Set();
			Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => drawer.VariantsBeingMadeAside == 0, TimeSpan.FromSeconds( 60 ) ) );
			Draw( 1, out _ );
			Draw( 0, out _ );
			Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => drawer.VariantsBeingMadeAside == 0, TimeSpan.FromSeconds( 60 ) ) );
			Draw( 1, out _ );
			Draw( 0, out _ );
			Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 120 ) ) );
			var draws = drawer.StandInDraws;
			CollectionAssert.AreEqual( standInOn, Draw( 1, out var ownOn ), "the combo on" );
			CollectionAssert.AreEqual( standInOff, Draw( 0, out var ownOff ), "the combo off" );
			Assert.AreEqual( 0, ownOn + ownOff );
			Assert.AreEqual( draws, drawer.StandInDraws, "drawn with its own" );
			Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ) );
		}
		finally
		{
			gate.Set();
			ShaderDrawer.MakingAsideGate = null;
		}
	}

	/// <summary>
	/// A dispatch redrawn every frame (a sprite batch's) whose variant is still made on a worker doesn't run and says so
	/// (<see cref="ShaderDrawer.VariantPending"/>), so the backend skips it as it does such a draw rather than throwing; it runs
	/// once the variant is made.
	/// </summary>
	[TestMethod]
	public void RedrawnDispatchesSkipWhileTheirVariantIsMade()
	{
		using var backend = new BackendDevice( Device );
		using var drawer = new ShaderDrawer( backend );
		var sprite = backend.Shaders.Load( "shaders/sprite/sprite_cs.shader" );
		if ( sprite is null ) Missing.Content( "sprite_cs isn't compiled" );

		var sprites = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Sprites" } );
		var spritesOut = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Sprites out" } );
		var distances = Device.CreateBuffer( new BufferInfo { Size = 64, Usage = BufferUsage.Storage, Name = "Distances" } );
		var counter = Device.CreateBuffer( new BufferInfo { Size = 4, Usage = BufferUsage.Storage, Name = "Counter" } );
		Device.WriteBuffer<float>( sprites, new float[64] );
		Device.WriteBuffer<float>( distances, new float[16] );
		Device.WriteBuffer<uint>( counter, [0] );
		var attributes = new ShaderAttributes();
		attributes.SetData( "PerViewConstantBuffer_t", new byte[Borealis.Gpu.ViewConstants.NativeSize] );
		attributes.Set( "Sprites", sprites );
		attributes.Set( "SpriteBufferOut", spritesOut );
		attributes.Set( "DistanceBuffer", distances );
		attributes.Set( "AtomicCounter", counter );
		attributes.Set( "SpriteCount", 1 );
		attributes.Set( "CameraPosition", 0, 0, 0 );

		bool Dispatch()
		{
			Device.BeginFrame();
			var list = Device.BeginCommandList( QueueType.Graphics, "Redrawn dispatch" );
			bool done;
			using ( Borealis.RedrawnEveryFrame.Begin() ) done = drawer.Dispatch( list, sprite, attributes, 1, 1, 1 );
			Device.Wait( Device.Submit( list ) );
			return done;
		}

		Assert.IsFalse( Dispatch(), "the variant is made on a worker first" );
		Assert.IsTrue( drawer.VariantPending, "a dispatch skipped while its variant is made says so" );
		Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => drawer.VariantsBeingMadeAside == 0, TimeSpan.FromSeconds( 60 ) ) );
		Assert.IsTrue( Dispatch(), "it runs once the variant is made" );
		Assert.IsFalse( drawer.VariantPending );
		Device.WaitIdle();

		foreach ( var buffer in (ReadOnlySpan<BufferHandle>)[sprites, spritesOut, distances, counter] ) Device.Destroy( buffer );
	}

	/// <summary>
	/// With variants made where they're asked for, as the game's <c>-wait-for-shaders</c> sets for tests and captures, a
	/// dispatch redrawn every frame runs the first time it's asked, its variant made there rather than on a worker.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void RedrawnDispatchesRunAtOnceWhenVariantsAreMadeWhereAsked()
	{
		var aside = ShaderDrawer.MakeVariantsAside;
		ShaderDrawer.MakeVariantsAside = false;
		try
		{
			RunRedrawnDispatchAtOnce();
		}
		finally
		{
			ShaderDrawer.MakeVariantsAside = aside;
		}
	}

	void RunRedrawnDispatchAtOnce()
	{
		using var backend = new BackendDevice( Device );
		using var drawer = new ShaderDrawer( backend );
		var sprite = backend.Shaders.Load( "shaders/sprite/sprite_cs.shader" );
		if ( sprite is null ) Missing.Content( "sprite_cs isn't compiled" );

		var sprites = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Sprites" } );
		var spritesOut = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Sprites out" } );
		var distances = Device.CreateBuffer( new BufferInfo { Size = 64, Usage = BufferUsage.Storage, Name = "Distances" } );
		var counter = Device.CreateBuffer( new BufferInfo { Size = 4, Usage = BufferUsage.Storage, Name = "Counter" } );
		Device.WriteBuffer<float>( sprites, new float[64] );
		Device.WriteBuffer<float>( distances, new float[16] );
		Device.WriteBuffer<uint>( counter, [0] );
		var attributes = new ShaderAttributes();
		attributes.SetData( "PerViewConstantBuffer_t", new byte[Borealis.Gpu.ViewConstants.NativeSize] );
		attributes.Set( "Sprites", sprites );
		attributes.Set( "SpriteBufferOut", spritesOut );
		attributes.Set( "DistanceBuffer", distances );
		attributes.Set( "AtomicCounter", counter );
		attributes.Set( "SpriteCount", 1 );
		attributes.Set( "CameraPosition", 0, 0, 0 );

		bool Dispatch()
		{
			Device.BeginFrame();
			var list = Device.BeginCommandList( QueueType.Graphics, "Redrawn dispatch" );
			bool done;
			using ( Borealis.RedrawnEveryFrame.Begin() ) done = drawer.Dispatch( list, sprite, attributes, 1, 1, 1 );
			Device.Wait( Device.Submit( list ) );
			return done;
		}

		Assert.IsTrue( Dispatch(), "the variant is made where it's asked for and the dispatch runs" );
		Assert.IsFalse( drawer.VariantPending );
		Assert.AreEqual( 0, drawer.VariantsBeingMadeAside, "nothing made on a worker" );
		Device.WaitIdle();

		foreach ( var buffer in (ReadOnlySpan<BufferHandle>)[sprites, spritesOut, distances, counter] ) Device.Destroy( buffer );
	}

	/// <summary>
	/// A dispatch redrawn every frame (a camera's command list's) whose compute pipeline isn't made doesn't make it on the
	/// recording thread: a builder makes it (<see cref="Device.ComputePipelineReady"/>) and the dispatch is skipped, saying so
	/// (<see cref="ShaderDrawer.VariantPending"/>), then runs once it's made. A one-off dispatch of another variant still
	/// makes its own where it's asked for, and runs.
	/// </summary>
	[TestMethod]
	public void RedrawnDispatchesSkipWhileABuilderMakesTheirPipeline()
	{
		using var backend = new BackendDevice( Device );
		using var drawer = new ShaderDrawer( backend );
		var sprite = backend.Shaders.Load( "shaders/sprite/sprite_cs.shader" );
		if ( sprite is null ) Missing.Content( "sprite_cs isn't compiled" );
		Device.SkipDrawsUntilReady = true;

		var sprites = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Sprites" } );
		var spritesOut = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Sprites out" } );
		var distances = Device.CreateBuffer( new BufferInfo { Size = 64, Usage = BufferUsage.Storage, Name = "Distances" } );
		var counter = Device.CreateBuffer( new BufferInfo { Size = 4, Usage = BufferUsage.Storage, Name = "Counter" } );
		Device.WriteBuffer<float>( sprites, new float[64] );
		Device.WriteBuffer<float>( distances, new float[16] );
		Device.WriteBuffer<uint>( counter, [0] );
		var attributes = new ShaderAttributes();
		attributes.SetData( "PerViewConstantBuffer_t", new byte[Borealis.Gpu.ViewConstants.NativeSize] );
		attributes.Set( "Sprites", sprites );
		attributes.Set( "SpriteBufferOut", spritesOut );
		attributes.Set( "DistanceBuffer", distances );
		attributes.Set( "AtomicCounter", counter );
		attributes.Set( "SpriteCount", 1 );
		attributes.Set( "CameraPosition", 0, 0, 0 );

		bool Dispatch( bool redrawn )
		{
			Device.BeginFrame();
			var list = Device.BeginCommandList( QueueType.Graphics, "Redrawn dispatch" );
			bool done;
			if ( redrawn )
			{
				using ( Borealis.RedrawnEveryFrame.Begin() ) done = drawer.Dispatch( list, sprite, attributes, 1, 1, 1 );
			}
			else done = drawer.Dispatch( list, sprite, attributes, 1, 1, 1 );
			Device.Wait( Device.Submit( list ) );
			return done;
		}

		// The variant first (made aside), then the pipeline (very rarely a builder makes it before the dispatch looks)
		var done = Dispatch( redrawn: true );
		Assert.IsTrue( done || drawer.VariantPending );
		Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => drawer.VariantsBeingMadeAside == 0, TimeSpan.FromSeconds( 60 ) ) );
		var skipped = drawer.ComputeDispatchesSkipped;
		done = Dispatch( redrawn: true );
		Assert.IsTrue( done || drawer.VariantPending, "a dispatch skipped while its pipeline is made says so" );
		Assert.IsTrue( done || drawer.ComputeDispatchesSkipped == skipped + 1 );
		Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => Device.ComputePipelinesQueued == 0, TimeSpan.FromSeconds( 60 ) ) );
		Assert.IsTrue( Dispatch( redrawn: true ), "it runs once a builder made its pipeline" );
		Assert.IsFalse( drawer.VariantPending );

		// One-off: made here, run now
		attributes.Set( "SpriteCount", 2 );
		using ( var oneOff = new ShaderDrawer( backend ) )
		{
			Device.BeginFrame();
			var list = Device.BeginCommandList( QueueType.Graphics, "One-off dispatch" );
			Assert.IsTrue( oneOff.Dispatch( list, sprite, attributes, 1, 1, 1 ), "a one-off dispatch waits for its own" );
			Device.Wait( Device.Submit( list ) );
		}

		Device.WaitIdle();
		foreach ( var buffer in (ReadOnlySpan<BufferHandle>)[sprites, spritesOut, distances, counter] ) Device.Destroy( buffer );
	}

	/// <summary>
	/// A shader file written while a variant is made aside for a dispatch redrawn every frame: the drawer lets go of its lookups
	/// (<see cref="ShaderLibrary.FilesGeneration"/>) but not of the worker, which makes device modules, so disposing it still
	/// waits for that worker as for the one asked for since.
	/// </summary>
	[TestMethod]
	public void DisposeWaitsForAVariantMadeAsideBeforeAFileChanged()
	{
		if ( !ShaderDrawer.MakeVariantsAside ) Assert.Inconclusive( "Variants aren't made aside (BOREALIS_VARIANTS_ASIDE=0)" );
		using var backend = new BackendDevice( Device );
		var sprite = backend.Shaders.Load( "shaders/sprite/sprite_cs.shader" );
		if ( sprite is null ) Missing.Content( "sprite_cs isn't compiled" );

		ShaderDrawer drawer = null;
		var attributes = new ShaderAttributes();
		bool Dispatch()
		{
			var list = Device.BeginCommandList( QueueType.Graphics, "Redrawn dispatch" );
			bool done;
			using ( Borealis.RedrawnEveryFrame.Begin() ) done = drawer.Dispatch( list, sprite, attributes, 1, 1, 1 );
			Device.Wait( Device.Submit( list ) );
			return done;
		}

		using var gate = new System.Threading.ManualResetEventSlim( false );
		ShaderDrawer.MakingAsideGate = gate;
		try
		{
			drawer = new ShaderDrawer( backend );
			Assert.IsFalse( Dispatch(), "made on a worker" );
			Assert.AreEqual( 1, drawer.VariantsBeingMadeAside );

			backend.Shaders.FileWritten( "shaders/sprite/sprite_cs.shader" );
			Assert.IsFalse( Dispatch(), "asked for again from the files as they are" );
			Assert.AreEqual( 2, drawer.VariantsBeingMadeAside, "the worker from before the file changed is still the drawer's" );

			var disposing = System.Threading.Tasks.Task.Run( drawer.Dispose );
			Assert.IsFalse( disposing.Wait( 300 ), "disposing waits for both workers" );
			gate.Set();
			Assert.IsTrue( disposing.Wait( TimeSpan.FromSeconds( 60 ) ), "and ends once they're done" );
			Assert.AreEqual( 0, drawer.VariantsBeingMadeAside );
			drawer = null;
		}
		finally
		{
			gate.Set();
			ShaderDrawer.MakingAsideGate = null;
			drawer?.Dispose();
		}
	}

	BufferHandle Buffer( ReadOnlySpan<byte> data )
	{
		var buffer = Device.CreateBuffer( new BufferInfo { Size = data.Length, Usage = BufferUsage.Storage } );
		Device.WriteBuffer( buffer, data );
		return buffer;
	}
}
