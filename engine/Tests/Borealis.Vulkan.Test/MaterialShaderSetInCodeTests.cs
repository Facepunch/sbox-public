using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Materials;
using Borealis.Slang;
using Sandbox;

namespace BorealisVulkanTests;

/// <summary>
/// A material a game copied and changed in code takes the route its file takes (<c>BackendDevice.LoadMaterial</c> with
/// values): a value set never moves it between its surface and its <c>.shader</c>, a shader set in code (<c>Material.Shader</c>)
/// is the file's values on that shader, and a value set in code hides the file's whatever kind of value the file has.
/// </summary>
[TestClass]
[DoNotParallelize]
public class MaterialShaderSetInCodeTests : RenderGpuTest
{
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void NumberedTextureWithItsOwnFieldDoesNotOverwriteBase( bool explicitSource )
	{
		using var backend = new BackendDevice( Device );
		var layout = Borealis.Slang.MaterialLayout.Create( "Transition", [
			new MaterialField( "Color", MaterialFieldKind.Texture2D, 1, 0, null, null, null, null, true ),
			new MaterialField( "Color2", MaterialFieldKind.Texture2D, 1, 0, null, null, null, null, true ) { Source = explicitSource ? "g_tOther" : null },
		] );
		var file = new MaterialFile
		{
			Name = "transition",
			Shader = "shaders/transition.shader",
			Ints = new Dictionary<string, int>(),
			Floats = new Dictionary<string, float>(),
			Vectors = new Dictionary<string, float[]>(),
			IntAttributes = new Dictionary<string, int>(),
			Textures = new Dictionary<string, string> { [explicitSource ? "g_tOther" : "g_tColor2"] = "sand" },
		};
		var shader = new CompiledShader { Name = "Transition", Material = layout, Path = file.Shader, Passes = new Dictionary<string, CompiledPass>() };
		using var material = ConvertedMaterial.Create( shader, file, file.Name, _ => backend.ErrorTexture );
		Assert.AreEqual( 1, material.TexturesTaken( file ).Count() );
		Assert.IsNull( material.Texture( "g_tColor" ) );
		Assert.AreSame( backend.ErrorTexture, material.Texture( "g_tColor2" ) );
		using var grass = backend.CreateTexture( new TextureDesc { Width = 4, Height = 4, Depth = 1, Format = TextureFormat.RGBA8888, Samples = 1, Mips = 1, RenderTarget = true }, "Grass" );
		Assert.IsTrue( material.Set( "g_tColor", grass ) );
		using var sand = backend.CreateTexture( new TextureDesc { Width = 4, Height = 4, Depth = 1, Format = TextureFormat.RGBA8888, Samples = 1, Mips = 1, RenderTarget = true }, "Sand" );
		Assert.IsTrue( material.Set( "g_tColor2", sand ) );
		Assert.AreSame( sand, material.Texture( "g_tColor2" ) );
		Assert.AreSame( grass, material.Texture( "g_tColor" ) );
		material.ResetTexture( "g_tColor2" );
		Assert.AreSame( grass, material.Texture( "g_tColor" ) );
		Assert.AreSame( backend.ErrorTexture, material.Texture( "g_tColor2" ) );
	}

	/// <summary>
	/// water.vmat's shader is both a standalone module and a surface (water_surface): the file draws as the surface, and so
	/// does its copy with a tint set in code, where it was the module's material. What draws where the surface can't (its
	/// <c>.shader</c> material) has the tint too, and takes later sets.
	/// </summary>
	[TestMethod]
	public void ACopyWithValuesTakesItsFilesRoute()
	{
		using var backend = new BackendDevice( Device );
		const string path = "materials/water/water.vmat";
		if ( backend.Content.Find( path ) is null ) Missing.Content( $"{path} isn't built" );
		if ( backend.LoadMaterial( path ) is not ConvertedMaterial ) { Assert.Inconclusive( "water isn't drawn as a surface here" ); return; }

		var copy = backend.LoadMaterial( path, new Dictionary<string, float[]> { ["g_vColorTint"] = [1, 0, 0, 1] }, null, $"{path} (set in code)" );
		Assert.IsInstanceOfType<ConvertedMaterial>( copy, "the copy draws as its file does, as the surface" );

		var fallback = ((ConvertedMaterial)copy).Fallback;
		Assert.IsNotNull( fallback?.Shader, "its .shader material draws where the surface can't" );
		CollectionAssert.AreEqual( new float[] { 1, 0, 0, 1 }, fallback.Value( "g_vColorTint" ), "with the value set in code" );

		backend.SetValueOnMaterial( copy, "g_vColorTint", [0, 1, 0, 1] );
		CollectionAssert.AreEqual( new float[] { 0, 1, 0, 1 }, fallback.Value( "g_vColorTint" ), "and a later set" );
	}

