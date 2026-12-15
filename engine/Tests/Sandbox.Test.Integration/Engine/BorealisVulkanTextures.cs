using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace EngineTests;

/// <summary>
/// Engine textures' copies on a Borealis.Vulkan device (<see cref="BorealisVulkanRenderBackend"/>): made from the pixels a texture
/// was made with, by recorded writes rather than ones that wait, and kept current when the texture is updated.
/// </summary>
[TestClass]
public class BorealisVulkanTexturesTest
{
	static void RequireVulkan()
	{
		TestGraphics.Require();
	}

	static byte[] Pixels( int width, int height, Func<int, int, Color32> color )
	{
		var pixels = new Color32[width * height];
		for ( int y = 0; y < height; y++ )
			for ( int x = 0; x < width; x++ ) pixels[y * width + x] = color( x, y );

		return MemoryMarshal.AsBytes( pixels.AsSpan() ).ToArray();
	}

	/// <summary>
	/// A copy is made from the texture's own pixels with a recorded write, and an update of part of the texture lands in
	/// the copy without dropping it or reading Source 2's pixels back.
	/// </summary>
	[TestMethod]
	public void UpdatesLandInTheCopy()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 32;
		using var texture = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( Pixels( size, size, ( x, y ) => new Color32( (byte)x, (byte)y, 0, 255 ) ) ).Finish();

		var before = borealis.ReadPixels( texture );
		Assert.AreEqual( new Color32( 5, 7, 0, 255 ), before[7 * size + 5], "the copy has the texture's pixels" );
		Assert.IsTrue( borealis.TextureUploads > 0, "the copy was written by a recorded upload" );

		// A red square in the middle, on Source 2 and in the copy
		texture.Update( Pixels( 8, 8, ( _, _ ) => new Color32( 255, 0, 0, 255 ) ), 12, 12, 8, 8 );
		var after = borealis.ReadPixels( texture );

