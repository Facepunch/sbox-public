using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Shaders;
using System.IO;
using System.Numerics;

namespace BorealisVulkanTests;

/// <summary>
/// The material binding service as the engine's <c>Graphics</c> draws use it (<see cref="ShaderDrawer"/> over material
/// objects): the same pixels as binding by reflection, no sets written once warm, sets freed when what they bind goes,
/// and kept constants bounded. Inconclusive where the shaders aren't built.
/// </summary>
[TestClass]
[DoNotParallelize]
public class MaterialServiceTests : GpuTest
{
	sealed class UnsharedHost( Device gpu, ShaderLibrary shaders, ShaderDefaults defaults ) : IShaderDrawerHost
	{
		public Device Gpu => gpu;
		public ShaderLibrary Shaders => shaders;
		public ShaderDefaults Defaults => defaults;
		public void ConfigureDrawer( ShaderDrawer drawer ) { }
		public bool RedrawnEveryFrame => false;
		public int ReadyToolsPass( int tools ) => 0;
		public void ApplyToolsPass( ref GraphicsPipelineInfo info, ShaderVariant variant, int tools ) { }
		public ApplyStencil ApplyOverlayStencil => null;
		public bool StencilWritesDepth( int stencil ) => false;
		public bool StencilReadsDepth( int stencil ) => false;
		public void SetStencilReference( CommandList list, Format depth, int stencil, ShaderPipelineState state ) { }
		public string DrawMarker( ShaderVariant variant ) => null;
		public void CheckConstantSize( ShaderStage stage, string name, int bytes ) { }
		public void TextureTransition( CommandList list, TextureHandle texture, ImageLayout layout, bool barrier ) { }
		public PipelineHandle CreateGraphicsPipeline( in GraphicsPipelineInfo info ) => Gpu.CreateGraphicsPipeline( info );
	}

	const int Size = 64;

	BackendDevice backend;
	ShaderLibrary library;
	ShaderDefaults defaults;
	ShaderDrawer drawer;

	[TestInitialize]
	public void CreateDrawer()
	{
		// The UI shaders are Slang modules: a backend's library reads them
		backend = new BackendDevice( Device, ShaderFileTests.Files );
		library = backend.Shaders;
		defaults = new ShaderDefaults( Device );
		drawer = new ShaderDrawer( Device, library, defaults );
	}