	/// <summary>
	/// An int the file sets is what its readers find first (<see cref="MaterialFile.Value"/>): a value code sets of the same
	/// name takes its place, where the file's int hid it.
	/// </summary>
	[TestMethod]
	public void AValueSetInCodeHidesTheFilesInt()
	{
		var file = new MaterialFile
		{
			Name = "ints",
			Shader = "shaders/complex.shader",
			Ints = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase ) { ["g_nCount"] = 3, ["F_ALPHA_TEST"] = 1 },
			Floats = new Dictionary<string, float>( StringComparer.OrdinalIgnoreCase ) { ["g_flScale"] = 2 },
			Vectors = new Dictionary<string, float[]>( StringComparer.OrdinalIgnoreCase ),
			Textures = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase ),
			IntAttributes = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase ),
		};

		var set = BackendDevice.WithValues( file, new Dictionary<string, float[]>( StringComparer.OrdinalIgnoreCase ) { ["g_nCount"] = [7, 0, 0, 0], ["g_flScale"] = [5, 0, 0, 0] } );
		Assert.AreEqual( 7, set.Value( "g_nCount" )[0], "the int set in code" );
		Assert.AreEqual( 5, set.Value( "g_flScale" )[0], "a float set in code" );
		Assert.AreEqual( 1, set.Value( "F_ALPHA_TEST" )[0], "the file's other ints stay" );
		Assert.AreEqual( 3, file.Value( "g_nCount" )[0], "the file itself is untouched" );
	}

	/// <summary>
	/// A copy of white.vmat (standard's) switched to glass in code is the file's values on glass: it's translucent, and a box
	/// of it draws exactly as one of the file made with glass as its shader does, and not as the copy left on its own shader.
	/// </summary>
	[TestMethod]
	public void ACopySwitchedToGlassDrawsAsGlass()
	{
		using var backend = new BackendDevice( Device ) { GpuDriven = false };
		const string path = "materials/default/white.vmat";
		if ( backend.Content.TryRead( path ) is not { } data ) { Missing.Content( $"{path} isn't built" ); return; }

		var tint = new Dictionary<string, float[]> { ["g_vColorTint"] = [1, 1, 1, 1] };
		var opaque = backend.LoadMaterial( path, tint, null, $"{path} (set in code)" );
		var glass = backend.LoadMaterial( path, tint, null, $"{path} (set in code)", "shaders/glass.shader" );
		Assert.IsFalse( opaque.IsTranslucent, "white.vmat's copy is opaque" );
		Assert.IsTrue( glass.IsTranslucent, $"switched to glass it's translucent ({glass.GetType().Name})" );

		// The file as if it had been made with glass
		var file = MaterialFile.Read( data );
		var asGlass = new MaterialFile { Name = file.Name, Shader = "shaders/glass.shader", Ints = file.Ints, Floats = file.Floats, Vectors = new Dictionary<string, float[]>( file.Vectors, StringComparer.OrdinalIgnoreCase ) { ["g_vColorTint"] = [1, 1, 1, 1] }, Textures = file.Textures, IntAttributes = file.IntAttributes, ShaderVersion = file.ShaderVersion };
		var reference = backend.LoadMaterial( "white on glass", asGlass );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( 160, 160 ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Shader set in code" );
			var wall = backend.CreateMaterial( "Green wall", new Color( 0.05f, 0.9f, 0.05f ) );

			byte[] Draw( GpuMaterial material )
			{
				var world = new RenderWorld();
				world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
				world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
				world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
				world.Lighting.SunShadowCascades = 0;
				world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, wall ), new Transform( new Vector3( 400, 0, 0 ), Rotation.Identity, 6 ) ) );
				world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), Transform.Zero ) { WantsFrameBufferCopy = material.IsTranslucent } );

				var view = new RenderView { Name = "Shader set in code", FieldOfView = 60, ZNear = 4, ZFar = 4000, ClearColor = new Color( 1, 0, 1 ), Viewport = new Rect( 0, 0, 160, 160 ) };
				view.Position = new Vector3( -200, 0, 0 );
				view.Rotation = Rotation.LookAt( Vector3.Forward );

				byte[] pixels = null;
				for ( int frame = 0; frame < 3; frame++ )
				{
					backend.BeginFrame();
					RenderHost.Current.NextFrame();
					system.Render( world, view, target );
					Device.WaitIdle();
					var (texture, layout) = BackendDevice.Unwrap( target.Resolved );
					pixels = ReadBack( texture, layout );
					BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );
				}

				return pixels;
			}

			// Pixels of the box's middle (its front face fills it from 200 units away) that differ
			static int Differ( byte[] a, byte[] b )
			{
				var differ = 0;
				for ( int y = 60; y < 100; y++ )
				{
					for ( int x = 60; x < 100; x++ )
					{
						var i = (y * 160 + x) * 8;
						if ( !a.AsSpan( i, 8 ).SequenceEqual( b.AsSpan( i, 8 ) ) ) differ++;
					}
				}

				return differ;
			}

			var drawnOpaque = Draw( opaque );
			var drawnGlass = Draw( glass );
			var drawnReference = Draw( reference );
			Assert.AreEqual( 0, Differ( drawnGlass, drawnReference ), "the copy switched to glass draws as the file made with glass" );
			Assert.IsTrue( Differ( drawnGlass, drawnOpaque ) > 40 * 40 * 9 / 10, "and not as the copy on standard" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}
}
