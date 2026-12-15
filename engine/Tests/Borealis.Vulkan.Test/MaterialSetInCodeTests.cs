using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox;

namespace BorealisVulkanTests;

/// <summary>
/// Materials a game copied and changed in code, as Borealis.Vulkan draws them (<c>BackendDevice.LoadMaterial</c> with values and
/// textures, <c>SetOnMaterial</c>): the compiled file's own values and textures, with what code set over them.
/// </summary>
[TestClass]
[DoNotParallelize]
public class MaterialSetInCodeTests : RenderGpuTest
{
	/// <summary>
	/// A texture and a tint set in code replace the file's, the file's other textures stay, and a later set lands on the same
	/// material, moving its version on. white.vmat is standard's, a surface alone: the copy is the surface with them, as the
	/// scene and the engine's own drawing draw it.
	/// </summary>
	[TestMethod]
	public void SetValuesAndTexturesGoOverTheFile()
	{
		using var backend = new BackendDevice( Device );
		const string path = "materials/default/white.vmat";
		if ( backend.Content.Find( path ) is null ) Missing.Content( $"{path} isn't built" );

		using var screen = backend.CreateTexture( new TextureDesc { Width = 4, Height = 4, Depth = 1, Format = TextureFormat.RGBA8888, Samples = 1, Mips = 1, RenderTarget = true }, "Screen" );
		using var second = backend.CreateTexture( new TextureDesc { Width = 4, Height = 4, Depth = 1, Format = TextureFormat.RGBA8888, Samples = 1, Mips = 1, RenderTarget = true }, "Second screen" );

		// The file as it draws, what code-set copies start from
		var plain = backend.LoadMaterial( path, null, null, null ) as ConvertedMaterial;
		var set = backend.LoadMaterial( path, new Dictionary<string, float[]> { ["g_vColorTint"] = [1, 0, 0, 1] }, new Dictionary<string, GpuTexture> { ["g_tColor"] = screen } ) as ConvertedMaterial;
		Assert.IsNotNull( plain, $"{path} draws as its surface" );
		Assert.IsNotNull( set, "and so does its copy with values set in code" );

		Assert.AreSame( screen, set.Texture( "g_tColor" ), "the texture set in code" );
		foreach ( var name in new[] { "g_tNormal", "g_tAmbientOcclusion" } )
		{
			Assert.IsNotNull( plain.Texture( name ), $"the file has {name}" );
			Assert.AreSame( plain.Texture( name ), set.Texture( name ), $"{name} stays the file's" );
		}

		var version = set.Version;
		backend.SetOnMaterial( set, null, new Dictionary<string, GpuTexture> { ["g_tColor"] = second } );
		Assert.AreSame( second, set.Texture( "g_tColor" ), "a later set lands on the same material" );
		Assert.AreNotEqual( version, set.Version, "and moves its version on" );
		Assert.AreNotSame( second, plain.Texture( "g_tColor" ), "the file's own material is untouched" );
	}

	/// <summary>
	/// Code that sets a value on its copy of a material every frame (the physgun's glow): each set lands and moves the
	/// material's version on, but not its state version, so its render state and feature values aren't worked out again,
	/// and neither the set nor reading them back allocates. A feature set in code still moves the state on.
	/// </summary>
	[TestMethod]
	public void AValueSetEveryFrameAllocatesNothing()
	{
		using var backend = new BackendDevice( Device );
		const string path = "materials/default/white.vmat";
		if ( backend.Content.Find( path ) is null ) Missing.Content( $"{path} isn't built" );
		if ( backend.LoadMaterial( path, new Dictionary<string, float[]> { ["g_vColorTint"] = [1, 0, 0, 1] }, null ) is not ConvertedMaterial set ) { Assert.Inconclusive( "white.vmat isn't drawn as a surface here" ); return; }

		_ = set.RenderState;
		backend.SetValueOnMaterial( set, "g_vColorTint", [0, 1, 0, 1] );
		_ = set.RenderState;

		var state = set.StateVersion;
		var version = set.Version;
		var before = GC.GetAllocatedBytesForCurrentThread();
		for ( int frame = 0; frame < 100; frame++ )
		{
			backend.SetValueOnMaterial( set, "g_vColorTint", [frame / 100f, 1, 0, 1] );
			_ = set.RenderState;
		}

		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.AreEqual( 0, allocated, "setting a value and reading the render state back allocated" );
		Assert.AreNotEqual( version, set.Version, "each set moves the version on" );
		Assert.AreEqual( state, set.StateVersion, "a value no state reads leaves the state version" );

		backend.SetFeaturesOnMaterial( set, new Dictionary<string, int> { ["F_ALPHA_TEST"] = 1 } );
		Assert.AreNotEqual( state, set.StateVersion, "a feature set in code moves the state on" );
		Assert.IsTrue( set.RenderState.AlphaTest, "and the render state follows it" );
	}

