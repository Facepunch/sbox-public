using Borealis;
using Borealis.Features;
using Sandbox;
using Borealis.Gpu;
using Borealis.Vulkan;
using BorealisVulkanSample;

namespace BorealisVulkanTests;

/// <summary>
/// Borealis's own renderer, unmodified, rendering through Borealis.Vulkan (<c>Borealis.Backend</c>), offscreen.
/// </summary>
[TestClass]
[DoNotParallelize]
public class BackendTests : RenderGpuTest
{
	/// <summary>
	/// The sample's world through a whole Borealis frame: the sky is the view's clear colour, the ground and objects are lit
	/// by the sun, something stands in shadow, and the depth prepass, shadow maps and forward pass all drew.
	/// </summary>
	[TestMethod]
	public void RenderSystemDrawsTheWorld()
	{
		const int width = 640, height = 400;
		using var scene = new BorealisScene( Device );

		Device.BeginFrame();
		var (_, _, color) = scene.Render( width, height, 1.0f );
		var stats = scene.Stats;
		Device.WaitIdle();

		var pixels = ToRgba8( ReadBack( Borealis.Backend.BackendDevice.Unwrap( color ).Texture, Borealis.Backend.BackendDevice.Unwrap( color ).Layout ), width, height );
		Save( pixels, width, height, "borealis-scene" );

		Assert.IsTrue( stats.Draws > 0, "forward drew" );
		Assert.IsTrue( stats.DepthDraws > 0, "the prepass drew" );
		Assert.IsTrue( stats.ShadowDraws > 0, "shadow maps drew" );

		// Sky at the top, ground below it
		var sky = Pixel( pixels, width, width / 2, 2 );
		var ground = Pixel( pixels, width, width / 2, height - 3 );
		Assert.IsTrue( sky.B > sky.R, $"sky is the clear colour: {sky}" );
		Assert.AreNotEqual( sky, ground, "the ground is drawn" );

		// Lit and shadowed ground: the brightest and darkest ground-coloured pixels differ a lot
		int brightest = 0, darkest = 255;
		for ( int y = height / 2; y < height; y++ )
		{
			for ( int x = 0; x < width; x++ )
			{
				var p = Pixel( pixels, width, x, y );
				if ( Math.Abs( p.R - p.G ) > 12 || Math.Abs( p.G - p.B ) > 24 ) continue;
				brightest = Math.Max( brightest, p.G );
				darkest = Math.Min( darkest, p.G );
			}
		}

		Assert.IsTrue( brightest - darkest > 60, $"sunlit and shadowed ground: {darkest}..{brightest}" );
	}

	/// <summary>
	/// Frames keep coming without growing memory once warm: Borealis's upload rings, the backend's constants and the
	/// device's frame ring all recycle.
	/// </summary>
	[TestMethod]
	public void FramesSettle()
	{
		using var scene = new BorealisScene( Device );
		long reserved = 0;

		for ( int frame = 0; frame < 40; frame++ )
		{
			Device.BeginFrame();
			scene.Render( 320, 200, frame / 30f );
			if ( frame == 20 ) reserved = Device.MemoryUsage.Reserved;
		}

		Device.WaitIdle();
		Assert.AreEqual( reserved, Device.MemoryUsage.Reserved );
	}

