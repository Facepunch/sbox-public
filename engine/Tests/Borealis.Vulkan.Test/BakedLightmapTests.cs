using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox;

namespace BorealisVulkanTests;

/// <summary>
/// A bake's lightmaps on Borealis.Vulkan (<see cref="BackendDevice.BakedLightmapParameters"/>): plain 2D textures, which the
/// lightmap shaders read as arrays, as they read a map's.
/// </summary>
[TestClass]
[DoNotParallelize]
public class BakedLightmapTests : GpuTest
{
	static TextureDesc Plain( TextureFormat format = TextureFormat.RGBA8888 ) => new() { Width = 8, Height = 4, Depth = 1, Mips = 1, Samples = 1, Format = format, Data = new byte[8 * 4 * (format == TextureFormat.RGBA8888 ? 4 : 8)] };

	/// <summary>
	/// A plain 2D texture asked for a 2D array view gets one of its own, in a bindless slot of its own, made once; its 2D
	/// view is untouched, and an array texture's own view is its array view.
	/// </summary>
	[TestMethod]
	public void PlainTexturesGetAnArrayView()
	{
		using var backend = new BackendDevice( Device );
		using var plain = backend.CreateTexture( Plain(), "Plain lightmap" );
		var array = plain.ViewIndex( false, TextureViewDimension.Texture2DArray );

		Assert.IsTrue( array > 1, "a slot handed out" );
		Assert.AreNotEqual( plain.BindlessIndex, array, "not the 2D view's slot" );
		Assert.AreEqual( array, plain.ViewIndex( false, TextureViewDimension.Texture2DArray ), "made once" );
		Assert.AreEqual( plain.BindlessIndex, plain.ViewIndex( false, TextureViewDimension.Texture2D ), "the 2D view is the texture's own" );

		plain.Dispose();
		Device.WaitIdle();
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		CollectionAssert.AreEqual( Array.Empty<string>(), TakeValidationErrors() );
	}

	/// <summary>
	/// A bake's attributes: its four textures' array views and the uv scale in <c>BakedLightingConstantBuffer_t</c>, the
	/// lightmap combo on and the probe combo off, the textures bound beside them.
	/// </summary>
	[TestMethod]
	public void BakesBindTheirTexturesAsArrays()
	{
		using var backend = new BackendDevice( Device );
		using var indices = backend.CreateTexture( Plain(), "Indices" );
		using var strengths = backend.CreateTexture( Plain( TextureFormat.RGBA16161616F ), "Strengths" );
		using var irradiance = backend.CreateTexture( Plain( TextureFormat.RGBA16161616F ), "Irradiance" );
		using var direction = backend.CreateTexture( Plain( TextureFormat.RGBA16161616F ), "Direction" );

		var attributes = backend.BakedLightmapParameters( [indices, strengths, irradiance, direction], new System.Numerics.Vector2( 1 / 8f, 1 / 4f ) );

		Assert.IsTrue( attributes.GetBool( "UsesBakedLightmaps" ) );
		Assert.IsFalse( attributes.GetBool( "UsesBakedLightingFromProbe", true ) );

		var constants = BackendParametersBytes( attributes, "BakedLightingConstantBuffer_t" );
		Assert.AreEqual( 48, constants.Length, "uv scale and two int4s of indices" );
		var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>( constants );
		var ints = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>( constants );
		Assert.AreEqual( 1 / 8f, floats[0] );
		Assert.AreEqual( 1 / 4f, floats[1] );
		GpuTexture[] textures = [indices, strengths, irradiance, direction];
		for ( int i = 0; i < textures.Length; i++ )
			Assert.AreEqual( textures[i].ViewIndex( false, TextureViewDimension.Texture2DArray ), ints[4 + i], $"texture {i}'s array view" );

		CollectionAssert.AreEqual( Array.Empty<string>(), TakeValidationErrors() );
	}

	/// <summary>
	/// The core surfaces read lightmaps (each has lightmapped passes), complex and simple as standard, but skin and the eyes
	/// don't, as their <c>.shader</c>s had no lightmap combo; nor does a shader that isn't a surface.
	/// </summary>
	[TestMethod]
	public void SurfacesReadLightmapsButSkin()
	{
		Assert.IsTrue( SurfaceShaders.ReadsLightmaps( "shaders/standard.shader" ) );
		Assert.IsTrue( SurfaceShaders.ReadsLightmaps( "shaders/complex.shader" ) );
		Assert.IsTrue( SurfaceShaders.ReadsLightmaps( "shaders/foliage.shader" ) );
		Assert.IsFalse( SurfaceShaders.ReadsLightmaps( "shaders/skin.shader" ) );
		Assert.IsFalse( SurfaceShaders.ReadsLightmaps( "shaders/citizen_eye.shader" ) );
		Assert.IsFalse( SurfaceShaders.ReadsLightmaps( "shaders/sprite.shader" ) );
		Assert.IsFalse( SurfaceShaders.ReadsLightmaps( null ) );
	}

	static byte[] BackendParametersBytes( ShaderParameters attributes, string name ) => ((BackendParameters)attributes).Get( new StringToken( name ) ) as byte[];
}