	/// <summary>
	/// The material editor's live edit: a value set on a loaded file lands on the file's own material, which every draw of
	/// the file holds, and on its two-sided copy, moving each one's version on; a file not loaded is left alone. Setting it
	/// every frame (a slider dragged) allocates nothing.
	/// </summary>
	[TestMethod]
	public void AValueSetOnALoadedFileReachesItsDrawsWithoutAllocating()
	{
		using var backend = new BackendDevice( Device );
		const string path = "materials/default/white.vmat";
		if ( backend.Content.Find( path ) is null ) Missing.Content( $"{path} isn't built" );
		Assert.IsFalse( backend.SetValueOnLoadedMaterial( path, "g_flMetalness", [1, 0, 0, 0] ), "a file not loaded is left alone" );

		if ( backend.LoadMaterial( path ) is not ConvertedMaterial shared || backend.LoadTwoSidedMaterial( path ) is not ConvertedMaterial twoSided ) { Assert.Inconclusive( "white.vmat isn't drawn as a surface here" ); return; }
		Assert.AreSame( shared, backend.LoadMaterial( path ), "every draw of the file holds one material" );

		var (version, twoSidedVersion) = (shared.Version, twoSided.Version);
		Assert.IsTrue( backend.SetValueOnLoadedMaterial( path, "g_flMetalness", [0.25f, 0, 0, 0] ) );
		Assert.AreEqual( 0.25f, shared.FloatValue( "g_flMetalness" ) );
		Assert.AreEqual( 0.25f, twoSided.FloatValue( "g_flMetalness" ), "the two-sided copy takes it too" );
		Assert.AreNotEqual( version, shared.Version, "the material's version moves on" );
		Assert.AreNotEqual( twoSidedVersion, twoSided.Version, "and the copy's" );

		_ = shared.RenderState;
		var before = GC.GetAllocatedBytesForCurrentThread();
		for ( int frame = 0; frame < 100; frame++ )
		{
			backend.SetValueOnLoadedMaterial( path, "g_flMetalness", [frame / 100f, 0, 0, 0] );
			_ = shared.RenderState;
		}

		Assert.AreEqual( 0, GC.GetAllocatedBytesForCurrentThread() - before, "a value set every frame allocated" );
		Assert.AreEqual( 0.99f, shared.FloatValue( "g_flMetalness" ) );
	}

	/// <summary>
	/// A material made in code from a shader alone (complex, which standard stands for, as <c>Material.Create</c> makes one) is
	/// the surface with its defaults, every texture the error texture as the shader's raw material had, until code sets one; a
	/// feature set in code reaches its field, and setting none takes it back.
	/// </summary>
	[TestMethod]
	public void RawMaterialsOfASurfaceAloneAreTheSurface()
	{
		using var backend = new BackendDevice( Device );
		if ( backend.CreateRawMaterial( "raw complex", "shaders/complex.shader" ) is not ConvertedMaterial raw ) { Assert.Inconclusive( "standard isn't drawn as a surface here" ); return; }

		Assert.AreSame( backend.ErrorTexture, raw.Texture( "g_tNormal" ), "an unset texture is the error texture" );
		using var screen = backend.CreateTexture( new TextureDesc { Width = 4, Height = 4, Depth = 1, Format = TextureFormat.RGBA8888, Samples = 1, Mips = 1 }, "Colour" );
		backend.SetOnMaterial( raw, null, new Dictionary<string, GpuTexture> { ["g_tColor"] = screen } );
		Assert.AreSame( screen, raw.Texture( "g_tColor" ), "a texture set in code" );

		Assert.IsFalse( raw.RenderState.AlphaTest );
		backend.SetFeaturesOnMaterial( raw, new Dictionary<string, int> { ["F_ALPHA_TEST"] = 1 } );
		Assert.IsTrue( raw.RenderState.AlphaTest, "a feature set in code" );
		backend.SetFeaturesOnMaterial( raw, null );
		Assert.IsFalse( raw.RenderState.AlphaTest, "and taken back" );
	}