	/// <summary>
	/// s&amp;box's compiled models (<c>.vmdl_c</c>) read and drawn by Borealis through Borealis.Vulkan: each, alone in front of
	/// the camera and lit by the sun, covers the middle of the frame with something that isn't the clear colour, every
	/// one of its LOD 0 draws is drawn, and validation stays clean. The citizen is skinned and draws in its bind pose.
	/// </summary>
	[TestMethod]
	[DataRow( "models/dev/box.vmdl" )]
	[DataRow( "models/dev/gordon_at_desk.vmdl" )]
	[DataRow( "models/citizen_props/trashcan01.vmdl" )]
	[DataRow( "models/citizen/citizen.vmdl" )]
	public void CompiledModelDraws( string path )
	{
		const int width = 256, height = 256;
		var backend = new Borealis.Backend.BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new Borealis.Backend.BackendRenderHost( backend );
		var system = new RenderSystem { ParallelRecording = false };
		ViewTarget target = null;

		try
		{
			var mesh = backend.LoadModel( path );
			if ( mesh is null ) Missing.Content( $"{path} isn't built" );

			var clear = new Color( 0.1f, 0.2f, 0.9f );
			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( -0.4f, 0.6f, -0.7f ).Normal;
			world.Lighting.AmbientColor = new Color( 0.2f, 0.2f, 0.2f, 1 );
			world.Add( new MeshObject( mesh, Transform.Zero ) );

			var view = new RenderView { Name = "Model", FieldOfView = 60, ClearColor = clear, Viewport = new Rect( 0, 0, width, height ) };
			var size = mesh.Bounds.Size.Length;
			view.Rotation = Rotation.From( 20, 160, 0 );
			view.Position = mesh.Bounds.Center - view.Rotation.Forward * size * 1.2f;
			view.ZNear = size * 0.05f;
			view.ZFar = size * 10;

			target = ViewTarget.Create( new Vector2Int( width, height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Model" );
			Device.BeginFrame();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target );
			Device.WaitIdle();

			var (texture, layout) = Borealis.Backend.BackendDevice.Unwrap( target.Color );
			var pixels = ToRgba8( ReadBack( texture, layout ), width, height );
			Save( pixels, width, height, $"model-{System.IO.Path.GetFileNameWithoutExtension( path )}" );

			Assert.AreEqual( mesh.Draws.Count, system.Stats.Draws, "every LOD 0 draw drew" );
			var background = Pixel( pixels, width, 0, 0 );
			var covered = 0;
			for ( int y = height / 4; y < height * 3 / 4; y++ )
			{
				for ( int x = width / 4; x < width * 3 / 4; x++ )
				{
					if ( Pixel( pixels, width, x, y ) != background ) covered++;
				}
			}

			Assert.IsTrue( covered > width * height / 32, $"the model covers {covered} pixels of the middle quarter" );
		}
		finally
		{
			Device.WaitIdle();
			target?.Dispose();
			system.Dispose();
			backend.Dispose();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A material that isn't there draws as the error material (a map's mesh whose material isn't installed), as native's
	/// resource system binds it, under its own name, in every layer; no name still draws nothing.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void MissingMaterialsDrawAsTheErrorMaterial( bool modelDraw )
	{
		using var backend = new Borealis.Backend.BackendDevice( Device );
		if ( backend.Content.Find( Borealis.Backend.BackendDevice.ErrorMaterial ) is null ) { Missing.Content( "No compiled error material" ); return; }

		const string path = "materials/not_installed/missing_for_test.vmat";
		int resolves = 0;
		backend.Surfaces.ConvertShaders = true;
		backend.Content.Resolve = compiled =>
		{
			if ( compiled == path + "_c" ) resolves++;
			return null;
		};
		var missing = (Borealis.Backend.BackendMaterial)(modelDraw ? backend.ModelMaterial( path ) : backend.LoadMaterial( path ));
		Assert.AreEqual( 1, resolves, "surface conversion and fallback resolve the missing material only once" );
		Assert.IsNotNull( missing.Shader, "drawn with the error shader" );
		StringAssert.Contains( missing.File.Shader, "error.shader" );
		Assert.IsNotNull( missing.Shader.Mode( "Forward" ), "the error shader draws in every layer, with its one mode" );
		Assert.IsNotNull( missing.Shader.Mode( "Depth" ) );
		Assert.AreEqual( path, missing.Name );
		StringAssert.Contains( backend.MaterialFallbacks.GetValueOrDefault( path ) ?? "", "isn't built", "said for censuses" );

		Assert.IsNull( ((Borealis.Backend.BackendMaterial)backend.LoadMaterial( "" )).Shader );
	}

	/// <summary>
	/// A model's draw whose material slot names nothing (Falls' runtime meshes) draws nothing, as an empty name does, rather than
	/// throwing from the material bookkeeping and stopping the frame's scene preparation every frame.
	/// </summary>
	[TestMethod]
	public void ADrawWithNoMaterialPathDrawsNothing()
	{
		using var backend = new Borealis.Backend.BackendDevice( Device );

		Assert.IsNull( ((Borealis.Backend.BackendMaterial)backend.LoadMaterial( null )).Shader );
		Assert.AreSame( backend.LoadMaterial( "" ), backend.ModelMaterial( null ), "the empty name's material" );
		backend.ReleaseModelMaterial( null );
	}

	/// <summary>
	/// A material that's there but whose shader isn't (S&amp;Business's bucket water names <c>shaders/quake_water.shader</c>,
	/// which its package doesn't ship) draws as the error material too, as native's material system gives it the error
	/// shader; one whose shader loads keeps its own.
	/// </summary>
	[TestMethod]
	public void MaterialsWhoseShaderIsMissingDrawAsTheErrorMaterial()
	{
		using var backend = new Borealis.Backend.BackendDevice( Device );
		if ( backend.Content.Find( Borealis.Backend.BackendDevice.ErrorMaterial ) is null ) { Missing.Content( "No compiled error material" ); return; }

		static Borealis.Source2.Materials.MaterialFile File( string shader ) => new()
		{
			Name = "materials/test/shader_for_test.vmat",
			Shader = shader,
			Ints = new Dictionary<string, int>(),
			Floats = new Dictionary<string, float>(),
			Vectors = new Dictionary<string, float[]>(),
			Textures = new Dictionary<string, string>(),
			IntAttributes = new Dictionary<string, int>(),
		};

		// As the .shader draws it: a surface standing in for a shader keeps the material as its fallback
		Borealis.Backend.BackendMaterial Load( string path, string shader ) => backend.LoadMaterial( path, File( shader ) ) is var loaded && loaded is Borealis.Backend.SurfaceMaterial surface ? (Borealis.Backend.BackendMaterial)surface.Fallback : (Borealis.Backend.BackendMaterial)loaded;

		var water = Load( "materials/test/missing_shader_for_test.vmat", "shaders/not_shipped_for_test.shader" );
		Assert.IsNotNull( water.Shader, "drawn with the error shader" );
		StringAssert.Contains( water.File.Shader, "error.shader" );
		Assert.IsNotNull( water.Shader.Mode( "Forward" ), "the error shader draws in every layer" );
		Assert.AreEqual( "materials/test/missing_shader_for_test.vmat", water.Name );
		StringAssert.Contains( backend.MaterialFallbacks.GetValueOrDefault( "materials/test/missing_shader_for_test.vmat" ) ?? "", "shaders/not_shipped_for_test.shader won't load", "said for censuses" );

		var unlit = Load( "materials/test/unlit_for_test.vmat", "shaders/unlit.shader" );
		StringAssert.Contains( unlit.Shader?.Name ?? "", "unlit", "a shader that loads is kept" );
		Assert.IsFalse( backend.MaterialFallbacks.ContainsKey( "materials/test/unlit_for_test.vmat" ), "nor said to fall back" );
	}

	/// <summary>
	/// A translucent standard surface casts no shadow (it has no translucent depth pass), so once its program has compiled the
	/// shadow and depth passes leave its draws out rather than try each and record nothing (a trash pile's on Flatgrass did
	/// every frame).
	/// </summary>
	[TestMethod]
	public void TranslucentSurfacesWithNoDepthPassArentTriedInDepthPasses()
	{
		using var backend = new Borealis.Backend.BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new Borealis.Backend.BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( 160, 100 ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Translucent depth test" );
			// As the trash pile's: standard, translucent (a surface alone: no .shader to draw its depth instead)
			var material = backend.LoadMaterial( "materials/test/translucent_standard_for_test.vmat", new Borealis.Source2.Materials.MaterialFile
			{
				Name = "materials/test/translucent_standard_for_test.vmat",
				Shader = "shaders/standard.shader",
				Ints = new Dictionary<string, int> { ["F_TRANSLUCENT"] = 1 },
				Floats = new Dictionary<string, float>(),
				Vectors = new Dictionary<string, float[]>(),
				Textures = new Dictionary<string, string>(),
				IntAttributes = new Dictionary<string, int>(),
			} );
			Assert.IsTrue( material.IsTranslucent, "a translucent standard material draws translucent" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = Color.White;
			world.Lighting.SunShadowCascades = 1;
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( Vector3.Zero, Rotation.Identity, 2 ) ) );
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, backend.CreateMaterial( "Translucent depth test floor", Color.White ) ), new Transform( new Vector3( 0, 0, -120 ), Rotation.Identity, new Vector3( 10, 10, 0.2f ) ) ) );

			var view = new RenderView { Name = "Translucent depth test", FieldOfView = 60, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, 160, 100 ) };
			view.Position = new Vector3( -300, 0, 100 );
			view.Rotation = Rotation.LookAt( -view.Position );