		Assert.AreEqual( new Color32( 255, 0, 0, 255 ), after[16 * size + 16], "the update landed in the copy" );
		Assert.AreEqual( new Color32( 5, 7, 0, 255 ), after[7 * size + 5], "outside the update, the copy is as it was" );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A texture updated before the device has a copy of it (a game's screen painted once, then first drawn) gets its copy
	/// then, from the pixels it was made with, with the update over them: the engine forgets those pixels once it's
	/// updated, and Source 2's empty device has nothing to read back.
	/// </summary>
	[TestMethod]
	public void UpdatesBeforeTheCopyIsMadeAreKept()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 16;
		using var texture = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( Pixels( size, size, ( x, y ) => new Color32( (byte)x, (byte)y, 0, 255 ) ) ).Finish();
		texture.Update( Pixels( 4, 4, ( _, _ ) => new Color32( 0, 255, 0, 255 ) ), 4, 4, 4, 4 );

		var pixels = borealis.ReadPixels( texture );
		Assert.AreEqual( new Color32( 0, 255, 0, 255 ), pixels[5 * size + 5], "the update is in the copy" );
		Assert.AreEqual( new Color32( 12, 1, 0, 255 ), pixels[1 * size + 12], "outside it, the pixels the texture was made with" );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A placeholder drawn before what replaces it arrives (an avatar: a 1x1 texture until Steam's pixels are copied in with
	/// <see cref="Texture.CopyFrom"/>) has the replacement's pixels in its copy afterwards, not the placeholder's.
	/// </summary>
	[TestMethod]
	public void ReplacedTexturesGetANewCopy()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		using var placeholder = Texture.Create( 1, 1 ).WithData( new byte[4] ).Finish();
		Assert.AreEqual( new Color32( 0, 0, 0, 0 ), borealis.ReadPixels( placeholder )[0], "the placeholder's copy" );

		const int size = 4;
		using ( var loaded = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( Pixels( size, size, ( _, _ ) => new Color32( 255, 0, 0, 255 ) ) ).Finish() )
		{
			placeholder.CopyFrom( loaded );
		}

		var pixels = borealis.ReadPixels( placeholder );
		Assert.AreEqual( size * size, pixels.Length, "the copy is the replacement's size" );
		Assert.AreEqual( new Color32( 255, 0, 0, 255 ), pixels[2 * size + 1], "and has its pixels" );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A texture array made empty and filled a layer at a time (<see cref="Texture.Update3D"/>, Rubble's voxel atlas) has a
	/// copy here that's an array of every layer, each with what was written to it; and a draw's attributes read a named one
	/// (its name is no file) as that copy. The copy was a 2D texture that kept no layer past the first.
	/// </summary>
	[TestMethod]
	public unsafe void ArrayLayersUpdatedOneAtATimeAreKept()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		var host = Borealis.RenderHost.Current;
		RenderBackend.SetDefault( borealis );
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			const int size = 4, layers = 3;
			using var texture = Texture.CreateArray( size, size, layers ).WithName( "test_atlas" ).Finish();
			for ( int layer = 0; layer < layers; layer++ )
			{
				var red = (byte)(80 * (layer + 1));
				texture.Update3D( Pixels( size, size, ( _, _ ) => new Color32( red, 0, 0, 255 ) ), 0, 0, layer, size, size, 1 );
			}

			for ( int layer = 0; layer < layers; layer++ )
			{
				var pixels = new byte[size * size * 4];
				fixed ( byte* data = pixels )
				{
					Assert.IsTrue( borealis.ReadPixels( texture, new NativeRect( 0, 0, size, size ), layer, 0, new NativeRect( 0, 0, size, size ), (IntPtr)data, ImageFormat.RGBA8888, size * 4 ), $"layer {layer} reads back" );
				}

				Assert.AreEqual( 80 * (layer + 1), pixels[0], $"layer {layer} has what was written to it" );
			}

			var mirrored = Sandbox.Rendering.Bridge.MirrorContent.Texture( texture );
			Assert.IsNotNull( mirrored, "the mirror has the engine's copy" );
			Assert.IsTrue( mirrored.IsArray, "as an array" );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A scene object's attributes as Borealis draws read them (<see cref="Sandbox.Rendering.Bridge.MirrorContent.ObjectParameters"/>)
	/// carry its buffers, as the engine buffer's copy on the device: a package shader's per-instance data (gamma's
	/// <c>ZoneInstances</c>). The wrapper borrows the copy, so disposing it leaves the buffer to the engine's.
	/// </summary>
	[TestMethod]
	public void ObjectAttributesCarryBuffers()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		var host = Borealis.RenderHost.Current;
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			using var buffer = new GpuBuffer<uint>( 4 );
			buffer.SetData( new uint[] { 1, 2, 3, 4 } );

			var attributes = new RenderAttributes();
			attributes.KeepManagedCopy();
			attributes.Set( "ZoneInstances", buffer );
			attributes.Set( "ZoneCut", 1.0f );

			var parameters = (Borealis.Backend.BackendParameters)Sandbox.Rendering.Bridge.MirrorContent.ObjectParameters( attributes );
			var bound = parameters.Get( new StringToken( "ZoneInstances" ) ) as Borealis.GpuBuffer;
			Assert.IsNotNull( bound, "the buffer reaches the draws' attributes" );
			Assert.IsTrue( Borealis.Backend.BackendDevice.Binds( bound, borealis.BufferOf( buffer ) ), "as the engine buffer's copy on the device" );
			Assert.AreEqual( 1.0f, parameters.Get( new StringToken( "ZoneCut" ) ) );

			bound.Dispose();
			var read = new uint[4];
			buffer.GetData( read, 0, 4 );
			CollectionAssert.AreEqual( new uint[] { 1, 2, 3, 4 }, read, "the engine's buffer outlives the wrapper" );

			// The engine's buffer disposed while the attributes still hold it: converted again, they no longer bind its copy
			var disposed = new GpuBuffer<uint>( 4 );
			disposed.SetData( new uint[] { 5, 6, 7, 8 } );
			attributes.Set( "ZoneInstances", disposed );
			var before = (Borealis.Backend.BackendParameters)Sandbox.Rendering.Bridge.MirrorContent.ObjectParameters( attributes );
			var held = before.Get( new StringToken( "ZoneInstances" ) );
			Assert.IsNotNull( held, "bound while the buffer lives" );
			disposed.Dispose();
			var after = (Borealis.Backend.BackendParameters)Sandbox.Rendering.Bridge.MirrorContent.ObjectParameters( attributes );
			Assert.AreNotSame( held, after.Get( new StringToken( "ZoneInstances" ) ), "the disposed buffer's copy isn't bound any more" );
			Assert.AreEqual( 1.0f, after.Get( new StringToken( "ZoneCut" ) ), "and the rest still is" );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A set of attributes converted for draws (<see cref="Sandbox.Rendering.Bridge.MirrorContent.ObjectParameters"/>, which game
	/// draws and scene objects use) holding a render target a view draws into: when another view's capture replaces what the
	/// texture is on the device (<see cref="Texture.ViewDraws"/>), the same set, unchanged, binds the new capture.
	/// </summary>
	[TestMethod]
	public void ObjectAttributesFollowAViewsNewCapture()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		var host = Borealis.RenderHost.Current;
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		var desc = new Borealis.TextureDesc { Width = 4, Height = 4, Depth = 1, Format = Borealis.TextureFormat.RGBA8888, Samples = 1, Mips = 1, RenderTarget = true };
		using var first = borealis.Services.CreateTexture( desc, "first capture" );
		using var second = borealis.Services.CreateTexture( desc, "second capture" );
		try
		{
			using var target = Texture.CreateRenderTarget().WithSize( 4, 4 ).WithFormat( ImageFormat.RGBA8888 ).Create( "view's target" );
			var attributes = new RenderAttributes();
			attributes.KeepManagedCopy();
			attributes.Set( "ViewTexture", target );

			Sandbox.Rendering.Bridge.MirrorContent.SetCapture( target, first );
			var parameters = (Borealis.Backend.BackendParameters)Sandbox.Rendering.Bridge.MirrorContent.ObjectParameters( attributes );
			Assert.AreSame( first, parameters.Get( new StringToken( "ViewTexture" ) ), "the set binds the view's capture" );

			var viewDraws = Texture.ViewDraws;
			Sandbox.Rendering.Bridge.MirrorContent.SetCapture( target, second );
			Assert.AreNotEqual( viewDraws, Texture.ViewDraws, "the capture replaced the backing" );
			var again = (Borealis.Backend.BackendParameters)Sandbox.Rendering.Bridge.MirrorContent.ObjectParameters( attributes );
			Assert.AreSame( parameters, again, "the set, unchanged, is the same parameters" );
			Assert.AreSame( second, again.Get( new StringToken( "ViewTexture" ) ), "which bind the new capture" );

			// A name that held a number, given the texture: the same shape, and still followed
			var named = new RenderAttributes();
			named.KeepManagedCopy();
			named.Set( "ViewTexture", 1.0f );
			Sandbox.Rendering.Bridge.MirrorContent.ObjectParameters( named );
			named.Set( "ViewTexture", target );
			var withTexture = (Borealis.Backend.BackendParameters)Sandbox.Rendering.Bridge.MirrorContent.ObjectParameters( named );
			Assert.AreSame( second, withTexture.Get( new StringToken( "ViewTexture" ) ), "a number replaced by the texture binds its capture" );
			Sandbox.Rendering.Bridge.MirrorContent.SetCapture( target, first );
			withTexture = (Borealis.Backend.BackendParameters)Sandbox.Rendering.Bridge.MirrorContent.ObjectParameters( named );
			Assert.AreSame( first, withTexture.Get( new StringToken( "ViewTexture" ) ), "and follows the next capture" );
			Sandbox.Rendering.Bridge.MirrorContent.ReleaseCapture( target );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// <see cref="Texture.Clear"/> clears the device's copy too: one already made is cleared in place, and a render target
	/// whose copy isn't made yet starts with the colour it was last cleared to, not the one it was made with.
	/// </summary>
	[TestMethod]
	public void ClearsLandInTheCopy()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 16;
		using var image = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( Pixels( size, size, ( x, y ) => new Color32( (byte)x, (byte)y, 0, 255 ) ) ).Finish();
		Assert.AreEqual( new Color32( 5, 7, 0, 255 ), borealis.ReadPixels( image )[7 * size + 5], "the copy has the texture's pixels" );

		image.Clear( Color.Blue );
		Assert.AreEqual( new Color32( 0, 0, 255, 255 ), borealis.ReadPixels( image )[7 * size + 5], "the copy was cleared" );

		using var target = Texture.CreateRenderTarget().WithSize( size, size ).WithFormat( ImageFormat.RGBA8888 ).WithInitialColor( Color.Red ).Create();
		target.Clear( Color.Green );
		Assert.AreEqual( new Color32( 0, 255, 0, 255 ), borealis.ReadPixels( target )[3 * size + 3], "a copy made after the clear has its colour" );

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// What draws on a Borealis frame through the engine (custom objects, camera stages) get of the view: its lookup tables,
	/// as Borealis's own draws have them. Without the BRDF lookup a forward shader drawn that way (Mow the Lawn's terrain)
	/// has no environment reflection.
	/// </summary>
	[TestMethod]
	public void FrameDrawsGetTheViewsLookupTables()
	{
		RequireVulkan();

		var attributes = RenderAttributes.CreateManaged();
		BorealisVulkanFrame.SetViewTextures( attributes );

		foreach ( var name in new[] { "BRDFLookup", "BlueNoise", "LtcAmplitudeLookup", "LtcMatrixLookup" } )
		{
			Assert.IsTrue( attributes.GetTexture( name ) is { IsValid: true } texture && !texture.IsError, name );
		}
	}

	/// <summary>
	/// A material made in code from a shader (<see cref="Material.Create(string, string, bool)"/>: WildRoute's sky) draws
	/// on Borealis.Vulkan with that shader, not with BackendDevice's one-colour material, which its <c>CreateMaterial( string,
	/// Color )</c> made when the shader's path bound to it as a colour.
	/// </summary>
	[TestMethod]
	public void MaterialsMadeFromAShaderDrawThatShader()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			var material = Material.Create( "borealis_made_from_sky", "shaders/sky.shader" );
			var converted = Sandbox.Rendering.Bridge.MirrorContent.Material( material ) as Borealis.Backend.BackendMaterial;
			Assert.IsNotNull( converted?.Shader );
			StringAssert.Contains( converted.Shader.Name.Replace( '\\', '/' ), "/sky.shader" );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	sealed class DeviceHost( Borealis.GpuDevice device ) : Borealis.RenderHost
	{
		public override Borealis.GpuDevice Device => device;
	}

	/// <summary>
	/// A render target a child view drew into a texture of Borealis's (a mirror's <c>DrawReflection</c> in GAMMA, which a
	/// command list's quad then samples): what the engine's draws and copies read for it is that texture, as the scene's own
	/// draws read it, not the engine's copy nothing drew into. Once the engine writes the target itself, its copy is read again.
	/// </summary>
	[TestMethod]
	public void TargetsAViewDrewAreReadFromWhatItDrew()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		var host = Borealis.RenderHost.Current;
		var renderedInto = BorealisVulkanRenderBackend.RenderedInto;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		BorealisVulkanRenderBackend.RenderedInto = Sandbox.Rendering.Bridge.MirrorContent.RenderedInto;
		try
		{
			const int size = 16;

			// A pooled target, as a command list's GetRenderTarget makes one (with UAV binding), and what a view drew for it
			using var target = Texture.CreateRenderTarget().WithSize( size, size ).WithFormat( ImageFormat.RGBA8888 ).WithUAVBinding().Create();
			using var plain = Texture.CreateRenderTarget().WithSize( size, size ).WithFormat( ImageFormat.RGBA8888 ).Create();
			using var drawn = borealis.Services.CreateTexture( Borealis.TextureDesc.Target( size, size, Borealis.TextureFormat.RGBA8888 ), "view" );
			borealis.Services.Clear( drawn, Color.Green );

			Sandbox.Rendering.Bridge.MirrorContent.SetCapture( target, drawn );
			Assert.AreEqual( drawn.BindlessIndex, borealis.TextureIndex( target ), "a draw reads what the view drew" );
			Assert.AreSame( drawn, Sandbox.Rendering.Bridge.MirrorContent.Texture( target ), "as the scene's draws do" );

			borealis.CopyTexture( target, plain, 0, 0, 0, 0 );
			Assert.AreEqual( new Color32( 0, 255, 0, 255 ), borealis.ReadPixels( plain )[5 * size + 3], "a copy reads what the view drew" );

			// The engine clears it: its own copy holds the target again, for every reader
			target.Clear( Color.Red );
			Assert.AreNotEqual( drawn.BindlessIndex, borealis.TextureIndex( target ), "after the engine wrote it, its copy is read" );
			Assert.AreNotSame( drawn, Sandbox.Rendering.Bridge.MirrorContent.Texture( target ) );
			Assert.AreEqual( new Color32( 255, 0, 0, 255 ), borealis.ReadPixels( target )[5 * size + 3] );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
			BorealisVulkanRenderBackend.RenderedInto = renderedInto;
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A target a view drew into, then written in part by the engine (one mip of it copied over): the engine's copy takes what
	/// the view drew first, so the pixels the write leaves alone are still the view's.
	/// </summary>
	[TestMethod]
	public void APartialWriteKeepsWhatAViewDrew()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		var host = Borealis.RenderHost.Current;
		var renderedInto = BorealisVulkanRenderBackend.RenderedInto;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		BorealisVulkanRenderBackend.RenderedInto = Sandbox.Rendering.Bridge.MirrorContent.RenderedInto;
		try
		{
			const int size = 16;
			using var target = Texture.CreateRenderTarget().WithSize( size, size ).WithFormat( ImageFormat.RGBA8888 ).WithMips( 2 ).Create();
			using var plain = Texture.CreateRenderTarget().WithSize( size, size ).WithFormat( ImageFormat.RGBA8888 ).WithMips( 2 ).Create();
			using var drawn = borealis.Services.CreateTexture( Borealis.TextureDesc.Target( size, size, Borealis.TextureFormat.RGBA8888, mips: 2 ), "view" );
			borealis.Services.Clear( drawn, Color.Green );

			Sandbox.Rendering.Bridge.MirrorContent.SetCapture( target, drawn );
			Assert.AreEqual( drawn.BindlessIndex, borealis.TextureIndex( target ), "a draw reads what the view drew" );

			// Mip 1 alone written by the engine: mip 0 is still what the view drew
			borealis.CopyTexture( plain, target, 1, 0, 1, 0 );
			Assert.AreNotEqual( drawn.BindlessIndex, borealis.TextureIndex( target ), "after the engine wrote it, its copy is read" );
			Assert.AreEqual( new Color32( 0, 255, 0, 255 ), borealis.ReadPixels( target )[5 * size + 3], "the pixels the write left alone" );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
			BorealisVulkanRenderBackend.RenderedInto = renderedInto;
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A texture's pixels read back from the device's copy (what <see cref="Texture.GetPixels(int)"/> reads when the
	/// device is the process's): a rectangle, converted to the format asked for, at a place in a bigger image.
	/// </summary>
	[TestMethod]
	public unsafe void ReadsPixelsBackFromTheCopy()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 16;
		using var texture = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( Pixels( size, size, ( x, y ) => new Color32( (byte)x, (byte)y, 0, 255 ) ) ).Finish();

		// 3x2 pixels from (4, 5), as BGRA, into an 8 pixel wide image at (1, 1)
		var image = new byte[8 * 4 * 4];
		fixed ( byte* data = image )
		{
			Assert.IsTrue( borealis.ReadPixels( texture, new NativeRect( 4, 5, 3, 2 ), 0, 0, new NativeRect( 1, 1, 3, 2 ), (IntPtr)data, ImageFormat.BGRA8888, 8 * 4 ) );
		}

		byte[] At( int x, int y ) => image.AsSpan( (y * 8 + x) * 4, 4 ).ToArray();
		CollectionAssert.AreEqual( new byte[] { 0, 5, 4, 255 }, At( 1, 1 ), "the rectangle's first pixel, as BGRA" );
		CollectionAssert.AreEqual( new byte[] { 0, 6, 6, 255 }, At( 3, 2 ), "its last" );
		CollectionAssert.AreEqual( new byte[4], At( 0, 0 ), "outside the rectangle, untouched" );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A DXT3 texture is copied as BC2 at its own size, with its blocks as they were made, and reads back as exactly its
	/// blocks: rows of them, a part block rounding up (5x6 texels are 2x2 blocks).
	/// It was the transparent pixel a texture with nothing to read gets, so alpha testing threw every pixel away. Read back
	/// as blocks: the engine's image converter has no DXT3 decoder.
	/// </summary>
	[TestMethod]
	[DataRow( 4, 4 )]
	[DataRow( 5, 6 )]
	public void Dxt3TexturesKeepTheirBlocks( int width, int height )
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		if ( !borealis.Device.Supports( Borealis.Vulkan.Format.BC2Unorm, Borealis.Vulkan.TextureUsage.Sampled ) ) Assert.Inconclusive( "The device can't sample BC2: Dxt3OnADeviceWithoutBcIsTheStandIn covers it" );

		// 4x4 blocks: 4 bits of alpha a texel, rows 15, 10, 5 and 0; then red as both colour endpoints, every index 0
		var blocks = (width + 3) / 4 * ((height + 3) / 4);
		var data = new byte[blocks * 16];
		for ( int i = 0; i < blocks; i++ )
		{
			var block = data.AsSpan( i * 16, 16 );
			block[0] = block[1] = 0xFF;
			block[2] = block[3] = 0xAA;
			block[4] = block[5] = 0x55;
			BitConverter.TryWriteBytes( block[8..], (ushort)(0xF800 | i) );
			BitConverter.TryWriteBytes( block[10..], (ushort)0xF800 );
		}

		using var texture = Texture.Create( width, height, ImageFormat.DXT3 ).WithData( data ).Finish();

		var info = borealis.Device.InfoOf( borealis.TextureOf( texture ) );
		Assert.AreEqual( Borealis.Vulkan.Format.BC2Unorm, info.Format, "copied in its own format" );
		Assert.AreEqual( (width, height), (info.Width, info.Height), "at its own size" );

		byte[] read = null;
		using ( Graphics.Scope.CreateOn( borealis ) )
		{
			borealis.ReadTextureAsync( texture, d => read = d.ToArray() );
		}

		for ( int i = 0; i < 200 && read is null; i++ )
		{
			borealis.WaitIdle();
			borealis.PollReadbacks();
			System.Threading.Thread.Sleep( 10 );
		}

		Assert.IsNotNull( read, "read back" );
		Assert.AreEqual( data.Length, read.Length, "its blocks, no more" );
		CollectionAssert.AreEqual( data, read, "its blocks, alpha and colour" );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A DXT3 texture's blocks replaced with <see cref="Texture.Update(ReadOnlySpan{byte}, int, int, int, int)"/> keep their
	/// BC2 backing and read back as written; a write that isn't whole blocks is refused. The update used to be checked against
	/// the uncompressed formats, refused, and the backing let go.
	/// </summary>
	[TestMethod]
	public void Dxt3UpdatesKeepTheirBacking()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		if ( !borealis.Device.Supports( Borealis.Vulkan.Format.BC2Unorm, Borealis.Vulkan.TextureUsage.Sampled ) ) Assert.Inconclusive( "The device can't sample BC2: Dxt3OnADeviceWithoutBcIsTheStandIn covers it" );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			// 8x4: two blocks, each alpha 15 with red endpoints, then the second replaced by one of alpha 0 and blue
			var data = new byte[32];
			data.AsSpan( 0, 8 ).Fill( 0xFF );
			data.AsSpan( 16, 8 ).Fill( 0xFF );
			BitConverter.TryWriteBytes( data.AsSpan( 8 ), (ushort)0xF800 );
			BitConverter.TryWriteBytes( data.AsSpan( 24 ), (ushort)0xF800 );
			using var texture = Texture.Create( 8, 4, ImageFormat.DXT3 ).WithData( data ).Finish();
			var handle = borealis.TextureOf( texture );

			var block = new byte[16];
			BitConverter.TryWriteBytes( block.AsSpan( 8 ), (ushort)0x001F );
			BitConverter.TryWriteBytes( block.AsSpan( 10 ), (ushort)0x001F );
			texture.Update( block, 4, 0, 4, 4 );
			Assert.AreEqual( handle, borealis.TextureOf( texture ), "the same backing" );
			Assert.AreEqual( Borealis.Vulkan.Format.BC2Unorm, borealis.Device.InfoOf( handle ).Format );

			var expected = data.ToArray();
			block.CopyTo( expected, 16 );
			CollectionAssert.AreEqual( expected, borealis.ReadBytes( texture ), "the second block replaced, the first kept" );
			Assert.IsFalse( borealis.Update( texture, block, 2, 0, 0, 4, 4, 1 ), "not from a block's corner" );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A public update of a DXT3 texture that isn't whole blocks is refused before anything changes: it throws, and the
	/// texture keeps its backing and its bytes. It used to reach the device, be refused there, and the backing be let go
	/// with the pixels it was made from forgotten.
	/// </summary>
	[TestMethod]
	public void Dxt3UpdatesThatArentWholeBlocksChangeNothing()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		if ( !borealis.Device.Supports( Borealis.Vulkan.Format.BC2Unorm, Borealis.Vulkan.TextureUsage.Sampled ) ) Assert.Inconclusive( "The device can't sample BC2" );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			var data = new byte[32];
			data.AsSpan( 0, 8 ).Fill( 0xFF );
			BitConverter.TryWriteBytes( data.AsSpan( 8 ), (ushort)0xF800 );
			BitConverter.TryWriteBytes( data.AsSpan( 24 ), (ushort)0x07E0 );
			using var texture = Texture.Create( 8, 4, ImageFormat.DXT3 ).WithData( data ).Finish();
			var handle = borealis.TextureOf( texture );

			var block = new byte[16];
			Assert.ThrowsException<ArgumentException>( () => texture.Update( block, 2, 0, 4, 4 ), "not from a block's corner" );
			Assert.ThrowsException<ArgumentException>( () => texture.Update( block, 0, 0, 3, 4 ), "not to a block's edge" );
			Assert.AreEqual( handle, borealis.TextureOf( texture ), "the same backing" );
			CollectionAssert.AreEqual( data, borealis.ReadBytes( texture ), "its bytes as they were" );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A DXT3 texture made with its mips takes a block-aligned update of its first: the backing is kept, the block replaced,
	/// and the mips past the first keep what they were made with (a compressed format's can't be made from the first on the
	/// device). It used to be refused and the backing let go.
	/// </summary>
	[TestMethod]
	public void Dxt3UpdatesOfAMippedTextureKeepItsMips()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		if ( !borealis.Device.Supports( Borealis.Vulkan.Format.BC2Unorm, Borealis.Vulkan.TextureUsage.Sampled ) ) Assert.Inconclusive( "The device can't sample BC2" );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			// Every mip from the smallest: mip 1 (4x4, one block), then mip 0 (8x8, four)
			var mip1 = new byte[16];
			mip1.AsSpan( 0, 8 ).Fill( 0x77 );
			BitConverter.TryWriteBytes( mip1.AsSpan( 8 ), (ushort)0x07E0 );
			var mip0 = new byte[64];
			for ( int i = 0; i < 4; i++ ) BitConverter.TryWriteBytes( mip0.AsSpan( i * 16 + 8 ), (ushort)(0xF800 | i) );
			using var texture = Texture.Create( 8, 8, ImageFormat.DXT3 ).WithMips( 2 ).WithData( [.. mip1, .. mip0] ).Finish();
			var handle = borealis.TextureOf( texture );
			Assert.AreEqual( 2, borealis.Device.InfoOf( handle ).Mips, "made with its mips" );

			var block = new byte[16];
			block.AsSpan( 0, 8 ).Fill( 0x11 );
			texture.Update( block, 4, 0, 4, 4 );
			Assert.AreEqual( handle, borealis.TextureOf( texture ), "the same backing" );

			var expected = mip0.ToArray();
			block.CopyTo( expected, 16 );
			CollectionAssert.AreEqual( expected, borealis.ReadBytes( texture, 0 ), "the second block of the first mip replaced" );
			CollectionAssert.AreEqual( mip1, borealis.ReadBytes( texture, 1 ), "the second mip as it was made" );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// On a device that can't sample BC formats a DXT3 texture isn't uploaded as BC2: it draws as before, the transparent 1x1
	/// stand-in a texture with nothing readable gets.
	/// </summary>
	[TestMethod]
	public void Dxt3OnADeviceWithoutBcIsTheStandIn()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		borealis.SampledFormats = format => !Borealis.Vulkan.Formats.IsCompressed( format );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			using var texture = Texture.Create( 4, 4, ImageFormat.DXT3 ).WithData( new byte[16] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0xF8, 0, 0xF8, 0, 0, 0, 0 } ).Finish();
			var info = borealis.Device.InfoOf( borealis.TextureOf( texture ) );
			Assert.AreEqual( Borealis.Vulkan.Format.RGBA8Unorm, info.Format, "not BC2" );
			Assert.AreEqual( (1, 1), (info.Width, info.Height), "the stand-in's size" );
			CollectionAssert.AreEqual( new byte[4], borealis.ReadBytes( texture ), "transparent" );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A volume whose copy one readback buffer can't hold (1024x1024x512 RGBA8, 2 GiB) is refused before anything is allocated
	/// or submitted: <see cref="Texture.GetPixel3D"/> reads one texel but the copy holds every slice, and the device maps a
	/// buffer by an int length. The texture itself takes 2 GiB of video memory.
	/// </summary>
	[TestMethod]
	public void VolumesTooLargeToReadBackAreRefused()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			using var texture = Texture.CreateVolume( 1024, 1024, 512 ).Finish();
			Assert.AreEqual( 512, borealis.Device.InfoOf( borealis.TextureOf( texture ) ).Depth );
			Assert.AreEqual( new Color32( 255, 0, 0, 255 ), texture.GetPixel3D( 0, 0, 0 ), "refused: GetPixel3D's failure colour" );
			Assert.ThrowsException<NotSupportedException>( () => borealis.ReadPixels( texture ) );
			Assert.ThrowsException<NotSupportedException>( () => borealis.ReadBytes( texture ) );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A depth and stencil texture (D24S8, made D32S8 here) read back without waiting hands its callback its depth alone:
	/// 5x3 texels, 60 bytes, each the depth it was cleared to.
	/// </summary>
	[TestMethod]
	public void DepthStencilReadbacksAreTheirDepth()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			using var texture = Texture.CreateRenderTarget().WithFormat( ImageFormat.D24S8 ).WithSize( 5, 3 ).Create( "depth readback" );
			var handle = borealis.TextureOf( texture );
			Assert.AreEqual( Borealis.Vulkan.Format.D32FloatS8Uint, borealis.Device.InfoOf( handle ).Format );

			var device = borealis.Device;
			var clear = device.BeginCommandList( Borealis.Vulkan.QueueType.Graphics, "Clear depth" );
			clear.Barrier( Borealis.Vulkan.TextureBarrier.Transition( handle, Borealis.Vulkan.ImageLayout.Undefined, Borealis.Vulkan.ImageLayout.CopyDestination, Borealis.Vulkan.PipelineStage.None, Borealis.Vulkan.MemoryAccess.None, Borealis.Vulkan.PipelineStage.Transfer, Borealis.Vulkan.MemoryAccess.TransferWrite ) );
			clear.ClearTexture( handle, depth: 0.25f, stencil: 7 );
			clear.Barrier( Borealis.Vulkan.TextureBarrier.Transition( handle, Borealis.Vulkan.ImageLayout.CopyDestination, Borealis.Vulkan.ImageLayout.ShaderRead, Borealis.Vulkan.PipelineStage.Transfer, Borealis.Vulkan.MemoryAccess.TransferWrite, Borealis.Vulkan.PipelineStage.AllCommands, Borealis.Vulkan.MemoryAccess.MemoryRead ) );
			device.Wait( device.Submit( clear ) );

			byte[] read = null;
			using ( Graphics.Scope.CreateOn( borealis ) )
			{
				borealis.ReadTextureAsync( texture, d => read = d.ToArray() );
			}

			for ( int i = 0; i < 200 && read is null; i++ )
			{
				borealis.WaitIdle();
				borealis.PollReadbacks();
				System.Threading.Thread.Sleep( 10 );
			}

			Assert.IsNotNull( read, "read back" );
			Assert.AreEqual( 60, read.Length, "four bytes a texel" );
			CollectionAssert.AreEqual( Enumerable.Repeat( 0.25f, 15 ).ToArray(), MemoryMarshal.Cast<byte, float>( read ).ToArray(), "the depth it was cleared to" );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A volume reads back whole: <see cref="BorealisVulkanRenderBackend.ReadBytes"/> holds every slice, each its own bytes, as
	/// the copy writes them; it was sized for one slice.
	/// </summary>
	[TestMethod]
	public void VolumesReadBackEverySlice()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			const int size = 4, slices = 3;
			var data = new byte[size * size * 4 * slices];
			for ( int i = 0; i < data.Length; i++ ) data[i] = (byte)(i / (size * size * 4) * 64 + i % 64);
			using var texture = Texture.CreateVolume( size, size, slices ).WithData( data ).Finish();
			CollectionAssert.AreEqual( data, borealis.ReadBytes( texture ), "every slice" );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// With the device the process's, reading a texture back - at once or asynchronously - reads the device's copy.
	/// </summary>
	[TestMethod]
	public void TextureReadsGoToTheProcessDevice()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			const int size = 8;
			using var texture = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( Pixels( size, size, ( x, y ) => new Color32( (byte)(x * 10), (byte)(y * 10), 7, 255 ) ) ).Finish();

			Assert.AreEqual( new Color32( 30, 50, 7, 255 ), texture.GetPixels()[5 * size + 3] );
			Assert.AreEqual( new Color32( 70, 10, 7, 255 ), texture.GetPixel( 7, 1 ) );

			Color32[] read = null;
			using var done = new System.Threading.ManualResetEventSlim();
			texture.GetPixelsAsync( pixels => { read = pixels.ToArray(); done.Set(); } );
			Assert.IsTrue( done.Wait( 10000 ), "the asynchronous read called back" );
			Assert.AreEqual( size * size, read.Length );
			Assert.AreEqual( new Color32( 30, 50, 7, 255 ), read[5 * size + 3] );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A texture read from a material, with no path of its own (a sky's cubemap), is the material's texture as Borealis's
	/// draws read it, not a copy of Source 2's pixels.
	/// </summary>
	[TestMethod]
	public void MaterialTexturesAreTheMaterials()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		var material = Material.Load( "materials/skybox/skybox_day_01.vmat" );
		var texture = material.GetTexture( "g_tSkyTexture" );
		Assert.IsNotNull( texture );

		var expected = (Borealis.Backend.BackendTexture)borealis.Services.MaterialTexture( material.ResourcePath, "g_tSkyTexture" );
		Assert.IsNotNull( expected );
		Assert.AreEqual( expected.Handle, borealis.TextureOf( texture ) );
	}

	/// <summary>
	/// Without Source 2's device (Source 2's is the empty one), a GPU buffer is the process's device's alone: no Source 2
	/// buffer is made, it reads back from the device, and it's valid until disposed.
	/// </summary>
	[TestMethod]
	public void BuffersWithoutSource2DeviceAreTheDevices()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			var buffer = new GpuBuffer<uint>( 4 );
			Assert.IsTrue( buffer.IsValid );

			buffer.SetData( new uint[] { 1, 2, 3, 4 } );
			Assert.AreEqual( 1, borealis.UploadsRecorded, "the write went to the device's backing" );

			var read = new uint[3];
			buffer.GetData( read, 1, 3 );
			CollectionAssert.AreEqual( new uint[] { 2, 3, 4 }, read, "read back from the device's backing" );

			buffer.Dispose();
			Assert.IsFalse( buffer.IsValid );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	[UnsafeAccessor( UnsafeAccessorKind.Field, Name = "frameSwitch" )]
	static extern ref object FrameSwitch( global::Borealis.Vulkan.Device device );

	[TestMethod]
	public void WaitingToRegisterUploadsDoesNotLoseQueuedTextureUpdates()
	{
		RequireVulkan();
		using var backend = BorealisVulkanRenderBackend.Create( validation: true );
		using var screen = Texture.Create( 256, 192, ImageFormat.RGBA8888 ).WithDynamicUsage().Finish();
		using var outer = Texture.Create( 8, 8, ImageFormat.RGBA8888 ).WithDynamicUsage().Finish();
		var picture = Pixels( 256, 192, ( _, _ ) => new Color32( 10, 20, 30, 255 ) );
		var pixels = Pixels( 8, 8, ( _, _ ) => new Color32( 40, 50, 60, 255 ) );
		backend.Update( screen, picture, 0, 0, 0, 256, 192, 1 );
		backend.Update( outer, pixels, 0, 0, 0, 8, 8, 1 );
		backend.NextFrame();
		picture[0] = 100;
		pixels[0] = 200;

		// Hold the lock BeginList takes to register its recording. The game's context pumps
		// continuations during contended waits, including uploads of worker-rendered pictures.
		var gate = FrameSwitch( backend.Device );
		using var held = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();
		var holder = new Thread( () =>
		{
			lock ( gate )
			{
				held.Set();
				release.Wait( 150 );
			}
		} );
		var previous = SynchronizationContext.Current;
		var context = new Sandbox.Tasks.ExpirableSynchronizationContext( false );
		bool updated = false;
		holder.Start();
		try
		{
			held.Wait();
			SynchronizationContext.SetSynchronizationContext( context );
			context.Post( _ =>
			{
				release.Set();
				updated = backend.Update( screen, picture, 0, 0, 0, 256, 192, 1 );
			}, null );
			Assert.IsTrue( backend.Update( outer, pixels, 0, 0, 0, 8, 8, 1 ) );
			Assert.AreSame( context, SynchronizationContext.Current );
			Assert.IsFalse( updated, "The queued update ran inside the device wait" );
			context.ProcessQueue();
			Assert.IsTrue( updated );
		}
		finally
		{
			SynchronizationContext.SetSynchronizationContext( previous );
			release.Set();
			holder.Join();
		}

		// Even unrelated textures destroyed in later frames wait for an orphaned recording.
		const int side = 1024;
		const int bytes = side * side * 4;
		for ( int i = 0; i < 4; i++ )
		{
			using var temporary = Texture.Create( side, side, ImageFormat.RGBA8888 ).WithData( new byte[bytes] ).Finish();
			backend.TextureOf( temporary );
			backend.Release( temporary );
			backend.NextFrame();
		}

		backend.Device.WaitIdle();
		for ( int i = 0; i < 8; i++ ) backend.NextFrame();
		Assert.IsTrue( backend.Device.RetiringBytes < bytes, $"{backend.Device.RetiringBytes} bytes still retiring" );
		Assert.AreEqual( new Color32( 100, 20, 30, 255 ), backend.ReadPixels( screen )[0] );
		Assert.AreEqual( new Color32( 200, 50, 60, 255 ), backend.ReadPixels( outer )[0] );
		Assert.AreEqual( 0, backend.ValidationErrors );
	}

	/// <summary>
	/// A list of uploads the device recycled unsubmitted (its frame's slot came round again while it was still recording)
	/// is given up: the next write begins a new list and reaches the buffer, rather than every write and every frame after
	/// it throwing that the list isn't recording (the game, in its menu after a failed load, 2026-11-24).
	/// </summary>
	[TestMethod]
	public void UploadsTheDeviceRecycledAreGivenUp()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			using var buffer = new GpuBuffer<uint>( 4 );
			buffer.SetData( new uint[] { 1, 2, 3, 4 } );

			// The device's frames move on past every frame in flight without the backend submitting its list
			for ( int i = 0; i < 4; i++ ) borealis.Device.BeginFrame();

			buffer.SetData( new uint[] { 5, 6, 7, 8 } );
			borealis.NextFrame();

			var read = new uint[4];
			buffer.GetData( read, 0, 4 );
			CollectionAssert.AreEqual( new uint[] { 5, 6, 7, 8 }, read, "the write after it reached the buffer" );
			Assert.AreEqual( 1, borealis.StaleUploadLists );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// Starting the device's next frame starts the renderer services' too, so GPU-driven drawing's per-frame memory comes
	/// back rather than growing until the bindless table runs out of slots.
	/// </summary>
	[TestMethod]
	public void NextFrameStartsTheServicesFrame()
	{
		RequireVulkan();

		// A device of its own: no Source 2 renderer needed
		using var borealis = BorealisVulkanRenderBackend.Create();

		var before = borealis.ServicesFrame;
		borealis.NextFrame();
		borealis.NextFrame();
		Assert.AreEqual( before + 2, borealis.ServicesFrame );
	}

	/// <summary>
	/// A volume's copy is a 3D texture with every slice, and storage when it was made for compute. It was a 2D texture before,
	/// so a compute shader's storage binding of it had no view and its sampled binding the wrong shape.
	/// </summary>
	[TestMethod]
	public void VolumesAreThreeDimensional()
	{
		RequireVulkan();

		// A device of its own: the volumes are made from their descriptions, whatever Source 2's device is
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		using var storage = Texture.CreateVolume( 8, 4, 6, ImageFormat.R11G11B10F ).WithUAVBinding().WithName( "test storage volume" ).Finish();
		var info = borealis.Device.InfoOf( borealis.TextureOf( storage ) );
		Assert.AreEqual( Borealis.Vulkan.TextureDimension.Texture3D, info.Dimension );
		Assert.AreEqual( (8, 4, 6), (info.Width, info.Height, info.Depth) );
		Assert.AreEqual( Borealis.Vulkan.Format.RG11B10Float, info.Format );
		Assert.IsTrue( info.Usage.HasFlag( Borealis.Vulkan.TextureUsage.Storage ), "made for compute" );

		using var filled = Texture.CreateVolume( 1, 1, 1 ).WithData( [255, 255, 255, 255] ).WithName( "test filled volume" ).Finish();
		var filledInfo = borealis.Device.InfoOf( borealis.TextureOf( filled ) );
		Assert.AreEqual( Borealis.Vulkan.TextureDimension.Texture3D, filledInfo.Dimension );
		Assert.AreEqual( Borealis.Vulkan.Format.RGBA8Unorm, filledInfo.Format );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A compute shader dispatched with its own attributes outside any render block (gizmo text rendered while it lays out)
	/// is recorded with the update's uploads, not submitted in a block of its own, and a readback after it sees what it wrote,
	/// with what was set on its attributes, as on Source 2's device, which runs one at once.
	/// </summary>
	[TestMethod]
	public unsafe void ComputeOutsideABlockRunsBeforeAReadback()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		// The process's device, as in the game: shaders made now keep their attributes for it
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			// 4x4, its left half white and its right half black; the second mip starts as its box filter, a white texel beside
			// a black one, which downsample_cs's gaussian (the method it has; the others are downsample_spd's) blurs together
			using var texture = Texture.Create( 4, 4, ImageFormat.RGBA8888 ).WithMips( 2 ).WithUAVBinding()
				.WithData( Pixels( 4, 4, ( x, y ) => x < 2 ? new Color32( 255, 255, 255, 255 ) : new Color32( 0, 0, 0, 255 ) ) ).Finish();

			var downsample = new ComputeShader( "shaders/passes/frame/downsample_cs.shader" );
			downsample.Attributes.SetCombo( "D_DOWNSAMPLE_METHOD", (int)Graphics.DownsampleMethod.GaussianBlur );
			downsample.Attributes.Set( "MipLevel0", texture, 0 );
			downsample.Attributes.Set( "MipLevel1", texture, 1 );
			downsample.Attributes.Set( "TextureSize", new Vector2( 2, 2 ) );
			downsample.Attributes.Set( "InvTextureSize", new Vector2( 0.5f, 0.5f ) );

			Assert.IsFalse( Graphics.IsActive );
			var recorded = borealis.UpdateWorkRecorded;
			downsample.Dispatch( 2, 2, 1 );
			Assert.AreEqual( recorded + 1, borealis.UpdateWorkRecorded, "recorded with the uploads" );

			var mip = new byte[2 * 2 * 4];
			fixed ( byte* data = mip )
			{
				Assert.IsTrue( borealis.ReadPixels( texture, new NativeRect( 0, 0, 2, 2 ), 0, 1, new NativeRect( 0, 0, 2, 2 ), (IntPtr)data, ImageFormat.RGBA8888, 2 * 4 ) );
			}

			// Each row's left texel no longer white and its right one no longer black: the blur ran before the readback
			for ( var row = 0; row < 2; row++ )
			{
				var left = mip[row * 8];
				var right = mip[row * 8 + 4];
				Assert.IsTrue( left < 250 && right > 5 && right < left, $"row {row}: the second mip is blurred across, not the white and black it started as ({left}, {right})" );
			}
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// <see cref="Texture.MarkUsed"/> on a material's texture (a bindless pipeline's) asks the streamer for the mips that
	/// cover the size, as a draw of the material asks: the size was dropped and only the frame kept.
	/// </summary>
	[TestMethod]
	public void MarkUsedAsksTheStreamerForTheSize()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		borealis.Services.StreamTextures = true;
		var previous = RenderBackend.Default;
		var host = Borealis.RenderHost.Current;
		RenderBackend.SetDefault( borealis );
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			Texture texture = null;
			Borealis.Backend.StreamedTexture stream = null;
			foreach ( var path in new[] { "materials/dev/dev_measuregeneric01.vmat", "materials/dev/dev_grating.vmat", "materials/dev/dev_hotspot_layout01.vmat", "materials/dev/dev_measurewall_112.vmat" } )
			{
				var material = Material.Load( path );
				texture = material?.GetTexture( "g_tColor" );
				if ( texture is null ) continue;
				_ = borealis.TextureIndex( texture );
				stream = (borealis.Services.LoadedMaterialTexture( material.ResourcePath, "g_tColor" ) as Borealis.Backend.BackendTexture)?.Stream;
				if ( stream is not null ) break;
			}

			if ( stream is null ) Assert.Inconclusive( "No core material whose colour texture streams" );

			var size = stream.MaxSide / 2;
			texture.MarkUsed( size );
			borealis.Services.Streamer.Update();
			Assert.AreEqual( stream.TopFor( size ), stream.Asked, "the size reached the streamer" );

			// Binding that texture to another material goes through a leased view of the same streamed image.
			using var view = (Borealis.Backend.BackendTexture)borealis.BorealisViewOf( texture );
			Assert.AreSame( stream, view.Stream );
			Assert.AreEqual( stream.Texture.Width, view.Width );
			Assert.AreEqual( stream.Texture.Height, view.Height );
			Assert.AreEqual( stream.Mips, view.Mips );
			borealis.Services.AskTexture( view, stream.MaxSide );
			borealis.Services.Streamer.Update();
			Assert.AreEqual( 0, stream.Asked, "drawing the view can ask its source for full detail" );

			// A separately loaded copy must also stream, even without an originating material.
			using var scoped = TextureStreamSource.Load( stream.Content, stream.Path );
			Assert.IsNull( scoped.InitialPixels );
			Assert.IsTrue( scoped.MadeAtRunTime, "world rendering must bind the image instead of resolving the resource path again" );
			using var copy = Texture.Create( 1, 1 ).WithData( new byte[4] ).Finish();
			copy.CopyFrom( scoped );
			using var bound = (Borealis.Backend.BackendTexture)borealis.BorealisViewOf( copy );
			Assert.AreSame( stream.Content, bound.Stream.Content );
			Assert.IsTrue( bound.Stream.ResidentTop > 0 );
			using var full = EngineTextureServices.FromVtex( stream.Content.Read( stream.Path ) );
			Assert.AreEqual( full.GetPixel( 7, 3 ), copy.GetPixel( 7, 3 ), "readback includes nonresident detail" );
			copy.Clear( Color.Red );
			Assert.IsNull( TextureStreamSource.SourceOf( copy ) );
			Assert.IsNotNull( TextureStreamSource.SourceOf( scoped ) );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A draw the game makes itself (<see cref="Graphics.DrawModel(Model, Transform, RenderAttributes)"/> in a custom
	/// object: Mow the Lawn's grass) asks the streamer for every mip of its material's textures, as it has no size: they
	/// stayed at their tails.
	/// </summary>
	[TestMethod]
	public void GameDrawsAskTheStreamerForEveryMip()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		borealis.Services.StreamTextures = true;
		var previous = RenderBackend.Default;
		var host = Borealis.RenderHost.Current;
		RenderBackend.SetDefault( borealis );
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			Material material = null;
			Borealis.Backend.StreamedTexture stream = null;
			foreach ( var path in new[] { "materials/dev/dev_measuregeneric01.vmat", "materials/dev/dev_grating.vmat", "materials/dev/dev_hotspot_layout01.vmat", "materials/dev/dev_measurewall_112.vmat" } )
			{
				material = Material.Load( path );
				if ( material is null ) continue;
				borealis.PrepareDraw( material );
				stream = (borealis.Services.LoadedMaterialTexture( material.ResourcePath, "g_tColor" ) as Borealis.Backend.BackendTexture)?.Stream;
				if ( stream is not null ) break;
			}

			if ( stream is null ) Assert.Inconclusive( "No core material whose colour texture streams" );

			borealis.Services.Streamer.Update();
			borealis.PrepareDraw( material );
			borealis.Services.Streamer.Update();
			Assert.AreEqual( 0, stream.Asked, "every mip asked for" );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A Borealis view of a run-time texture (what a material binds) keeps its image after the engine releases the texture, as
	/// a reloaded mount's textures are while the scene still draws their materials: binding sets made with the view read the
	/// image, not freed memory the GPU faults on. The image goes once the view is collected.
	/// </summary>
	[TestMethod]
	public void ViewsHoldImagesTheEngineReleased()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 8;
		var texture = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( Pixels( size, size, ( _, _ ) => new Color32( 0, 0, 255, 255 ) ) ).Finish();
		var view = ReleaseWhileViewed( borealis, texture );

		for ( int i = 0; i < 4 && view.IsAlive; i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}

		if ( view.IsAlive ) Assert.Inconclusive( "The view wasn't collected" );

		// Its hold, collected with it, finalized
		GC.Collect();
		GC.WaitForPendingFinalizers();
		borealis.FreeCollectedBackings();
		Assert.AreEqual( 0, borealis.ImagesOnlyViewsHold, "the image went with its last view" );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A view read after the engine released its texture reads the texture's pixels: its image is the view's until it's
	/// disposed, and goes at the next frame after.
	/// </summary>
	[TestMethod]
	public void AViewReadsItsImageAfterTheEngineReleasesIt()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 8;
		var texture = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( Pixels( size, size, ( _, _ ) => new Color32( 0, 0, 255, 255 ) ) ).Finish();
		var view = borealis.BorealisViewOf( texture );
		var image = ((Borealis.Backend.BackendTexture)view).Handle;
		texture.Dispose();

		borealis.NextFrame();
		borealis.FreeCollectedBackings();
		Assert.IsTrue( borealis.Device.IsAlive( image ), "the view's lease keeps the image" );
		Assert.AreEqual( new Color32( 0, 0, 255, 255 ), ReadImage( borealis, image, size ), "the view reads the texture's pixels" );

		view.Dispose();
		Assert.IsTrue( borealis.Device.IsAlive( image ), "the lease ends at the next frame" );
		borealis.FreeCollectedBackings();
		Assert.IsFalse( borealis.Device.IsAlive( image ), "the image went with the view's lease" );
		Assert.AreEqual( 0, borealis.ImagesOnlyViewsHold );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// Disposing a view (a material dropping what it took) ends its lease and never destroys the image, which stays the
	/// engine texture's: the texture still reads its pixels, a new view is made of the same image, and the image goes once
	/// both the engine and that view let go.
	/// </summary>
	[TestMethod]
	public void DisposingAViewLeavesTheImageToTheEngine()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 8;
		var texture = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( Pixels( size, size, ( _, _ ) => new Color32( 0, 255, 0, 255 ) ) ).Finish();
		var first = borealis.BorealisViewOf( texture );
		var image = ((Borealis.Backend.BackendTexture)first).Handle;
		first.Dispose();
		borealis.FreeCollectedBackings();
		Assert.IsTrue( borealis.Device.IsAlive( image ), "the engine still owns the image" );
		Assert.AreEqual( new Color32( 0, 255, 0, 255 ), borealis.ReadPixels( texture )[0], "the texture reads its pixels" );
		Assert.AreEqual( 0, borealis.ViewLeasesOn( image ), "the disposed view's lease ended" );

		var second = borealis.BorealisViewOf( texture );
		Assert.AreNotSame( first, second, "a disposed view isn't handed out again" );
		Assert.AreEqual( image, ((Borealis.Backend.BackendTexture)second).Handle );
		Assert.AreEqual( 1, borealis.ViewLeasesOn( image ) );

		// Disposed twice: its lease ends once
		first.Dispose();
		texture.Dispose();
		borealis.FreeCollectedBackings();
		Assert.IsTrue( borealis.Device.IsAlive( image ), "the second view holds the image" );
		Assert.AreEqual( new Color32( 0, 255, 0, 255 ), ReadImage( borealis, image, size ) );

		second.Dispose();
		second.Dispose();
		borealis.FreeCollectedBackings();
		Assert.IsFalse( borealis.Device.IsAlive( image ) );
		Assert.AreEqual( 0, borealis.ImagesOnlyViewsHold );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// Views taken on another thread while the engine releases their texture each hold a live image (the image it released,
	/// or the one the texture is made again with): a view is never made over an image destroyed between its lookup and its
	/// lease. Once the views are disposed, the released images are gone.
	/// </summary>
	[TestMethod]
	public void ViewsTakenWhileTheEngineReleasesHoldLiveImages()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 4;
		var views = new System.Collections.Generic.List<(Borealis.GpuTexture View, Borealis.Vulkan.TextureHandle Image)>();
		var released = new System.Collections.Generic.List<Borealis.Vulkan.TextureHandle>();
		var pixels = Pixels( size, size, ( _, _ ) => new Color32( 255, 0, 0, 255 ) );
		for ( int i = 0; i < 64; i++ )
		{
			var texture = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( pixels ).Finish();
			released.Add( borealis.TextureOf( texture ) );

			using var go = new System.Threading.ManualResetEventSlim();
			var taker = System.Threading.Tasks.Task.Run( () =>
			{
				go.Wait();
				for ( int n = 0; n < 16; n++ )
				{
					var view = borealis.BorealisViewOf( texture );
					lock ( views ) views.Add( (view, ((Borealis.Backend.BackendTexture)view).Handle) );
				}
			} );

			go.Set();
			texture.Dispose();
			taker.Wait();
			borealis.FreeCollectedBackings();
		}

		foreach ( var (view, image) in views )
		{
			if ( view.IsValid ) Assert.IsTrue( borealis.Device.IsAlive( image ), "a view's image is alive while it's held" );
		}

		foreach ( var (view, _) in views ) view.Dispose();
		borealis.FreeCollectedBackings();
		foreach ( var image in released ) Assert.IsFalse( borealis.Device.IsAlive( image ), "a released image went with its last view" );
		Assert.AreEqual( 0, borealis.ImagesOnlyViewsHold );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// The backend disposed while views still hold images (one the engine released, one it still owns) destroys each once;
	/// the views disposed after end their leases without touching the images again.
	/// </summary>
	[TestMethod]
	public void DisposingTheBackendWithViewsHeldDestroysEachImageOnce()
	{
		RequireVulkan();
		var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 4;
		var pixels = Pixels( size, size, ( _, _ ) => new Color32( 255, 255, 0, 255 ) );
		var released = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( pixels ).Finish();
		var kept = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( pixels ).Finish();
		var ofReleased = borealis.BorealisViewOf( released );
		var ofKept = borealis.BorealisViewOf( kept );
		released.Dispose();
		Assert.AreEqual( 1, borealis.ImagesOnlyViewsHold );

		borealis.Dispose();
		ofReleased.Dispose();
		ofKept.Dispose();
		kept.Dispose();
	}

	/// <summary>
	/// A render target written in a block and released before the block ends keeps its layout tracked while a view holds it:
	/// the block's end makes it readable, and the surviving view samples what was written.
	/// </summary>
	[TestMethod]
	public void ATargetReleasedMidBlockIsReadableThroughItsView()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 8;
		var target = Texture.CreateRenderTarget().WithSize( size, size ).WithFormat( ImageFormat.RGBA8888 ).Create();
		var view = borealis.BorealisViewOf( target );
		var image = ((Borealis.Backend.BackendTexture)view).Handle;

		borealis.BeginBlock();
		borealis.ClearTexture( target, Color.Red );
		target.Dispose();
		Assert.IsTrue( borealis.TracksImage( image ), "still tracked once released, while the view holds it" );
		Assert.AreEqual( Borealis.Vulkan.ImageLayout.CopyDestination, borealis.LayoutOfImage( image ), "as the clear left it" );
		borealis.EndBlock();

		Assert.IsTrue( borealis.TracksImage( image ) );
		Assert.AreEqual( Borealis.Vulkan.ImageLayout.ShaderRead, borealis.LayoutOfImage( image ), "the block's end made it readable" );
		Assert.AreEqual( new Color32( 255, 0, 0, 255 ), ReadImage( borealis, image, size ) );
		view.Dispose();
		borealis.NextFrame();
		Assert.IsFalse( borealis.Device.IsAlive( image ) );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A texture borrowing another's image (an alias) released, with views through both: the image stays its owner's, which
	/// still reads its pixels.
	/// </summary>
	[TestMethod]
	public void ReleasingABorrowedAliasLeavesTheOwnersImage()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 8;
		using var owner = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( Pixels( size, size, ( _, _ ) => new Color32( 0, 128, 255, 255 ) ) ).Finish();
		var image = borealis.TextureOf( owner );
		var alias = Texture.Create( size, size, ImageFormat.RGBA8888 ).Finish();
		borealis.Borrow( alias, image, Borealis.Vulkan.ImageLayout.ShaderRead );
		var ofOwner = borealis.BorealisViewOf( owner );
		var ofAlias = borealis.BorealisViewOf( alias );

		alias.Dispose();
		ofAlias.Dispose();
		ofOwner.Dispose();
		borealis.NextFrame();
		Assert.IsTrue( borealis.Device.IsAlive( image ), "the owner's image stays" );
		Assert.AreEqual( new Color32( 0, 128, 255, 255 ), borealis.ReadPixels( owner )[0] );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// Views taken on a worker while the backend is disposed: each is a live view made before the disposal began, or none
	/// once it has, and disposing them after destroys nothing twice.
	/// </summary>
	[TestMethod]
	public void ViewsTakenWhileTheBackendIsDisposedAreSafe()
	{
		RequireVulkan();
		var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 4;
		var textures = new System.Collections.Generic.List<Texture>();
		for ( int i = 0; i < 32; i++ ) textures.Add( Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( Pixels( size, size, ( _, _ ) => new Color32( 9, 9, 9, 255 ) ) ).Finish() );
		foreach ( var texture in textures ) borealis.TextureOf( texture );

		var views = new System.Collections.Generic.List<Borealis.GpuTexture>();
		using var started = new System.Threading.Barrier( 2 );
		var taker = System.Threading.Tasks.Task.Run( () =>
		{
			started.SignalAndWait();
			foreach ( var texture in textures )
			{
				if ( borealis.BorealisViewOf( texture ) is { } view ) lock ( views ) views.Add( view );
			}
		} );

		started.SignalAndWait();
		borealis.Dispose();
		taker.Wait();
		Assert.IsNull( borealis.BorealisViewOf( textures[0] ), "no view once disposed" );
		foreach ( var view in views ) view.Dispose();
		foreach ( var texture in textures ) texture.Dispose();
	}

	/// <summary>
	/// A view held across the backend's disposal is no longer valid after it (what binds it reads the missing texture), and
	/// disposing it then touches nothing.
	/// </summary>
	[TestMethod]
	public void AViewHeldAcrossShutdownIsNoLongerValid()
	{
		RequireVulkan();
		var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		using var texture = Texture.Create( 4, 4, ImageFormat.RGBA8888 ).WithData( Pixels( 4, 4, ( _, _ ) => new Color32( 5, 5, 5, 255 ) ) ).Finish();
		var view = borealis.BorealisViewOf( texture );
		Assert.IsTrue( view.IsValid );

		borealis.Dispose();
		Assert.IsFalse( view.IsValid, "its backend is gone" );
		view.Dispose();
	}

	/// <summary>
	/// A material's texture (one with no file of its own: a sky's cubemap from <see cref="Material.GetTexture"/>) set on
	/// another material is taken through a view holding it from the device, not the device's texture as is: its own
	/// material letting it go leaves the other material's binding alive.
	/// </summary>
	[TestMethod]
	public void AMaterialsTextureSetOnAnotherIsHeldThroughAView()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			var source = Material.Load( "materials/skybox/skybox_day_01.vmat" );
			var sky = source?.GetTexture( "g_tSkyTexture" );
			if ( sky is null || !Texture.MaterialOrigins.TryGetValue( sky, out _ ) ) Assert.Inconclusive( "No sky material texture" );

			var taken = Sandbox.Rendering.Bridge.MirrorContent.Texture( sky ) as Borealis.Backend.BackendTexture;
			Assert.IsNotNull( taken?.Lease, "taken through a leased view" );
			var device = borealis.Services.HoldMaterialTexture( source.ResourcePath, "g_tSkyTexture", out var held );
			if ( held ) borealis.Services.ReleaseViewHold( device );
			Assert.AreEqual( held ? 1 : 0, borealis.Services.ViewHoldsOn( device ), "the view holds the device's texture" );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A view collected undisposed after it made its array view (a baked lightmap's read): the array view goes with its lease
	/// at the next frame, the device's views back to where they were.
	/// </summary>
	[TestMethod]
	public void ACollectedViewsArrayViewGoes()
	{
		RequireVulkan();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 4;
		using var texture = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( Pixels( size, size, ( _, _ ) => new Color32( 1, 2, 3, 255 ) ) ).Finish();
		borealis.TextureOf( texture );
		var baseline = LiveViews( borealis );
		var view = TakeArrayView( borealis, texture );
		Assert.AreEqual( baseline + 1, LiveViews( borealis ) );

		borealis.Release( texture );
		for ( int i = 0; i < 4 && view.IsAlive; i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}

		if ( view.IsAlive ) Assert.Inconclusive( "The view wasn't collected" );
		GC.Collect();
		GC.WaitForPendingFinalizers();
		borealis.NextFrame();
		Assert.AreEqual( baseline, LiveViews( borealis ), "its array view went with its lease" );
	}

	/// <summary>Texture views alive on the backend's device.</summary>
	static int LiveViews( BorealisVulkanRenderBackend borealis ) => int.Parse( System.Text.RegularExpressions.Regex.Match( borealis.Device.DescribeResources(), @"(\d+) views" ).Groups[1].Value );

	[MethodImpl( MethodImplOptions.NoInlining )]
	static WeakReference TakeArrayView( BorealisVulkanRenderBackend borealis, Texture texture )
	{
		var view = borealis.BorealisViewOf( texture );
		view.ViewIndex( false, Borealis.TextureViewDimension.Texture2DArray );
		return new WeakReference( view );
	}

	/// <summary>The top-left pixel of <paramref name="image"/>, read through an engine texture borrowing it.</summary>
	static Color32 ReadImage( BorealisVulkanRenderBackend borealis, Borealis.Vulkan.TextureHandle image, int size )
	{
		using var probe = Texture.Create( size, size, ImageFormat.RGBA8888 ).Finish();
		borealis.Borrow( probe, image, Borealis.Vulkan.ImageLayout.ShaderRead );
		return borealis.ReadPixels( probe )[0];
	}

	// Out of line, so nothing in the test keeps the view alive once it returns
	[MethodImpl( MethodImplOptions.NoInlining )]
	static WeakReference ReleaseWhileViewed( BorealisVulkanRenderBackend borealis, Texture texture )
	{
		var view = borealis.BorealisViewOf( texture );
		texture.Dispose();
		Assert.AreEqual( 1, borealis.ImagesOnlyViewsHold, "the view holds the image the engine let go of" );
		Assert.IsTrue( view.IsValid );
		return new WeakReference( view );
	}

	/// <summary>
	/// A pre-compiled mount thumbnail (<c>.vtex_c</c>) loaded from its mount's <c>ThumbsFileSystem</c> by
	/// <see cref="Sandbox.TextureLoader.ThumbLoader"/> uploads directly through the backend's data path without
	/// backend-specific mount search paths.
	/// </summary>
	[TestMethod]
	public async Task CompiledMountThumbLoadsDirectlyFromThumbsFileSystem()
	{
		RequireVulkan();
		var engineDir = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" );
		if ( string.IsNullOrEmpty( engineDir ) ) Assert.Inconclusive( "FACEPUNCH_ENGINE is not set" );

		var mountsDir = System.IO.Path.Combine( engineDir, "mounts" );
		var sample = System.IO.Directory.Exists( mountsDir )
			? System.IO.Directory.EnumerateFiles( mountsDir, "*.vtex_c", System.IO.SearchOption.AllDirectories ).FirstOrDefault()
			: null;
		if ( sample is null ) Assert.Inconclusive( "No compiled mount thumbnails found under game/mounts" );

		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var fs = new LocalFileSystem( System.IO.Path.GetDirectoryName( sample ) );
		try
		{
			using var placeholder = Texture.Create( 1, 1 ).WithData( new byte[4] ).Finish();

			using ( var compiled = await Sandbox.TextureLoader.ThumbLoader.LoadCompiledThumbAsync( fs, System.IO.Path.GetFileName( sample ) ) )
			{
				Assert.IsNotNull( compiled, "decoded compiled thumb" );
				Assert.IsTrue( compiled.Width > 1 && compiled.Height > 1, $"expected thumbnail size, got {compiled.Width}x{compiled.Height}" );
				placeholder.CopyFrom( compiled );
			}

			var handle = borealis.TextureOf( placeholder );
			var info = borealis.Device.InfoOf( handle );
			Assert.AreEqual( placeholder.Width, info.Width, "GPU texture width matches thumb" );
			Assert.AreEqual( placeholder.Height, info.Height, "GPU texture height matches thumb" );
			Assert.AreEqual( placeholder.Mips, info.Mips, "GPU texture mips match thumb" );
			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			fs.Dispose();
		}
	}

	/// <summary>
	/// Copying from a mipmapped runtime texture updated in place (<c>Bitmap.ToTexture( true )</c> + <c>Texture.Update</c>
	/// + <c>placeholder.CopyFrom</c>, as <c>MountUtility</c> and <c>ThumbLoader</c> do for mounted model previews) adopts
	/// its GPU backing even though mip generation sets <c>TSPEC_RENDER_TARGET</c>. Before, <c>AdoptNow</c> skipped it as a
	/// render target and left the placeholder sampling uninitialized VRAM.
	/// </summary>
	[TestMethod]
	public void CopyFromUpdatedMipmappedTextureAdoptsItsPixels()
	{
		RequireVulkan();
		ThreadSafe.MarkMainThread();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		const int size = 32;
		using var blank = new Bitmap( size, size );
		blank.Clear( Color.Transparent );
		using var source = blank.ToTexture( true );
		Assert.IsTrue( source.Mips > 1 && source.IsRenderTarget, "mipmapped runtime texture carries TSPEC_RENDER_TARGET" );

		using var painted = new Bitmap( size, size );
		painted.Clear( Color.Red );
		source.Update( painted );
		Assert.IsNull( source.InitialPixels, "Update dropped CPU pixels so CopyFrom must adopt" );

		using var placeholder = Texture.Create( 1, 1 ).WithData( new byte[4] ).Finish();
		placeholder.CopyFrom( source );

		var pixels = borealis.ReadPixels( placeholder );
		Assert.AreEqual( size * size, pixels.Length, "adopted size" );
		Assert.AreEqual( new Color32( 255, 0, 0, 255 ), pixels[size * size / 2], "adopted updated pixels" );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// <see cref="SceneUtility.StartRenderModelBitmapAsync"/> renders at 2x resolution, downsamples on the GPU via linear
	/// blit, and reads back asynchronously through <see cref="BorealisVulkanRenderBackend.PollReadbacks"/> without stalling
	/// the calling thread on <c>gpu.Wait</c>.
	/// </summary>
	[TestMethod]
	public async Task AsyncModelBitmapDownsamplesOnGpuWithoutStalling()
	{
		RequireVulkan();
		ThreadSafe.MarkMainThread();

		var borealis = (BorealisVulkanRenderBackend)RenderBackend.Default;
		var errorsBefore = borealis.ValidationErrors;
		var model = Model.Load( "models/dev/box.vmdl" );
		Assert.IsNotNull( model );

		using var bitmap = new Bitmap( 128, 128 );
		var readback = SceneUtility.StartRenderModelBitmapAsync( model, bitmap, renderSize: new( 256, 256 ) );

		for ( int i = 0; i < 200 && !readback.IsCompleted; i++ )
		{
			borealis.PollReadbacks();
			if ( !readback.IsCompleted ) await Task.Delay( 10 );
		}

		Assert.IsTrue( readback.IsCompleted, "async GPU readback completed via PollReadbacks" );
		Assert.IsTrue( await readback, "pixels written into bitmap" );

		var pixels = bitmap.GetPixels();
		var center = pixels[64 * 128 + 64];
		var corner = pixels[0];
		Assert.IsTrue( center.a > 0.9f && (center.r + center.g + center.b) > 0.1f, $"expected lit box at center, got {center}" );
		Assert.IsTrue( corner.a < 0.05f, $"expected transparent background at corner, got {corner}" );
		Assert.AreEqual( errorsBefore, borealis.ValidationErrors, "no Vulkan validation errors" );
	}

	/// <summary>
	/// Mipmapped runtime textures (<see cref="Bitmap.ToTexture"/>) set <c>TSPEC_RENDER_TARGET</c> for mip
	/// generation without <c>TSPEC_UAV</c>. They must not allocate bindless storage texture slots (which only have 4096
	/// entries), while real color render targets that request <c>TSPEC_UAV</c> keep theirs.
	/// </summary>
	[TestMethod]
	public void MipmappedRuntimeTextureDoesNotUseStorageSlot()
	{
		RequireVulkan();
		ThreadSafe.MarkMainThread();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		using var bitmap = new Bitmap( 32, 32 );
		bitmap.Clear( Color.Red );
		using var mipmapped = bitmap.ToTexture( true );
		Assert.IsTrue( mipmapped.Mips > 1 && mipmapped.IsRenderTarget && !mipmapped.UAVAccess );

		var mipHandle = borealis.TextureOf( mipmapped );
		Assert.IsFalse( borealis.Device.InfoOf( mipHandle ).Usage.HasFlag( Borealis.Vulkan.TextureUsage.Storage ), "mipmapped bitmap texture must not allocate a storage slot" );
		Assert.IsTrue( borealis.Device.StorageIndex( mipHandle ) < 0 );

		using var placeholder = Texture.Create( 1, 1 ).WithData( new byte[4] ).Finish();
		placeholder.CopyFrom( mipmapped );
		var copiedHandle = borealis.TextureOf( placeholder );
		Assert.IsFalse( borealis.Device.InfoOf( copiedHandle ).Usage.HasFlag( Borealis.Vulkan.TextureUsage.Storage ), "CopyFrom of a mipmapped bitmap texture must not allocate a storage slot" );
		Assert.IsTrue( borealis.Device.StorageIndex( copiedHandle ) < 0 );

		using var target = Texture.CreateRenderTarget().WithSize( 16, 16 ).WithFormat( ImageFormat.RGBA8888 ).Create();
		var targetHandle = borealis.TextureOf( target );
		Assert.IsTrue( borealis.Device.InfoOf( targetHandle ).Usage.HasFlag( Borealis.Vulkan.TextureUsage.Storage ), "color render targets with TSPEC_UAV keep storage access" );
		Assert.IsTrue( borealis.Device.StorageIndex( targetHandle ) >= 0 );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}
}
