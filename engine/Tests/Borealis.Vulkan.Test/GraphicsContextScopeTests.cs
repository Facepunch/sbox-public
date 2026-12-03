using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Shaders;
using System.IO;
using System.Numerics;
using static BorealisVulkanTests.GraphicsContextTests;

namespace BorealisVulkanTests;

/// <summary>
/// <see cref="GraphicsContext"/>'s rendering scopes and what a draw binds of its own attachments: feedback through a copy
/// (bound as the attachment was), other mips in place, stencil-only writes, and the scope after a split loading what the
/// one before stored. Drawn with the engine's UI shaders and test modules written for the test, no compiled fixtures.
/// </summary>
[TestClass]
public class GraphicsContextScopeTests : GpuTest
{
	const int Size = 64;

	BackendDevice backend;
	ShaderLibrary library;
	ShaderDrawer drawer;

	[TestInitialize]
	public void CreateDrawer()
	{
		backend = new BackendDevice( Device );
		library = backend.Shaders;
		drawer = new ShaderDrawer( backend );
		if ( library.Load( "shaders/ui/ui_filter.shader" ) is null ) Missing.Content( "ui_filter isn't there" );
	}

	[TestCleanup]
	public void DestroyDrawer()
	{
		Device?.WaitIdle();
		drawer?.Dispose();
		backend?.Dispose();
	}

	/// <summary>
	/// The same attributes, readable while another texture was the target, are checked again once the texture they sample is
	/// bound as the target: the second draw reads a copy of it from before the draw, squaring what was there, as a draw first
	/// given them there does.
	/// </summary>
	[TestMethod]
	public void ASampledTextureBoundAsTheTargetIsCopiedForTheSameAttributes()
	{
		var list = Device.BeginCommandList( QueueType.Graphics, "Feedback after a rebind" );
		var context = new GraphicsContext( Device, drawer, list );
		var main = context.CreateTarget( Size, Size, Format.RGBA8Unorm, name: "Main" );
		var other = context.CreateTarget( Size, Size, Format.RGBA8Unorm, name: "Other" );
		context.SetTarget( main );
		context.Clear( new Vector4( 0.5f, 0.25f, 1, 1 ) );
		context.SetTarget( other );
		context.Clear( new Vector4( 1, 1, 1, 1 ) );

		var filter = library.Load( "shaders/ui/ui_filter.shader" );
		var feedback = Composite( main, 0, 0 );
		feedback.SetCombo( "D_BLENDMODE", 1 );
		// Twice: the second finds them readable with every layout as it stays, and keeps them so
		Assert.IsTrue( context.DrawQuad( filter, feedback, new Vector4( 0, 0, Size, Size ), 0xFFFFFFFF ) );
		Assert.IsTrue( context.DrawQuad( filter, feedback, new Vector4( 0, 0, Size, Size ), 0xFFFFFFFF ) );
		Assert.AreEqual( 0, context.ScratchTextures, "drawing another target samples main in place" );

		context.SetTarget( main );
		Assert.IsTrue( context.DrawQuad( filter, feedback, new Vector4( 0, 0, Size / 2, Size ), 0xFFFFFFFF ) );
		Assert.AreEqual( 1, context.ScratchTextures, "drawing main itself reads a copy" );
		Assert.AreEqual( main, (TextureHandle)feedback.Get( "Texture" ) );

		var pixels = Finish( context, main );
		var squared = Pixel( pixels, Size, 8, 8 );
		Assert.IsTrue( Math.Abs( squared.R - 64 ) <= 2 && Math.Abs( squared.G - 16 ) <= 2 && squared.B >= 253, $"the covered half gave {squared}" );
		Near( (128, 64, 255, 255), Pixel( pixels, Size, 48, 8 ), "the other half" );
		context.Release();
	}