	/// <summary>
	/// vertex_color's materials name their colour <c>g_tColor2</c> (the numbered variant its .shader declared): the surface's
	/// <c>Color</c> takes it, where it was left empty and drew black.
	/// </summary>
	[TestMethod]
	public void NumberedTextureVariantsFillTheirField()
	{
		using var backend = new BackendDevice( Device );
		const string path = "materials/default/vertex_color.vmat";
		if ( backend.Content.Find( path ) is null ) Missing.Content( $"{path} isn't built" );
		if ( backend.LoadMaterial( path ) is not ConvertedMaterial material ) { Assert.Inconclusive( "vertex_color isn't drawn as a surface here" ); return; }

		Assert.IsNotNull( material.Texture( "g_tColor2" ), "the surface's Color is the material's g_tColor2" );
	}

	/// <summary>
	/// A material made in code from a shader (foliage, as <c>Material.Create</c> makes one) with the cut-out rail as its
	/// colour and alpha testing set in code (<c>SetFeature</c>) draws with the feature: it alpha tests, and a box drawn with
	/// it leaves the clear showing through the rail's holes, where the same material without the feature covers them. The
	/// textures code didn't set are native's for a raw material: the error texture. foliage is a surface alone: the made
	/// material is the surface, as the scene and the engine's own drawing draw it.
	/// </summary>
	[TestMethod]
	public void AFeatureSetInCodeDraws()
	{
		using var backend = new BackendDevice( Device );
		// The rail material's colour, whatever its generated texture is called
		const string rail = "materials/dev/simple/simple_rail_32.vmat";
		if ( backend.Content.Find( rail ) is null ) Missing.Content( "The rail isn't built" );
		var color = (backend.LoadMaterial( rail ) as ConvertedMaterial)?.Texture( "g_tColor" );
		Assert.IsNotNull( color, "the rail's colour" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( 160, 160 ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Feature set in code" );
			var textures = new Dictionary<string, GpuTexture> { ["g_tColor"] = color };

			int Covered( IReadOnlyDictionary<string, int> features, out ConvertedMaterial made )
			{
				made = backend.CreateRawMaterial( "Made in code", "shaders/foliage.shader" ) as ConvertedMaterial;
				if ( made is null ) Assert.Inconclusive( "foliage isn't drawn as a surface here" );
				backend.SetOnMaterial( made, null, textures );
				backend.SetFeaturesOnMaterial( made, features );

				var world = new RenderWorld();
				world.Lighting.SunShadowCascades = 0;
				var box = ObjectAttributeTests.BoxMesh( backend, made );
				var draw = box.DrawsForLod( 0 )[0] with { AlphaTest = made.IsAlphaTest };
				world.Add( new MeshObject( new RenderMesh( box.Geometry, box.Bounds, [[draw]] ), Transform.Zero ) );

				var view = new RenderView { Name = "Feature set in code", FieldOfView = 60, ZNear = 4, ZFar = 4000, ClearColor = new Color( 1, 0, 1 ), Viewport = new Rect( 0, 0, 160, 160 ) };
				view.Position = new Vector3( -200, 0, 0 );
				view.Rotation = Rotation.LookAt( Vector3.Forward );

				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Resolved );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );

				// Pixels (RGBA16F) that aren't the magenta clear
				var covered = 0;
				for ( int i = 0; i + 8 <= pixels.Length; i += 8 )
				{
					var r = (float)BitConverter.ToHalf( pixels, i );
					var g = (float)BitConverter.ToHalf( pixels, i + 2 );
					var b = (float)BitConverter.ToHalf( pixels, i + 4 );
					if ( MathF.Abs( r - 1 ) + g + MathF.Abs( b - 1 ) > 0.05f ) covered++;
				}

				return covered;
			}

			var solid = Covered( null, out var plain );
			var cut = Covered( new Dictionary<string, int> { ["F_ALPHA_TEST"] = 1 }, out var alphaTested );

			Assert.AreSame( color, plain.Texture( "g_tColor" ), "the colour set in code" );
			Assert.AreSame( backend.ErrorTexture, plain.Texture( "g_tNormal" ), "a texture nothing set is native's error texture" );
			Assert.IsFalse( plain.IsAlphaTest, "without the feature it doesn't alpha test" );
			Assert.IsTrue( alphaTested.IsAlphaTest, "with it set in code it does" );
			Assert.IsTrue( solid > 160 * 160 / 10, $"the box covers {solid} pixels" );
			Assert.IsTrue( cut < solid * 9 / 10, $"the rail's holes show the clear: {cut} pixels covered against {solid}" );

			// Set again later: the same material takes it back
			var version = alphaTested.Version;
			backend.SetFeaturesOnMaterial( alphaTested, null );
			Assert.IsFalse( alphaTested.IsAlphaTest, "clearing the features set in code goes back to the shader's" );
			Assert.AreNotEqual( version, alphaTested.Version, "and its record changes" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}
}