	/// <summary>
	/// A material of a shader that makes itself translucent (<c>#define S_TRANSLUCENT 1</c> with no feature: the USP's
	/// glass_scope, and Rubble's glass made at run time from its package shader) is translucent, from the
	/// <c>translucent</c> attribute its shader exports, as native reads a material's; a shader that doesn't
	/// (surface_test_rock) stays opaque without its feature.
	/// </summary>
	[TestMethod]
	public void ShadersThatDefineTranslucencyMakeTranslucentMaterials()
	{
		var rockRoot = backend.Content.Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "surface_test_rock.shader_c" ) ) ) ?? throw Missing.ContentError( "surface_test_rock isn't compiled" );
		var scope = Path.GetFullPath( Path.Combine( Fixtures.Core, "..", "addons", "content", "Assets", "weapons", "usp", "materials", "glass_scope.shader_c" ) );
		if ( !File.Exists( scope ) ) Missing.Content( "glass_scope isn't compiled" );
		if ( Borealis.Slang.ShaderFormat.IsSlangCompiledFile( scope ) ) Missing.Content( "glass_scope is a Slang shader: no vfx compile to read" );
		using var glass = new BackendMaterial( "glass_scope", Borealis.Source2.Shaders.Source2ShaderReader.Load( scope ), null, null );
		Assert.IsTrue( glass.IsTranslucent );

		using var rock = new BackendMaterial( "surface_test_rock", Borealis.Source2.Shaders.Source2ShaderReader.Load( Path.Combine( rockRoot, "shaders", "surface_test_rock.shader_c" ) ), null, null );
		Assert.IsFalse( rock.IsTranslucent );
	}

	[TestCleanup]
	public void DestroyDrawer()
	{
		Device?.WaitIdle();
		drawer?.Dispose();
		backend?.Dispose();
		defaults?.Dispose();
	}

	/// <summary>
	/// What a frame of UI drawing does, on textures that last between frames as pooled targets do: a layer cleared and
	/// composited through a quad, blended by multiply and lighten, and a mip chain filled by <c>downsample_cs</c>
	/// (compute), then the mip composited back. Returns the main target's pixels.
	/// </summary>
	byte[] Frame( GraphicsContext context, TextureHandle main, TextureHandle layer, TextureHandle mipped )
	{
		var filter = library.Load( "shaders/ui/ui_filter.shader" );
		context.SetTarget( layer );
		context.Clear( new Vector4( 0.25f, 0.5f, 0.75f, 1 ) );
		context.SetTarget( mipped );
		context.Clear( new Vector4( 1, 0.5f, 0, 1 ) );
		context.GenerateMips( mipped, library.Load( "shaders/passes/frame/downsample_cs.shader" ), method: 2 );

		context.SetTarget( main );
		context.Clear( new Vector4( 0.5f, 0.25f, 1, 1 ) );
		Assert.IsTrue( context.DrawQuad( filter, Composite( layer, 4, 4, 0 ), new Vector4( 4, 4, 16, 16 ), 0xFFFFFFFF ) );
		Assert.IsTrue( context.DrawQuad( filter, Composite( layer, 24, 4, 1 ), new Vector4( 24, 4, 16, 16 ), 0xFFFFFFFF ) );
		Assert.IsTrue( context.DrawQuad( filter, Composite( layer, 44, 4, 2 ), new Vector4( 44, 4, 16, 16 ), 0xFFFFFFFF ) );
		Assert.IsTrue( context.DrawQuad( filter, Composite( mipped, 4, 32, 0 ), new Vector4( 4, 32, 28, 28 ), 0x80FFFFFF ) );

		var readback = Device.CreateBuffer( new BufferInfo { Size = Size * Size * 4, Memory = MemoryLocation.Readback, Name = "Readback" } );
		context.CopyToBuffer( main, readback );
		context.FinishReadable();
		Device.Wait( Device.Submit( context.List ) );
		var pixels = Device.Map( readback ).ToArray();
		Device.Destroy( readback );
		return pixels;
	}

	/// <summary>
	/// Draws and dispatches through material objects give exactly the pixels binding by reflection does, and once each
	/// way of drawing has been seen, a frame writes no descriptor sets.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void DrawTheSamePixelsAsBindingByReflection( bool customHost )
	{
		if ( customHost )
		{
			drawer.Dispose();
			drawer = new ShaderDrawer( new UnsharedHost( Device, library, defaults ) );
		}
		var existingBuffers = Device.ListResources().Buffers.Select( b => b.Handle ).ToHashSet();
		var context = new GraphicsContext( Device, drawer, null );
		context.Begin( Device.BeginCommandList( QueueType.Graphics, "Targets" ) );
		var main = context.CreateTarget( Size, Size, Format.RGBA8Unorm, name: "Main" );
		var layer = context.CreateTarget( 16, 16, Format.RGBA8Unorm, name: "Layer" );
		var mipped = context.CreateTarget( 32, 32, Format.RGBA8Unorm, mips: 6, name: "Mipped" );
		context.Finish();
		Device.Submit( context.List );

		byte[] Run( bool objects )
		{
			drawer.MaterialObjects = objects;
			Device.BeginFrame();
			context.Begin( Device.BeginCommandList( QueueType.Graphics, objects ? "Material objects" : "Reflection" ) );
			return Frame( context, main, layer, mipped );
		}

		var reflection = Run( false );
		var objects = Run( true );
		var written = drawer.MaterialObjectStats.SetsWritten;
		var again = Run( true );
		var reflectionAgain = Run( false );

		CollectionAssert.AreEqual( reflection, reflectionAgain, "binding by reflection draws the same frame twice" );
		CollectionAssert.AreEqual( reflection, objects, "material objects draw the pixels binding by reflection does" );
		CollectionAssert.AreEqual( objects, again, "material objects draw the same frame twice" );
		Assert.IsTrue( drawer.MaterialObjectStats.Objects >= 4, "draws and dispatches made objects" );
		Assert.IsTrue( written > 0, "the first frame wrote sets" );
		Assert.AreEqual( written, drawer.MaterialObjectStats.SetsWritten, "a warm frame writes no descriptor sets" );
		Assert.AreEqual( 0, drawer.Fallbacks, "no draw fell back to binding by reflection" );
		context.Release();
		var cacheBuffers = Device.ListResources().Buffers.Where( b => !existingBuffers.Contains( b.Handle )
			&& (b.Name == "Pass constants" || b.Name.StartsWith( "Material constants" )) ).Select( b => b.Handle ).ToHashSet();
		Assert.IsTrue( cacheBuffers.Count > 0, "drawing allocated material-cache buffers" );
		drawer.Dispose();
		Assert.IsFalse( Device.ListResources().Buffers.Any( b => cacheBuffers.Contains( b.Handle ) ), "disposing a drawer frees its own cache, including when a host supplies no shared cache" );
	}

	/// <summary>
	/// Drawers made and disposed one after another on the device's material objects reuse a few slots rather than taking
	/// a new one each, and a reused slot draws the same pixels as the first drawer did.
	/// </summary>
	[TestMethod]
	public void DisposedDrawersGiveTheirSlotBack()
	{
		byte[] first = null;
		for ( int i = 0; i < 20; i++ )
		{
			using var shared = new ShaderDrawer( backend );
			var context = new GraphicsContext( Device, shared, null );
			context.Begin( Device.BeginCommandList( QueueType.Graphics, "Targets" ) );
			var main = context.CreateTarget( Size, Size, Format.RGBA8Unorm, name: "Main" );
			var layer = context.CreateTarget( 16, 16, Format.RGBA8Unorm, name: "Layer" );
			var mipped = context.CreateTarget( 32, 32, Format.RGBA8Unorm, mips: 6, name: "Mipped" );
			context.Finish();
			Device.Submit( context.List );

			Device.BeginFrame();
			context.Begin( Device.BeginCommandList( QueueType.Graphics, "Frame" ) );
			var pixels = Frame( context, main, layer, mipped );
			first ??= pixels;
			CollectionAssert.AreEqual( first, pixels, $"drawer {i} draws what the first did" );
			Device.WaitIdle();
			context.Release();
		}

		// A slot comes back at the first sweep after it's given back, so a drawer may take one more while the last waits
		Assert.IsTrue( backend.MaterialCache.SlotsMade <= 3, $"20 drawers made {backend.MaterialCache.SlotsMade} slots" );
	}

	/// <summary>
	/// A shader dispatched with more structures a frame than a material's draws keep (a mip chain's ten dispatches, each
	/// binding its own two mips) resolves each once: the next frame's dispatches find what they resolved.
	/// </summary>
	[TestMethod]
	public void ManyStructuresOfOneShaderResolveOnce()
	{
		var downsample = library.Load( "shaders/passes/frame/downsample_cs.shader" );
		var context = new GraphicsContext( Device, drawer, null );
		context.Begin( Device.BeginCommandList( QueueType.Graphics, "Targets" ) );
		var mipped = context.CreateTarget( 1024, 1024, Format.RGBA8Unorm, mips: 11, name: "Mipped" );
		context.Finish();
		Device.Submit( context.List );

		long Frame()
		{
			var before = drawer.MaterialObjectResolves;
			Device.BeginFrame();
			context.Begin( Device.BeginCommandList( QueueType.Graphics, "Mips" ) );
			context.SetTarget( mipped );
			context.Clear( new Vector4( 1, 0.5f, 0, 1 ) );
			context.GenerateMips( mipped, downsample, method: 2 );
			context.Finish();
			Device.Wait( Device.Submit( context.List ) );
			return drawer.MaterialObjectResolves - before;
		}

		Assert.IsTrue( Frame() >= 10, "the first frame resolves each mip's dispatch" );
		Assert.AreEqual( 0, Frame(), "the next frame's dispatches find what the first resolved" );
		context.Release();
	}

	/// <summary>
	/// A set that binds a texture which has gone is freed once nothing has bound it for
	/// <see cref="MaterialObjectCache.EvictAfterFrames"/> frames; a set still in use stays.
	/// </summary>
	[TestMethod]
	public void SetsForGoneTexturesAreFreed()
	{
		var filter = library.Load( "shaders/ui/ui_filter.shader" );
		var context = new GraphicsContext( Device, drawer, null );
		context.Begin( Device.BeginCommandList( QueueType.Graphics, "Targets" ) );
		var main = context.CreateTarget( Size, Size, Format.RGBA8Unorm, name: "Main" );
		var kept = context.CreateTarget( 8, 8, Format.RGBA8Unorm, name: "Kept" );
		var gone = Device.CreateTexture( TextureInfo.RenderTarget( 8, 8, Format.RGBA8Unorm, name: "Gone" ) );
		context.Track( gone, ImageLayout.Undefined );
		context.ClearTexture( kept, Vector4.One );
		context.ClearTexture( gone, Vector4.One );
		context.FinishReadable();
		Device.Submit( context.List );

		void Draw( params TextureHandle[] textures )
		{
			Device.BeginFrame();
			context.Begin( Device.BeginCommandList( QueueType.Graphics, "Frame" ) );
			context.SetTarget( main );
			foreach ( var texture in textures ) Assert.IsTrue( context.DrawQuad( filter, Composite( texture, 0, 0, 0 ), new Vector4( 0, 0, 8, 8 ), 0xFFFFFFFF ) );
			context.FinishReadable();
			Device.Submit( context.List );
		}

		Draw( kept, gone );
		var both = drawer.MaterialObjectStats.SetsHeld;
		context.Forget( gone );
		Device.Destroy( gone );

		for ( int frame = 0; frame < MaterialObjectCache.EvictAfterFrames + 16; frame++ ) Draw( kept );
		var after = drawer.MaterialObjectStats.SetsHeld;

		Assert.IsTrue( after < both, $"the gone texture's set was freed ({both} sets before, {after} after)" );
		Assert.IsTrue( after > 0, "the set still in use stays" );
		Device.WaitIdle();
		context.Release();
	}

	/// <summary>
	/// Constants kept by content (past the device's dynamic limit, or a material's per attribute value) are freed when
	/// nothing has asked for them for a while, so values that change every frame don't fill the buffer.
	/// </summary>
	[TestMethod]
	public void KeptConstantsStayBounded()
	{
		using var cache = new MaterialObjectCache( Device, defaults );
		var data = new byte[256];
		for ( int frame = 0; frame < 200; frame++ )
		{
			Device.BeginFrame();
			cache.NextEpoch();
			BitConverter.TryWriteBytes( data, frame );
			cache.KeepPassConstants( data, data.Length );
		}

		// At most the frames since the last eviction, plus those not yet freed, plus one eviction period
		var bound = (MaterialObjectCache.EvictAfterFrames + 8 + 6) * 256L;
		Assert.IsTrue( cache.ConstantBytes > 0, "constants were kept" );
		Assert.IsTrue( cache.ConstantBytes <= bound, $"{cache.ConstantBytes} bytes kept after 200 frames of new values, more than {bound}" );
	}

	/// <summary>
	/// A frame keeping more constants than one page of the material buffer holds (a scene setting an attribute constant on
	/// tens of thousands of objects) gets another page, rather than failing the frame, and each offset reads back its own.
	/// </summary>
	[TestMethod]
	public void KeptConstantsGrowPastAPage()
	{
		using var cache = new MaterialObjectCache( Device, defaults );
		Device.BeginFrame();
		cache.NextEpoch();

		var data = new byte[64 << 10];
		var offsets = new long[1024];
		for ( int i = 0; i < offsets.Length; i++ )
		{
			BitConverter.TryWriteBytes( data, i + 1 );
			offsets[i] = cache.KeepPassConstants( data, data.Length );
		}

		Assert.IsTrue( cache.ConstantBytes >= 64L << 20, $"{cache.ConstantBytes} bytes kept" );
		for ( int i = 0; i < offsets.Length; i++ ) Assert.AreEqual( i + 1, BitConverter.ToInt32( cache.MaterialConstantsAt( offsets[i], 4 ) ), $"constants {i} at {offsets[i]}" );
	}

	/// <summary>
	/// Pass constants start in small regions and a frame that outgrows its region moves on to a buffer with bigger ones,
	/// rather than failing: what it wrote before stays readable in the buffer it went in, which is destroyed once no frame
	/// can still record with it. Material constant pages start small too.
	/// </summary>
	[TestMethod]
	public void PassConstantsGrowWhenAFrameOutgrowsItsRegion()
	{
		using var cache = new MaterialObjectCache( Device, defaults );
		Device.BeginFrame();
		cache.NextEpoch();
		Assert.AreEqual( MaterialObjectCache.FirstPassRegionSize, cache.PassRegionSize );
		Assert.IsTrue( Device.SizeOf( cache.PassBuffer ) <= MaterialObjectCache.FirstPassRegionSize * Device.FramesInFlight, "the pass buffer starts small" );

		var size = (int)(MaterialObjectCache.FirstPassRegionSize / 4);
		var written = new (long Offset, BufferHandle Buffer)[6];
		for ( int i = 0; i < written.Length; i++ )
		{
			var offset = cache.AllocatePassConstants( size, out var data, out var buffer );
			BitConverter.TryWriteBytes( data, i + 1 );
			written[i] = (offset, buffer);
		}

		var first = written[0].Buffer;
		Assert.AreNotEqual( first, written[^1].Buffer, "the frame moved on to a bigger buffer" );
		Assert.IsTrue( cache.PassRegionSize > MaterialObjectCache.FirstPassRegionSize, $"region {cache.PassRegionSize}" );
		Assert.AreEqual( written[^1].Buffer, cache.PassBuffer );
		for ( int i = 0; i < written.Length; i++ )
			Assert.AreEqual( i + 1, BitConverter.ToInt32( Device.Map( written[i].Buffer ).Slice( (int)written[i].Offset, 4 ) ), $"constants {i}" );

		// Kept while the frame that left it, and the next, could still be recording with it
		Device.BeginFrame();
		cache.AllocatePassConstants( 16, out _, out _ );
		Assert.IsTrue( Device.IsAlive( first ), "kept the frame after" );
		Device.BeginFrame();
		cache.AllocatePassConstants( 16, out _, out _ );
		Assert.IsFalse( Device.IsAlive( first ), "destroyed two frames on" );

		var page = cache.AllocateMaterialConstants( 256, out _ );
		Assert.IsTrue( page < MaterialObjectCache.MaterialPageSize && MaterialObjectCache.MaterialPageSize <= 1 << 20, "material constant pages start small" );
	}

	/// <summary>
	/// A frame's sweep of material objects (the first pass state of each frame, evicting every eighth) allocates nothing: it
	/// made a closure every frame and a copy of every object every eighth, the steady scene's largest frames.
	/// </summary>
	[TestMethod]
	[TestCategory( Allocations.Category )]
	public void SweepsAllocateNothing()
	{
		using var cache = new MaterialObjectCache( Device, defaults );
		var data = new byte[256];
		cache.KeepPassConstants( data, data.Length );
		for ( int frame = 0; frame < MaterialObjectCache.EvictAfterFrames + 8; frame++ )
		{
			Device.BeginFrame();
			cache.NextEpoch();
		}

		Allocations.AssertSettles( "a frame's sweep", () => cache.NextEpoch(), beforePass: Device.BeginFrame );
	}

	/// <summary>
	/// A sweep that evicts allocates nothing either: it listed what it evicted in a new list each time, so a game whose
	/// material values change (a sign's text, a flashing light) made garbage every eighth frame.
	/// </summary>
	[TestMethod]
	[TestCategory( Allocations.Category )]
	public void EvictingSweepsAllocateNothing()
	{
		using var cache = new MaterialObjectCache( Device, defaults );
		var data = new byte[256];
		var value = 0;

		// A frame with constants nobody asks for again, so every sweep has some past the eviction age
		void Frame()
		{
			Device.BeginFrame();
			BitConverter.TryWriteBytes( data, value++ );
			cache.KeepPassConstants( data, data.Length );
		}

		for ( int frame = 0; frame < MaterialObjectCache.EvictAfterFrames + 16; frame++ )
		{
			Frame();
			cache.NextEpoch();
		}

		// Each pass is the first epoch of a sweeping frame (every eighth), which evicts
		Allocations.AssertSettles( "a sweep that evicts", () => cache.NextEpoch(), beforePass: () =>
		{
			Frame();
			while ( cache.Frame % 8 != 0 )
			{
				cache.NextEpoch();
				Frame();
			}
		} );
		Assert.IsTrue( cache.ConstantBytes <= (MaterialObjectCache.EvictAfterFrames + 8 + 6) * 256L, "the sweeps evicted" );
	}

	/// <summary>ui_filter's attributes for drawing <paramref name="texture"/> unfiltered at (x, y) with a blend mode.</summary>
	static ShaderAttributes Composite( TextureHandle texture, float x, float y, int blend )
	{
		var attributes = new ShaderAttributes();
		attributes.Set( "Texture", texture );
		attributes.Set( "PainterSourceGamma", 1 );
		attributes.Set( "UIGammaOutput", 1 );
		attributes.Set( "PainterScissorIndex", -1 );
		attributes.Set( "LayerMat", ShaderDefaults.Floats( Matrix4x4.Identity ) );
		attributes.Set( "TransformMat", ShaderDefaults.Floats( Matrix4x4.Identity ) );
		attributes.Set( "BoxPosition", x, y );
		attributes.Set( "FilterTint", 1, 1, 1, 1 );
		attributes.SetCombo( "D_BLENDMODE", blend );
		return attributes;
	}
}