	/// <summary>
	/// A draw sampling a view of the mip of its target it draws into reads a copy of that mip from before the draw, and its
	/// attributes name the view again after it; one sampling another mip of its target reads that mip in place, with no copy.
	/// </summary>
	[TestMethod]
	public void ADrawSamplingAMipOfItsTargetCopiesOnlyTheMipItDrawsInto()
	{
		var list = Device.BeginCommandList( QueueType.Graphics, "Feedback by mip" );
		var context = new GraphicsContext( Device, drawer, list );
		var main = context.CreateTarget( Size, Size, Format.RGBA8Unorm, mips: 2, name: "Main" );
		var half = context.CreateTarget( Size / 2, Size / 2, Format.RGBA8Unorm, name: "Half" );
		context.SetTarget( half );
		context.Clear( new Vector4( 0.5f, 0.5f, 0.5f, 1 ) );
		context.SetTarget( main );
		context.Clear( new Vector4( 0.5f, 0.25f, 1, 1 ) );
		context.CopyTexture( half, 0, 0, main, 1, 0 );
		var filter = library.Load( "shaders/ui/ui_filter.shader" );

		// Mip 1 over the left half: multiplied in place by the grey it holds
		var disjoint = Composite( main, 0, 0 );
		var mip1 = context.View( main, 1 );
		disjoint.Set( "Texture", mip1 );
		disjoint.SetCombo( "D_BLENDMODE", 1 );
		Assert.IsTrue( context.DrawQuad( filter, disjoint, new Vector4( 0, 0, Size / 2, Size ), 0xFFFFFFFF ) );
		Assert.AreEqual( 0, context.ScratchTextures, "another mip than the one drawn into is read in place" );
		Assert.AreEqual( mip1, (TextureViewHandle)disjoint.Get( "Texture" ) );

		// Mip 0 over the right half: squared, from a copy
		var overlapping = Composite( main, 0, 0 );
		var mip0 = context.View( main, 0 );
		overlapping.Set( "Texture", mip0 );
		overlapping.SetCombo( "D_BLENDMODE", 1 );
		Assert.IsTrue( context.DrawQuad( filter, overlapping, new Vector4( Size / 2, 0, Size / 2, Size ), 0xFFFFFFFF ) );
		Assert.AreEqual( 1, context.ScratchTextures, "the mip drawn into is read from a copy" );
		Assert.AreEqual( mip0, (TextureViewHandle)overlapping.Get( "Texture" ), "the attributes name the view again" );

		var pixels = Finish( context, main );
		var grey = Pixel( pixels, Size, 8, 8 );
		Assert.IsTrue( Math.Abs( grey.R - 64 ) <= 2 && Math.Abs( grey.G - 32 ) <= 2 && Math.Abs( grey.B - 128 ) <= 2, $"the left half, times mip 1, gave {grey}" );
		var squared = Pixel( pixels, Size, 48, 8 );
		Assert.IsTrue( Math.Abs( squared.R - 64 ) <= 2 && Math.Abs( squared.G - 16 ) <= 2 && squared.B >= 253, $"the right half, times mip 0, gave {squared}" );
		context.Release();
	}

	// Test modules drawing clip-space vertices with the render state and declarations given (the stencil test's: one reading
	// the depth it tests read-only, one writing stencil alone, one testing stencil alone)
	static string TestModule( string state, string pixel ) => "#include \"sbox/pass.slangh\"\nMode( Default );\n#include \"sbox/system.slangh\"\n"
		+ "struct VS_INPUT { float3 vPositionOs : POSITION < Semantic( PosXyz ); >; };\n"
		+ "struct PS_INPUT { float4 vPosition : SV_Position; };\n"
		+ "#if ( PROGRAM == VFX_PROGRAM_VS )\n[shader( \"vertex\" )] PS_INPUT MainVs( const VS_INPUT i ) { PS_INPUT o; o.vPosition = float4( i.vPositionOs.xy, 0.5, 1 ); return o; }\n#endif\n"
		+ "#if ( PROGRAM == VFX_PROGRAM_PS )\nRenderState( CullMode, NONE );\nRenderState( DepthWriteEnable, false );\n" + state
		+ "[shader( \"pixel\" )] float4 MainPs( PS_INPUT i ) : SV_Target0 { " + pixel + " }\n#endif\n";