			void Frame()
			{
				Device.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
			}

			// Its program compiles on a worker after its first draw
			for ( int i = 0; i < 600 && !material.DrawsNoDepth; i++ )
			{
				Frame();
				System.Threading.Thread.Sleep( 10 );
			}

			Assert.IsTrue( material.DrawsNoDepth, "a compiled translucent standard surface has no depth pass of its own" );

			backend.TimeDraws = true;
			backend.DrawTimes.Reset();
			Frame();
			backend.TimeDraws = false;
			lock ( backend.DrawTimes.Failed )
			{
				Assert.AreEqual( 0, backend.DrawTimes.Failed.GetValueOrDefault( material.Name ), $"no draw of it recorded nothing: {string.Join( ", ", backend.DrawTimes.FailedModes.Select( f => $"{f.Value} {f.Key.Material} ({Borealis.Backend.BackendContext.ModeNameOf( f.Key.Mode )})" ) )}" );
			}

			Assert.IsTrue( backend.DrawTimes.Draws > 0, "the frame drew" );
		}
		finally
		{
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A mesh drawn with a material that isn't there shows as native's does: the error shader's dark red, in the forward pass.
	/// </summary>
	[TestMethod]
	public void MissingMaterialsDrawRed()
	{
		const int width = 160, height = 100;
		using var backend = new Borealis.Backend.BackendDevice( Device );
		if ( backend.Content.Find( Borealis.Backend.BackendDevice.ErrorMaterial ) is null ) { Missing.Content( "No compiled error material" ); return; }

		var previousHost = RenderHost.Current;
		RenderHost.Current = new Borealis.Backend.BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( width, height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Error material test" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, backend.LoadMaterial( "materials/not_installed/missing_for_test.vmat" ) ), new Transform( Vector3.Zero, Rotation.Identity, 2 ) ) );

			var view = new RenderView { Name = "Error material test", FieldOfView = 60, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, width, height ) };
			view.Position = new Vector3( -200, 0, 0 );
			view.Rotation = Rotation.LookAt( Vector3.Forward );

			Device.BeginFrame();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target );
			Device.WaitIdle();
			var (texture, layout) = Borealis.Backend.BackendDevice.Unwrap( target.Resolved );
			var pixels = ToRgba8( ReadBack( texture, layout ), width, height );
			Borealis.Backend.BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );

			// Its checker pulses with time, but its dark squares are always red and nothing is any other colour
			int red = 0, green = 0, blue = 0;
			for ( int i = 0; i < pixels.Length; i += 4 )
			{
				red = Math.Max( red, pixels[i] );
				green = Math.Max( green, pixels[i + 1] );
				blue = Math.Max( blue, pixels[i + 2] );
			}

			Assert.IsTrue( red > 10 && green < 4 && blue < 4, $"the box draws {red},{green},{blue} at most, not red" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A segment's list lent to the engine's drawing (a custom object's segment, which may draw no mesh before it) has the
	/// frame's view set bound, so lit shaders drawn there read the view's lights, sun and ambient, not the placeholders.
	/// </summary>
	[TestMethod]
	public void LentSegmentsBindTheViewSet()
	{
		using var backend = new Borealis.Backend.BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new Borealis.Backend.BackendRenderHost( backend );
		try
		{
			using var frame = new Borealis.Backend.BackendContext( backend, null );
			using var segment = new Borealis.Backend.BackendContext( backend, frame );

			Device.BeginFrame();
			frame.Begin();
			frame.WriteViewSet();
			var viewSet = frame.Lend().BoundViewSet;
			Assert.AreNotEqual( 0ul, viewSet, "the frame binds its view set" );

			segment.BeginSegment( frame, null );
			Assert.AreEqual( viewSet, segment.Lend().BoundViewSet, "the segment's lent list binds the frame's view set" );

			frame.Submit();
			segment.Submit();
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>Half-float RGBA to 8-bit sRGB, for looking at.</summary>
	static byte[] ToRgba8( byte[] halfs, int width, int height )
	{
		var pixels = new byte[width * height * 4];
		for ( int i = 0; i < width * height * 4; i++ )
		{
			var linear = (float)BitConverter.ToHalf( halfs, i * 2 );
			var encoded = (i & 3) == 3 ? linear : linear <= 0.0031308f ? linear * 12.92f : 1.055f * MathF.Pow( linear, 1 / 2.4f ) - 0.055f;
			pixels[i] = (byte)Math.Clamp( encoded * 255 + 0.5f, 0, 255 );
		}

		return pixels;
	}

	/// <summary>
	/// Any material is two-sided by its <c>F_RENDER_BACKFACES</c>, whatever its shader's render state culls: depth_only's
	/// culling follows a draw's combo, not the feature, yet a material of it that sets the feature draws its variant's
	/// two-sided twin, which shares its stages and differs only in culling. Its depth stays on the fast path, which takes the
	/// depth-only material's copy that draws both faces.
	/// </summary>
	[TestMethod]
	public void MaterialsDrawTwoSidedByTheirRenderBackfacesWhateverTheirShaderCulls()
	{
		using var backend = new Borealis.Backend.BackendDevice( Device );
		if ( backend.CreateRawMaterial( "Two-sided test", "shaders/depth_only.shader" ) is not Borealis.Backend.BackendMaterial { Shader: not null } material )
		{
			Missing.Content( "No compiled depth_only shader" );
			return;
		}

		var culled = material.Variant( backend.Shaders, "Depth", "Depth", static _ => null, static _ => null );
		Assert.AreEqual( CullMode.Back, culled.State.Cull, "depth_only culls by default" );
		Assert.IsFalse( material.DrawsTwoSided );
		var fastPath = material.ShadowFastPath;

		var twin = culled.TwoSided;
		Assert.AreEqual( CullMode.None, twin.State.Cull, "the twin doesn't cull" );
		Assert.AreSame( culled.Vertex, twin.Vertex, "the same vertex stage" );
		Assert.AreSame( culled.Pixel, twin.Pixel, "the same pixel stage" );
		Assert.AreSame( culled.Sets, twin.Sets, "the same binding layouts" );
		Assert.AreEqual( culled.State.DepthWrite, twin.State.DepthWrite, "the rest of its state is the same" );
		Assert.AreSame( twin, culled.TwoSided, "made once" );
		Assert.AreSame( twin, twin.TwoSided, "a variant that doesn't cull is its own" );

		backend.SetFeaturesOnMaterial( material, new Dictionary<string, int> { ["F_RENDER_BACKFACES"] = 1 } );
		Assert.IsTrue( material.DrawsTwoSided, "set in code" );
		Assert.AreEqual( CullMode.None, material.Variant( backend.Shaders, "Depth", "Depth", static _ => null, static _ => null ).State.Cull, "its variants are two-sided" );
		Assert.AreEqual( fastPath, material.ShadowFastPath, "its depth stays on the fast path" );

		backend.SetFeaturesOnMaterial( material, null );
		Assert.IsFalse( material.DrawsTwoSided, "and taken back" );
		Assert.AreEqual( CullMode.Back, material.Variant( backend.Shaders, "Depth", "Depth", static _ => null, static _ => null ).State.Cull );
	}

	/// <summary>
	/// The fast path's depth-only material has a copy that draws both faces, for two-sided materials' depth: the same
	/// material, its variants the culled one's twins. Which one a material takes follows its two-sidedness, and a change of
	/// it moves the epoch that lists made from every material's choice ask again by.
	/// </summary>
	[TestMethod]
	public void TwoSidedMaterialsTakeTheDepthOnlyMaterialThatDrawsBothFaces()
	{
		using var backend = new Borealis.Backend.BackendDevice( Device );
		if ( MeshRenderFeature.LoadDepthOnly( backend ) is not Borealis.Backend.BackendMaterial { Shader: not null } culled )
		{
			Missing.Content( "No compiled depth_only material" );
			return;
		}

		var twoSided = MeshRenderFeature.LoadDepthOnlyTwoSided( backend, culled ) as Borealis.Backend.BackendMaterial;
		Assert.IsNotNull( twoSided );
		Assert.AreNotSame( culled, twoSided );
		Assert.AreSame( twoSided, backend.LoadTwoSidedMaterial( MeshRenderFeature.DepthOnlyMaterial ), "made once" );
		Assert.AreSame( culled, backend.LoadMaterial( MeshRenderFeature.DepthOnlyMaterial ), "the shared one is as it was" );
		Assert.IsFalse( culled.DrawsTwoSided );
		Assert.IsTrue( twoSided.DrawsTwoSided );

		var variant = culled.Variant( backend.Shaders, "Depth", "Depth", static _ => null, static _ => null );
		Assert.AreEqual( CullMode.Back, variant.State.Cull );
		Assert.AreSame( variant.TwoSided, twoSided.Variant( backend.Shaders, "Depth", "Depth", static _ => null, static _ => null ), "the culled one's twin" );

		if ( backend.CreateRawMaterial( "Fast path test", "shaders/depth_only.shader" ) is not Borealis.Backend.BackendMaterial material ) return;
		Assert.AreSame( culled, MeshRenderFeature.DepthOnlyFor( material, culled, twoSided ) );

		var epoch = GpuMaterial.DepthOnlyEpoch;
		backend.SetFeaturesOnMaterial( material, new Dictionary<string, int> { ["F_RENDER_BACKFACES"] = 1 } );
		Assert.AreNotEqual( epoch, GpuMaterial.DepthOnlyEpoch, "made two-sided" );
		Assert.AreSame( twoSided, MeshRenderFeature.DepthOnlyFor( material, culled, twoSided ) );
		Assert.IsNull( MeshRenderFeature.DepthOnlyFor( material, culled, null ), "without the copy, its own" );
	}

	/// <summary>
	/// A material's <c>F_RENDER_BACKFACES</c> counts whether or not its shader declares it: from its file, with code's over it.
	/// Where the shader declares it, its feature value (after the shader's rules) is the one.
	/// </summary>
	[TestMethod]
	public void RenderBackfacesNeedsNoDeclaration()
	{
		var undeclared = Borealis.Source2.Shaders.ShaderFile.FromModule( "shaders/undeclared_for_test.shader", [], [], [] );
		static Borealis.Source2.Materials.MaterialFile File( int? backfaces ) => new()
		{
			Name = "materials/test/backfaces_for_test.vmat",
			Shader = "shaders/undeclared_for_test.shader",
			Ints = backfaces is { } value ? new Dictionary<string, int> { ["F_RENDER_BACKFACES"] = value } : new Dictionary<string, int>(),
			Floats = new Dictionary<string, float>(),
			Vectors = new Dictionary<string, float[]>(),
			Textures = new Dictionary<string, string>(),
			IntAttributes = new Dictionary<string, int>(),
		};

		bool TwoSided( int? file, int? code ) => Borealis.Backend.BackendMaterial.TwoSidedValue( undeclared, File( file ),
			code is { } value ? new Dictionary<string, int> { ["f_render_backfaces"] = value } : null, [] );

		Assert.IsFalse( TwoSided( null, null ), "off by default" );
		Assert.IsTrue( TwoSided( 1, null ), "from the file, undeclared" );
		Assert.IsTrue( TwoSided( null, 1 ), "set in code, undeclared" );
		Assert.IsFalse( TwoSided( 1, 0 ), "code's over the file's" );

		var declared = Borealis.Source2.Shaders.ShaderFile.FromModule( "shaders/declared_for_test.shader", [],
			[new Borealis.Source2.Shaders.ShaderCombo { Name = "F_RENDER_BACKFACES", Min = 0, Max = 1 }], [] );
		Assert.IsTrue( Borealis.Backend.BackendMaterial.TwoSidedValue( declared, File( 0 ), null, [1] ), "a declared feature's value is the one" );
	}

	/// <summary>
	/// A shader with neither <c>Forward</c> nor <c>VrForward</c> draws the forward pass with its <c>Default</c> mode (package
	/// shaders that declare only <c>Default()</c>); <c>VrForward</c> comes before it, a mode it has is its own, and one with
	/// none of them doesn't draw the pass.
	/// </summary>
	[TestMethod]
	public void ForwardFallsBackToDefaultMode()
	{
		static Borealis.Source2.Shaders.ShaderFile With( params string[] modes ) => Borealis.Source2.Shaders.ShaderFile.FromModule( "shaders/modes_for_test.shader",
			[.. modes.Select( m => new Borealis.Source2.Shaders.ShaderMode { Name = m, Fallback = "", Settings = [] } )], [], [] );

		var forward = new StringToken( "Forward" );
		Assert.AreEqual( "Default", Borealis.Backend.BackendContext.ModeName( With( "Default" ), forward ), "only Default: forward draws with it" );
		Assert.AreEqual( "VrForward", Borealis.Backend.BackendContext.ModeName( With( "Default", "VrForward" ), forward ), "VrForward before Default" );
		Assert.AreEqual( "Forward", Borealis.Backend.BackendContext.ModeName( With( "Default", "Forward" ), forward ), "its own Forward first" );
		Assert.AreEqual( "Default", Borealis.Backend.BackendContext.ModeName( With( "Default", "Depth" ), new StringToken( "Default" ) ), "Default by name" );
		Assert.IsNull( Borealis.Backend.BackendContext.ModeName( With( "Depth" ), forward ), "no forward mode and no Default: not drawn" );
		Assert.IsNull( Borealis.Backend.BackendContext.ModeName( With( "Default" ), new StringToken( "Depth" ) ), "only the forward pass falls back to Default" );
	}
}