	const string ReadsDepth = "RenderState( DepthEnable, true );\nRenderState( DepthFunc, ALWAYS );\nTexture2D g_tSceneDepth < Attribute( \"SceneDepth\" ); >;\n";
	const string WritesStencil = "RenderState( DepthEnable, false );\nRenderState( StencilEnable, true );\nRenderState( StencilRef, 5 );\n"
		+ "RenderState( StencilPassOp, REPLACE );\nRenderState( BackStencilPassOp, REPLACE );\nRenderState( StencilFunc, ALWAYS );\nRenderState( BackStencilFunc, ALWAYS );\n";
	const string TestsStencil = "RenderState( DepthEnable, false );\nRenderState( StencilEnable, true );\nRenderState( StencilRef, 5 );\n"
		+ "RenderState( StencilFunc, EQUAL );\nRenderState( BackStencilFunc, EQUAL );\n";

	/// <summary>
	/// A draw writing stencil alone (no depth test or write) after one that samples the depth it tests read-only gets the
	/// depth/stencil attachment writable: the read-only scope ends, the stencil it writes over the left half is 5, and a
	/// draw testing for 5 after it covers that half alone.
	/// </summary>
	[TestMethod]
	public void AStencilOnlyDrawAfterASampledReadOnlyDepthWritesStencil()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-stencil-scope-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		try
		{
			File.WriteAllText( Path.Combine( folder, "shaders", "reads_depth_test.shader" ), TestModule( ReadsDepth, "return float4( g_tSceneDepth.Load( int3( i.vPosition.xy, 0 ) ).r, 0, 0, 1 );" ) );
			File.WriteAllText( Path.Combine( folder, "shaders", "writes_stencil_test.shader" ), TestModule( WritesStencil, "return float4( 0, 0, 1, 1 );" ) );
			File.WriteAllText( Path.Combine( folder, "shaders", "tests_stencil_test.shader" ), TestModule( TestsStencil, "return float4( 0, 1, 0, 1 );" ) );
			using var own = new BackendDevice( Device );
			own.Passes.CacheFolder = Path.Combine( folder, "cache" );
			own.Passes.UseOffline = false;
			own.Content.Add( folder );
			using var stencilDrawer = new ShaderDrawer( own );
			var reads = own.Shaders.Load( "shaders/reads_depth_test.shader" );
			var writes = own.Shaders.Load( "shaders/writes_stencil_test.shader" );
			var tests = own.Shaders.Load( "shaders/tests_stencil_test.shader" );
			Assert.IsTrue( reads is not null && writes is not null && tests is not null, "the test modules load" );

			var list = Device.BeginCommandList( QueueType.Graphics, "Stencil after read-only depth" );
			var context = new GraphicsContext( Device, stencilDrawer, list );
			var color = context.CreateTarget( Size, Size, Format.RGBA8Unorm, name: "Colour" );
			var depth = Device.CreateTexture( TextureInfo.RenderTarget( Size, Size, Format.D32FloatS8Uint, name: "Depth" ) );
			list.Barrier( TextureBarrier.Transition( depth, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.None, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
			list.ClearTexture( depth, depth: 0.25f, stencil: 0 );
			context.Track( depth, ImageLayout.CopyDestination );
			context.SetTarget( color, depth );
			context.Clear( new Vector4( 0, 0, 0, 1 ) );

			static EngineVertex V( float x, float y ) => new() { Position = new( x, y, 0.5f ), Color = 0xFFFFFFFF };
			EngineVertex[] whole = [V( -1, -1 ), V( 1, -1 ), V( -1, 1 ), V( 1, 1 )];
			EngineVertex[] left = [V( -1, -1 ), V( 0, -1 ), V( -1, 1 ), V( 0, 1 )];
			var sampled = new ShaderAttributes();
			sampled.Set( "SceneDepth", depth );
			Assert.IsTrue( context.DrawVertices( reads, sampled, System.Runtime.InteropServices.MemoryMarshal.AsBytes( whole.AsSpan() ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ), "the depth is sampled read-only" );
			Assert.AreEqual( ImageLayout.DepthReadOnly, context.LayoutOf( depth ) );
			var barriers = list.BarrierDetail.Images;
			Assert.IsTrue( context.DrawVertices( writes, new ShaderAttributes(), System.Runtime.InteropServices.MemoryMarshal.AsBytes( left.AsSpan() ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ), "stencil is written" );
			Assert.AreEqual( ImageLayout.DepthTarget, context.LayoutOf( depth ), "writing stencil alone takes the depth writable" );
			Assert.IsFalse( context.LastDrawUsesDepth, "a stencil-only draw neither tests nor writes depth" );
			Assert.AreEqual( 2, list.BarrierDetail.Images - barriers, "the depth moves to written, and the colour, staying a target, waits for the read-only scope's store" );
			Assert.IsTrue( context.DrawVertices( tests, new ShaderAttributes(), System.Runtime.InteropServices.MemoryMarshal.AsBytes( whole.AsSpan() ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ), "stencil is tested" );

			var pixels = Finish( context, color );
			Near( (0, 255, 0, 255), Pixel( pixels, Size, 16, 32 ), "where stencil was written to 5" );
			Near( (64, 0, 0, 255), Pixel( pixels, Size, 48, 32 ), "the sampled depth, where stencil stayed 0" );
			Device.Destroy( depth );
			context.Release();
		}
		finally
		{
			DeleteFolder( folder );
		}
	}

	/// <summary>
	/// A scope split because a draw samples another mip of the target loads the colour the scope before stored: the colour
	/// waits for that scope in the layout it stays in (mip 0), beside mip 1's move to readable, two image barriers where the
	/// move alone was one. Synchronization validation, where it's installed, has nothing to say about the load.
	/// </summary>
	[TestMethod]
	public void ASplitScopeLoadsTheColourAfterTheScopeBefore()
	{
		var list = Device.BeginCommandList( QueueType.Graphics, "Split scope" );
		var context = new GraphicsContext( Device, drawer, list );
		var main = context.CreateTarget( Size, Size, Format.RGBA8Unorm, mips: 2, name: "Main" );
		var source = context.CreateTarget( 4, 4, Format.RGBA8Unorm, name: "Source" );
		context.SetTarget( source );
		context.Clear( new Vector4( 1, 1, 1, 1 ) );
		context.SetTarget( main );
		context.Clear( new Vector4( 0.5f, 0.25f, 1, 1 ) );
		var filter = library.Load( "shaders/ui/ui_filter.shader" );
		var plain = Composite( source, 0, 0 );
		plain.SetCombo( "D_BLENDMODE", 1 );
		Assert.IsTrue( context.DrawQuad( filter, plain, new Vector4( 0, 0, Size, Size ), 0xFFFFFFFF ) );

		var barriers = list.BarrierDetail.Images;
		var mip1 = Composite( main, 0, 0 );
		mip1.Set( "Texture", context.View( main, 1 ) );
		mip1.SetCombo( "D_BLENDMODE", 1 );
		Assert.IsTrue( context.DrawQuad( filter, mip1, new Vector4( 0, 0, Size / 2, Size ), 0xFFFFFFFF ) );
		Assert.AreEqual( 2, list.BarrierDetail.Images - barriers, "mip 1 readable, and mip 0 after the scope before" );
		Finish( context, main );
		context.Release();
	}

	/// <summary>
	/// A pixel shader's storage image of another mip of its target (mip 1, written while mip 0 is drawn into) is in General
	/// for the draw, as its descriptor has it, and holds what the draw wrote; one of the mip drawn into is refused before
	/// anything's recorded, not swapped for a copy that can't be written. Validation, where it's installed, checks the
	/// storage image's layout.
	/// </summary>
	[TestMethod]
	public void StorageImagesOfTheTargetAreWrittenInPlaceOrRefused()
	{
		const string writes = "RWTexture2D<float4> g_tOut < Attribute( \"Out\" ); >;\n";
		WithModules( [("writes_mip_test", TestModule( writes, "g_tOut[int2( i.vPosition.xy ) / 2] = float4( 0, 1, 0, 1 ); return float4( 1, 0, 0, 1 );" ))], ( list, context, shaders ) =>
		{
			var main = context.CreateTarget( Size, Size, Format.RGBA8Unorm, mips: 2, name: "Main" );
			context.SetTarget( main );
			context.Clear( new Vector4( 0, 0, 0, 1 ) );
			var overlapping = new ShaderAttributes();
			overlapping.Set( "Out", context.View( main, 0 ) );
			Assert.ThrowsException<InvalidOperationException>( () => context.DrawVertices( shaders[0], overlapping, Quad( -1, 1 ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ), "writing the mip drawn into" );

			var disjoint = new ShaderAttributes();
			disjoint.Set( "Out", context.View( main, 1 ) );
			Assert.IsTrue( context.DrawVertices( shaders[0], disjoint, Quad( -1, 1 ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ) );
			var mip = Device.CreateBuffer( new BufferInfo { Size = Size * Size, Memory = MemoryLocation.Readback, Name = "Mip 1" } );
			context.CopyToBuffer( main, mip, 1 );
			var pixels = Finish( context, main );
			Near( (255, 0, 0, 255), Pixel( pixels, Size, 8, 8 ), "mip 0, drawn into" );
			Near( (0, 255, 0, 255), Pixel( Device.Map( mip ).ToArray(), Size / 2, 8, 8 ), "mip 1, written as storage" );
			Device.Destroy( mip );
		} );
	}

	/// <summary>
	/// A draw sampling its own target reads a copy that binds as the target did: bound whole, the copy has every mip (a
	/// load of mip 1 reads mip 1's colour, not nothing); through a mip 0 view of an sRGB-capable format, the copy's mip 0
	/// view, linear as the view was (an sRGB read of the bare copy would read 0.5 as 0.21).
	/// </summary>
	[TestMethod]
	public void ATargetCopyBindsAsTheTargetDid()
	{
		const string whole = "Texture2D g_tColor < Attribute( \"Color\" ); >;\n";
		const string srgb = "Texture2D g_tColor < Attribute( \"Color\" ); SrgbRead( true ); >;\n";
		WithModules( [("loads_mip1_test", TestModule( whole, "return g_tColor.Load( int3( int2( i.vPosition.xy ) / 2, 1 ) );" )), ("loads_srgb_test", TestModule( srgb, "return g_tColor.Load( int3( int2( i.vPosition.xy ), 0 ) );" ))], ( list, context, shaders ) =>
		{
			var main = context.CreateTarget( Size, Size, Format.RGBA8Unorm, mips: 2, name: "Main" );
			var half = context.CreateTarget( Size / 2, Size / 2, Format.RGBA8Unorm, name: "Half" );
			context.SetTarget( half );
			context.Clear( new Vector4( 0, 1, 0, 1 ) );
			context.SetTarget( main );
			context.Clear( new Vector4( 0.5f, 0.5f, 0.5f, 1 ) );
			context.CopyTexture( half, 0, 0, main, 1, 0 );

			var bound = new ShaderAttributes();
			bound.Set( "Color", main );
			Assert.IsTrue( context.DrawVertices( shaders[0], bound, Quad( -1, 0 ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ) );
			Assert.AreEqual( main, (TextureHandle)bound.Get( "Color" ) );
			var view = new ShaderAttributes();
			var mip0 = context.View( main, 0 );
			view.Set( "Color", mip0 );
			Assert.IsTrue( context.DrawVertices( shaders[1], view, Quad( 0, 1 ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ) );
			Assert.AreEqual( mip0, (TextureViewHandle)view.Get( "Color" ) );

			var pixels = Finish( context, main );
			Near( (128, 128, 128, 255), Pixel( pixels, Size, 48, 8 ), "mip 0 of the copy through a linear view, over the right half" );
			Near( (0, 255, 0, 255), Pixel( pixels, Size, 8, 8 ), "mip 1 of the copy, loaded over the left half" );
		} );
	}

	const string SampledColor = "Texture2D g_tColor < Attribute( \"Color\" ); >;\n";
	const string StorageColor = "RWTexture2D<float4> g_tColor < Attribute( \"Color\" ); >;\n";

	/// <summary>
	/// The same attributes, found readable for a shader that samples a texture, are looked at again for a shader that binds
	/// the same name as a storage image: the texture goes to General for it, as its descriptor has it, and takes its writes.
	/// </summary>
	[TestMethod]
	public void AShaderBindingTheSameNameAsStorageMovesItToGeneral()
	{
		WithModules( [("samples_color_test", TestModule( SampledColor, "return g_tColor.Load( int3( int2( i.vPosition.xy ), 0 ) );" )), ("writes_color_test", TestModule( StorageColor, "g_tColor[int2( i.vPosition.xy )] = float4( 0, 1, 0, 1 ); return float4( 1, 0, 0, 1 );" ))], ( list, context, shaders ) =>
		{
			var main = context.CreateTarget( Size, Size, Format.RGBA8Unorm, name: "Main" );
			var color = context.CreateTarget( Size, Size, Format.RGBA8Unorm, name: "Colour" );
			context.SetTarget( color );
			context.Clear( new Vector4( 0, 0, 1, 1 ) );
			context.SetTarget( main );
			var attributes = new ShaderAttributes();
			attributes.Set( "Color", color );
			Assert.IsTrue( context.DrawVertices( shaders[0], attributes, Quad( -1, 1 ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ) );
			Assert.IsTrue( context.DrawVertices( shaders[0], attributes, Quad( -1, 1 ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ) );
			Assert.AreEqual( ImageLayout.ShaderRead, context.LayoutOf( color ), "sampled" );

			Assert.IsTrue( context.DrawVertices( shaders[1], attributes, Quad( -1, 1 ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ) );
			Assert.AreEqual( ImageLayout.General, context.LayoutOf( color ), "written as a storage image by the other shader" );
			Near( (0, 255, 0, 255), Pixel( Finish( context, color ), Size, 8, 8 ), "what the storage writes left" );
		} );
	}

	/// <summary>
	/// A draw reading through a storage image what the draw before it wrote there waits for that write: for an ordinary
	/// texture the scope ends and the texture is ordered after the write in the layout it stays in (with the colour after
	/// the scope); for a storage mip of the target, the next draw's scope starts after the last one's, the mip back in
	/// ColorTarget and out again. Each reads the first draw's green.
	/// </summary>
	[TestMethod]
	public void AStorageImageWrittenByOneDrawIsReadByTheNext()
	{
		const string target = "RWTexture2D<float4> g_tOut < Attribute( \"Out\" ); >;\n";
		WithModules( [("writes_color_test", TestModule( StorageColor, "g_tColor[int2( i.vPosition.xy )] = float4( 0, 1, 0, 1 ); return float4( 1, 0, 0, 1 );" )),
			("reads_color_test", TestModule( StorageColor, "return g_tColor[int2( i.vPosition.xy )];" )),
			("writes_mip_test", TestModule( target, "g_tOut[int2( i.vPosition.xy ) / 2] = float4( 0, 1, 0, 1 ); return float4( 1, 0, 0, 1 );" )),
			("reads_mip_test", TestModule( target, "return g_tOut[int2( i.vPosition.xy ) / 2];" ))], ( list, context, shaders ) =>
		{
			var main = context.CreateTarget( Size, Size, Format.RGBA8Unorm, mips: 2, name: "Main" );
			var color = context.CreateTarget( Size, Size, Format.RGBA8Unorm, name: "Colour" );
			context.SetTarget( color );
			context.Clear( new Vector4( 0, 0, 1, 1 ) );
			context.SetTarget( main );
			context.Clear( new Vector4( 0, 0, 0, 1 ) );
			var attributes = new ShaderAttributes();
			attributes.Set( "Color", color );
			Assert.IsTrue( context.DrawVertices( shaders[0], attributes, Quad( -1, 0 ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ) );
			var barriers = list.BarrierDetail.Images;
			Assert.IsTrue( context.DrawVertices( shaders[1], attributes, Quad( -1, 0 ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ) );
			Assert.AreEqual( 2, list.BarrierDetail.Images - barriers, "the storage image after its write, and the colour after the scope" );

			var mip1 = new ShaderAttributes();
			mip1.Set( "Out", context.View( main, 1 ) );
			Assert.IsTrue( context.DrawVertices( shaders[2], mip1, Quad( 0, 1 ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ) );
			barriers = list.BarrierDetail.Images;
			Assert.IsTrue( context.DrawVertices( shaders[3], mip1, Quad( 0, 1 ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ) );
			Assert.AreEqual( 2, list.BarrierDetail.Images - barriers, "mip 1 after the scope that wrote it, and mip 0 after its store" );

			var pixels = Finish( context, main );
			Near( (0, 255, 0, 255), Pixel( pixels, Size, 8, 8 ), "the left half, read from the storage image written before" );
			Near( (0, 255, 0, 255), Pixel( pixels, Size, 48, 8 ), "the right half, read from the mip written before" );
		} );
	}

	/// <summary>
	/// What a draw reaches of each texture is gathered by mip before any layout's chosen. One mip bound both sampled and as a
	/// storage image (of the target, or of another texture, or within a whole texture's binding) is refused before anything's
	/// recorded; mip 0 of a texture sampled and its mip 1 written keep their own layouts: the texture in General with mip 0
	/// readable, each mip moved once (two image barriers, beside the target's), and mip 1 holding what was sampled.
	/// </summary>
	[TestMethod]
	public void SampledAndStorageBindingsOfATextureAreGatheredByMip()
	{
		const string mixed = "Texture2D g_tColor < Attribute( \"Color\" ); >;\nRWTexture2D<float4> g_tOut < Attribute( \"Out\" ); >;\n";
		WithModules( [("mixed_test", TestModule( mixed, "float4 c = g_tColor.Load( int3( int2( i.vPosition.xy ), 0 ) ); g_tOut[int2( i.vPosition.xy ) / 2] = c; return c;" ))], ( list, context, shaders ) =>
		{
			var main = context.CreateTarget( Size, Size, Format.RGBA8Unorm, mips: 2, name: "Main" );
			var other = context.CreateTarget( Size, Size, Format.RGBA8Unorm, mips: 2, name: "Other" );
			context.SetTarget( other );
			context.Clear( new Vector4( 0.5f, 0.5f, 0.5f, 1 ) );
			context.SetTarget( main );
			context.Clear( new Vector4( 0, 0, 0, 1 ) );

			void Refused( TextureHandle texture, bool whole, string what )
			{
				var attributes = new ShaderAttributes();
				if ( whole ) attributes.Set( "Color", texture );
				else attributes.Set( "Color", context.View( texture, 1 ) );
				attributes.Set( "Out", context.View( texture, 1 ) );
				Assert.ThrowsException<InvalidOperationException>( () => context.DrawVertices( shaders[0], attributes, Quad( -1, 1 ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ), what );
			}

			Refused( main, false, "the target's mip 1, sampled and written" );
			Refused( other, false, "another texture's mip 1, sampled and written" );
			Refused( other, true, "another texture sampled whole and its mip 1 written" );

			var disjoint = new ShaderAttributes();
			disjoint.Set( "Color", context.View( other, 0 ) );
			disjoint.Set( "Out", context.View( other, 1 ) );
			var barriers = list.BarrierDetail.Images;
			Assert.IsTrue( context.DrawVertices( shaders[0], disjoint, Quad( -1, 1 ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip ) );
			Assert.AreEqual( 3, list.BarrierDetail.Images - barriers, "mip 0 to ShaderRead and mip 1 to General, each once, and the target" );
			Assert.AreEqual( ImageLayout.General, context.LayoutOf( other ) );

			var mip = Device.CreateBuffer( new BufferInfo { Size = Size * Size, Memory = MemoryLocation.Readback, Name = "Mip 1" } );
			context.CopyToBuffer( other, mip, 1 );
			var pixels = Finish( context, main );
			Near( (128, 128, 128, 255), Pixel( pixels, Size, 8, 8 ), "mip 0 sampled" );
			Near( (128, 128, 128, 255), Pixel( Device.Map( mip ).ToArray(), Size / 2, 8, 8 ), "mip 1 written with it" );
			Device.Destroy( mip );
		} );
	}

	// A test's folder, gone: the module cache can still be writing a file into it as the backend goes, so a few tries
	static void DeleteFolder( string folder )
	{
		for ( int attempt = 0; ; attempt++ )
		{
			try
			{
				if ( Directory.Exists( folder ) ) Directory.Delete( folder, true );
				return;
			}
			catch ( IOException ) when ( attempt < 10 )
			{
				System.Threading.Thread.Sleep( 100 );
			}
		}
	}

	// A clip-space quad from x0 to x1, top to bottom
	static ReadOnlySpan<byte> Quad( float x0, float x1 )
	{
		static EngineVertex V( float x, float y ) => new() { Position = new( x, y, 0.5f ), Color = 0xFFFFFFFF };
		EngineVertex[] quad = [V( x0, -1 ), V( x1, -1 ), V( x0, 1 ), V( x1, 1 )];
		return System.Runtime.InteropServices.MemoryMarshal.AsBytes( quad.AsSpan() );
	}

	// A backend of its own reading the test modules given (written to a folder of their own), and a context over its drawer
	void WithModules( (string Name, string Source)[] modules, Action<CommandList, GraphicsContext, ShaderFile[]> body )
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-context-modules-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		try
		{
			foreach ( var (name, source) in modules ) File.WriteAllText( Path.Combine( folder, "shaders", name + ".shader" ), source );
			using var own = new BackendDevice( Device );
			own.Passes.CacheFolder = Path.Combine( folder, "cache" );
			own.Passes.UseOffline = false;
			own.Content.Add( folder );
			using var ownDrawer = new ShaderDrawer( own );
			var shaders = modules.Select( m => own.Shaders.Load( $"shaders/{m.Name}.shader" ) ).ToArray();
			Assert.IsTrue( shaders.All( s => s is not null ), "the test modules load" );
			var list = Device.BeginCommandList( QueueType.Graphics, "Test modules" );
			var context = new GraphicsContext( Device, ownDrawer, list );
			body( list, context, shaders );
			Device.WaitIdle();
			context.Release();
		}
		finally
		{
			DeleteFolder( folder );
		}
	}

	byte[] Finish( GraphicsContext context, TextureHandle target )
	{
		var readback = Device.CreateBuffer( new BufferInfo { Size = Size * Size * 4, Memory = MemoryLocation.Readback, Name = "Readback" } );
		context.CopyToBuffer( target, readback );
		Device.Wait( Device.Submit( context.List ) );
		return Device.Map( readback ).ToArray();
	}
}
