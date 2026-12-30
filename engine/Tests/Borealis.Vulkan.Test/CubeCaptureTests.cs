using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox;

namespace BorealisVulkanTests;

/// <summary>
/// Environment map probes captured on Borealis.Vulkan (<see cref="CubeCapture"/>): the faces land in their slices as the engine
/// turns its cube camera, and the filter fills every mip.
/// </summary>
[TestClass]
[DoNotParallelize]
public class CubeCaptureTests : RenderGpuTest
{
	/// <summary>The smallest cube with the filter's seven mips.</summary>
	const int Size = 64;

	/// <summary>
	/// A lit box in front of the probe (+X, the second face's direction) shows in the middle of slice 1 and not in slice 0,
	/// which looks the other way; every mip of every face is filled from the faces, none left red or black.
	/// </summary>
	[TestMethod]
	public void FacesLandInTheirSlicesAndEveryMipIsFiltered()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var capture = new CubeCapture( backend, Size );
			if ( !capture.CanFilter ) Missing.Content( "envmap_filtering_cs isn't built" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 1, 0.2f, -0.3f ).Normal;
			world.Lighting.SunColor = new Color( 1, 1, 1 );
			world.Lighting.AmbientColor = new Color( 0.5f, 0.5f, 0.5f, 1 );
			world.Lighting.SunShadowCascades = 0;
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, backend.CreateMaterial( "Cube capture box", Color.White ) ), new Transform( new Vector3( 300, 0, 0 ) ) ) );

			using var cube = CubeCapture.CreateCube( backend, Size, "Cube capture test" );
			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			capture.Render( world, Vector3.Zero, Rotation.Identity, 16, 4096, cube );
			Device.WaitIdle();

			var handle = BackendDevice.Unwrap( cube ).Texture;
			var front = Read( handle, 0, 1 );
			var back = Read( handle, 0, 0 );
			var middle = (Size / 2 * Size + Size / 2) * 4;
			Assert.IsTrue( front[middle] > 0.05f, $"the box shows in slice 1 ({front[middle]})" );
			Assert.IsTrue( back[middle] < front[middle] * 0.1f, $"slice 0 looks away from it ({back[middle]})" );

			for ( int mip = 1; mip < CubeCapture.Mips; mip++ )
			{
				for ( int face = 0; face < 6; face++ )
				{
					var texels = Read( handle, mip, face );
					var red = texels.Where( ( _, i ) => i % 4 == 0 ).Average();
					var green = texels.Where( ( _, i ) => i % 4 == 1 ).Average();
					Assert.IsTrue( red < 0.9f || green > 0.01f, $"mip {mip} of face {face} isn't the red clear" );
					Assert.IsTrue( texels.All( float.IsFinite ), $"mip {mip} of face {face} is finite" );
					Assert.AreEqual( 1f, texels[3], $"mip {mip} of face {face} was written by the filter (alpha 1)" );
				}
			}

			// The box's light reaches the filtered mips on its side
			var roughFront = Read( handle, 3, 1 );
			var roughBack = Read( handle, 3, 0 );
			Assert.IsTrue( roughFront.Average() > roughBack.Average(), "the box brightens slice 1's rough mips" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Faces the caller renders (the engine's cube cameras, through the bridge) are asked for once each in slice order and
	/// land in their slices; without a filter the rough mips stay as the cube was made (black), and with the quality filter
	/// every mip is written.
	/// </summary>
	[TestMethod]
	public void CallerFacesLandInTheirSlicesAndTheFilterIsTheCallers()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var capture = new CubeCapture( backend, Size );
			if ( !capture.CanFilter ) Missing.Content( "envmap_filtering_cs isn't built" );

			// Each face cleared to its own grey, (i + 1) / 8 (linear once cleared)
			var world = new RenderWorld();
			using var system = new RenderSystem { ParallelRecording = false };
			var view = new RenderView { Name = "Caller face", FieldOfView = 90, Capture = true, Viewport = new Rect( 0, 0, Size, Size ) };
			var asked = new List<int>();
			var expected = new float[6];
			void Face( int i, ViewTarget target )
			{
				asked.Add( i );
				var grey = (i + 1) / 8f;
				view.ClearColor = new Color( grey, grey, grey, 1 );
				expected[i] = grey <= 0.04045f ? grey / 12.92f : MathF.Pow( (grey + 0.055f) / 1.055f, 2.4f );
				system.Render( world, view, target );
			}

			using var unfiltered = CubeCapture.CreateCube( backend, Size, "Caller faces unfiltered" );
			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			capture.Render( unfiltered, Face, null );
			Device.WaitIdle();

			CollectionAssert.AreEqual( new[] { 0, 1, 2, 3, 4, 5 }, asked, "each face asked for once, in slice order" );
			var handle = BackendDevice.Unwrap( unfiltered ).Texture;
			for ( int face = 0; face < 6; face++ )
			{
				var texels = Read( handle, 0, face );
				Assert.AreEqual( expected[face], texels[0], 0.01f, $"slice {face} has its face" );
			}

			Assert.AreEqual( 0f, Read( handle, 1, 0 )[3], "without a filter mip 1 is as the cube was made" );

			asked.Clear();
			using var filtered = CubeCapture.CreateCube( backend, Size, "Caller faces filtered" );
			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			capture.Render( filtered, Face, 1 );
			Device.WaitIdle();

			handle = BackendDevice.Unwrap( filtered ).Texture;
			for ( int mip = 1; mip < CubeCapture.Mips; mip++ )
			{
				var texels = Read( handle, mip, 2 );
				Assert.AreEqual( 1f, texels[3], $"mip {mip} was written by the quality filter" );
				Assert.IsTrue( texels.All( float.IsFinite ), $"mip {mip} is finite" );
			}
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A capture camera's stages (the DDGI bake's hook) run after each face, in slice order, once that face is in its slice
	/// and before the next is drawn, with the target the face drew into: the probe's integration after the sixth reads the
	/// whole cube.
	/// </summary>
	[TestMethod]
	public void AfterFaceSeesItsFaceInTheCube()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var capture = new CubeCapture( backend, Size );
			var world = new RenderWorld();
			using var system = new RenderSystem { ParallelRecording = false };
			var view = new RenderView { Name = "Caller face", FieldOfView = 90, Capture = true, Viewport = new Rect( 0, 0, Size, Size ) };
			var drawn = new ViewTarget[6];
			void Face( int i, ViewTarget target )
			{
				drawn[i] = target;
				var grey = (i + 1) / 8f;
				view.ClearColor = new Color( grey, grey, grey, 1 );
				system.Render( world, view, target );
			}

			using var cube = CubeCapture.CreateCube( backend, Size, "After face" );
			var handle = BackendDevice.Unwrap( cube ).Texture;
			var after = new List<int>();
			void After( int i, ViewTarget target )
			{
				after.Add( i );
				Assert.AreSame( drawn[i], target, $"face {i}'s stages get the target it drew into" );
				Device.WaitIdle();
				var grey = (i + 1) / 8f;
				var expected = grey <= 0.04045f ? grey / 12.92f : MathF.Pow( (grey + 0.055f) / 1.055f, 2.4f );
				Assert.AreEqual( expected, Read( handle, 0, i )[0], 0.01f, $"face {i} is in its slice when its stages run" );
				if ( i < 5 ) Assert.AreEqual( 1f, Read( handle, 0, i + 1 )[0], 0.01f, $"face {i + 1} isn't drawn yet (red)" );
			}

			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			capture.Render( cube, Face, null, After );
			Device.WaitIdle();

			CollectionAssert.AreEqual( new[] { 0, 1, 2, 3, 4, 5 }, after, "after each face, in slice order" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A cube kept in <see cref="CubeCapture.CompactFormat"/> (RG11B10, a realtime probe's) is drawn and filtered in the
	/// capture's own RGBA16F cube and copied in: each face lands in its slice as it's drawn (later faces see the earlier
	/// ones), and the filter's mips follow.
	/// </summary>
	[TestMethod]
	public void CompactCubesGetTheirFacesAndFilteredMips()
	{
		using var backend = new BackendDevice( Device );
		if ( CubeCapture.CompactFormat( backend ) != TextureFormat.R11G11B10F ) Assert.Inconclusive( "the device can't draw or blit into RG11B10 (Lavapipe can't blit into it)" );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var capture = new CubeCapture( backend, Size );
			if ( !capture.CanFilter ) Missing.Content( "envmap_filtering_cs isn't built" );

			var world = new RenderWorld();
			using var system = new RenderSystem { ParallelRecording = false };
			var view = new RenderView { Name = "Caller face", FieldOfView = 90, Capture = true, Viewport = new Rect( 0, 0, Size, Size ) };
			var expected = new float[6];
			using var cube = backend.CreateTexture( new TextureDesc { Width = Size, Height = Size, Depth = 1, Format = TextureFormat.R11G11B10F, Samples = 1, Mips = CubeCapture.Mips, Cube = true, RenderTarget = true }, "Compact cube" );
			backend.Clear( cube, Color.Transparent );
			var handle = BackendDevice.Unwrap( cube ).Texture;
			void Face( int i, ViewTarget target )
			{
				var grey = (i + 1) / 8f;
				view.ClearColor = new Color( grey, grey, grey, 1 );
				expected[i] = grey <= 0.04045f ? grey / 12.92f : MathF.Pow( (grey + 0.055f) / 1.055f, 2.4f );
				system.Render( world, view, target );
			}

			void After( int i, ViewTarget target )
			{
				Device.WaitIdle();
				Assert.AreEqual( expected[i], ReadCompact( handle, 0, i )[0], 0.01f, $"face {i} is in the cube's slice when its stages run" );
			}

			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			capture.Render( cube, Face, 1, After );
			Device.WaitIdle();

			for ( int face = 0; face < 6; face++ ) Assert.AreEqual( expected[face], ReadCompact( handle, 0, face )[0], 0.01f, $"slice {face} has its face" );
			for ( int mip = 1; mip < CubeCapture.Mips; mip++ )
			{
				var texels = ReadCompact( handle, mip, 2 );
				Assert.IsTrue( texels.All( float.IsFinite ) && texels.Average() > 0.01f, $"mip {mip} has the filter's light" );
			}
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>An RG11B10 cube's mip and face as floats, RGB (no alpha).</summary>
	float[] ReadCompact( TextureHandle texture, int mip, int face )
	{
		var size = Math.Max( Size >> mip, 1 );
		var buffer = Device.CreateBuffer( new BufferInfo { Size = size * size * 4, Memory = MemoryLocation.Readback, Name = "Cube readback" } );
		var list = Device.BeginCommandList( QueueType.Graphics, "Cube readback" );
		list.Barrier( new TextureBarrier { Texture = texture, OldLayout = ImageLayout.ShaderRead, NewLayout = ImageLayout.CopySource, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.MemoryWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead, BaseMip = mip, MipCount = 1, BaseLayer = face, LayerCount = 1 } );
		list.CopyTextureToBuffer( texture, mip, face, buffer );
		list.Barrier( new TextureBarrier { Texture = texture, OldLayout = ImageLayout.CopySource, NewLayout = ImageLayout.ShaderRead, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferRead, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.ShaderRead, BaseMip = mip, MipCount = 1, BaseLayer = face, LayerCount = 1 } );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		Device.Wait( Device.Submit( list ) );

		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( Device.Map( buffer ) ).ToArray();
		Device.Destroy( buffer );

		// Unsigned small floats with a 5-bit exponent (bias 15): R and G 6-bit mantissas, B 5-bit
		static float Small( uint bits, int mantissaBits )
		{
			var exponent = (int)(bits >> mantissaBits);
			var mantissa = bits & ((1u << mantissaBits) - 1);
			if ( exponent == 0 ) return mantissa / (float)(1 << mantissaBits) * MathF.Pow( 2, -14 );
			if ( exponent == 31 ) return mantissa == 0 ? float.PositiveInfinity : float.NaN;
			return (1 + mantissa / (float)(1 << mantissaBits)) * MathF.Pow( 2, exponent - 15 );
		}

		var floats = new float[size * size * 3];
		for ( int i = 0; i < words.Length; i++ )
		{
			floats[i * 3] = Small( words[i] & 0x7ff, 6 );
			floats[i * 3 + 1] = Small( (words[i] >> 11) & 0x7ff, 6 );
			floats[i * 3 + 2] = Small( words[i] >> 22, 5 );
		}

		return floats;
	}

	/// <summary>A camera's stages with nothing in them but screen-space reflections, so its frames write normals.</summary>
	sealed class ReflectingStages : IRenderStages
	{
		public void Render( RenderStage stage, in StageTarget target ) { }
		public bool HasScreenSpaceReflections => true;
	}

	/// <summary>
	/// Faces drawn with a view's samples (and its normals target, <see cref="RenderSystem.DrawsNormalsTarget"/>) make no
	/// pipeline that view's frames didn't: a surface's capture draws use the view's. Single-sampled faces make their own. The
	/// face comes out as the single-sampled one does, its edges antialiased.
	/// </summary>
	[TestMethod]
	public void MultisampledFacesDrawWithTheViewsPipelines()
	{
		var core = Borealis.Content.ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is null ) Missing.Content( "No game content" );
		if ( !System.IO.File.Exists( System.IO.Path.Combine( EngineFolders.NativeIn( System.IO.Path.GetDirectoryName( core ) ), EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );

		var folder = Fixtures.Folder( "capture-pipelines" );
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var path = System.IO.Path.Combine( folder, "plain_tint.shader" );
			System.IO.File.WriteAllText( path, "import sbox.surface.v1;\npublic struct PlainTint : ISurface\n{\n"
				+ "\tfloat3 Tint = float3( 1, 1, 1 );\n"
				+ "\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o )\n\t{\n\t\to.Albedo = Tint;\n\t}\n}\n" );
			var material = (SurfaceMaterial)backend.Surfaces.CreateMaterial( path, null, new Dictionary<string, float[]> { ["Tint"] = [0.8f, 0.8f, 0.8f] } );
			Assert.IsNotNull( material, "the surface compiled" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 1, 0.2f, -0.3f ).Normal;
			world.Lighting.SunColor = new Color( 1, 1, 1 );
			world.Lighting.AmbientColor = new Color( 0.5f, 0.5f, 0.5f, 1 );
			world.Lighting.SunShadowCascades = 0;
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( new Vector3( 300, 0, 0 ) ) ) );

			// The view: from the probe's place along +X, multisampled, tracing reflections
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Size, Size ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32, "Capture pipelines view" );
			var view = new RenderView { Name = "Capture pipelines view", FieldOfView = 90, ZNear = 16, ZFar = 4096, Viewport = new Rect( 0, 0, Size, Size ) };
			for ( int i = 0; i < 3; i++ )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target, new ReflectingStages() );
				Device.WaitIdle();
				Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ), "pipelines made" );
			}

			var program = backend.Surfaces.For( material );
			Assert.IsNotNull( program );
			var made = program.PipelineCount;

			float[] Capture( CubeCapture capture )
			{
				using var cube = CubeCapture.CreateCube( backend, Size, "Capture pipelines cube" );
				for ( int i = 0; i < 3; i++ )
				{
					backend.BeginFrame();
					RenderHost.Current.NextFrame();
					capture.Render( world, Vector3.Zero, Rotation.Identity, 16, 4096, cube );
					Device.WaitIdle();
					Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ), "pipelines made" );
				}

				return Read( BackendDevice.Unwrap( cube ).Texture, 0, 1 );
			}

			using var multisampled = new CubeCapture( backend, Size, 4 );
			Assert.AreEqual( 4, multisampled.Samples );
			var drawn = Capture( multisampled );
			Assert.AreEqual( made, program.PipelineCount, "the multisampled faces made no pipeline of their own" );

			using var single = new CubeCapture( backend, Size );
			var singleDrawn = Capture( single );
			Assert.IsTrue( program.PipelineCount > made, "single-sampled faces make their own" );

			var middle = (Size / 2 * Size + Size / 2) * 4;
			Assert.IsTrue( drawn[middle] > 0.05f, $"the box shows in slice 1 ({drawn[middle]})" );
			Assert.AreEqual( singleDrawn[middle], drawn[middle], singleDrawn[middle] * 0.02f, "inside the box, the same as single-sampled" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Cascaded downsample (<c>j - 1 -&gt; j</c>) preserves small bright HDR lights in mip 6 consistently across texel shifts,
	/// instead of spiking or dropping out as mip-0-only sampling did.
	/// </summary>
	[TestMethod]
	public void CascadedDownsampleIsShiftInvariantForSmallHdrLights()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var capture = new CubeCapture( backend, Size );
			if ( !capture.CanFilter ) Missing.Content( "envmap_filtering_cs isn't built" );

			float CaptureMip6ForPatch( int patchX, int patchY )
			{
				var world = new RenderWorld();
				using var system = new RenderSystem { ParallelRecording = false };
				var view = new RenderView { Name = "Cascaded HDR patch", FieldOfView = 90, Capture = true, Viewport = new Rect( 0, 0, Size, Size ) };
				using var cube = CubeCapture.CreateCube( backend, Size, $"Cascaded HDR ({patchX},{patchY})" );

				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				capture.Render( cube, ( i, target ) =>
				{
					system.Render( world, view, target );
					WriteFacePatch( backend, target, 0, 0, Size, Size, 0.2f, 0.2f, 0.2f, 1f );
					if ( i == 1 ) WriteFacePatch( backend, target, patchX, patchY, 4, 4, 100f, 100f, 100f, 1f );
				}, 1 );
				Device.WaitIdle();

				var handle = BackendDevice.Unwrap( cube ).Texture;
				for ( int mip = 1; mip < CubeCapture.Mips; mip++ )
					Assert.IsTrue( Read( handle, mip, 1 ).All( float.IsFinite ), $"mip {mip} is finite" );

				return Read( handle, CubeCapture.Mips - 1, 1 )[0];
			}

			var mip6A = CaptureMip6ForPatch( 6, 6 );
			var mip6B = CaptureMip6ForPatch( 10, 10 );

			Assert.IsTrue( mip6A > 0.21f && mip6A < 1.0f, $"patch (6,6) reaches mip 6 cleanly ({mip6A})" );
			Assert.IsTrue( mip6B > 0.21f && mip6B < 1.0f, $"patch (10,10) reaches mip 6 cleanly ({mip6B})" );
			var relDiff = MathF.Abs( mip6A - mip6B ) / MathF.Max( mip6A, mip6B );
			Assert.IsTrue( relDiff < 0.35f, $"mip 6 stays shift-invariant across 4-texel shift ({mip6A} vs {mip6B}, relDiff={relDiff})" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Signed negative texels in an RGBA16F cubemap do not produce NaN or collapse filtered mips under <c>pow(..., 1/2.2)</c>
	/// and negative GGX polynomial weights.
	/// </summary>
	[TestMethod]
	public void NegativeTexelsDoNotProduceNaNOrCollapseFilteredMips()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var capture = new CubeCapture( backend, Size );
			if ( !capture.CanFilter ) Missing.Content( "envmap_filtering_cs isn't built" );

			var world = new RenderWorld();
			using var system = new RenderSystem { ParallelRecording = false };
			var view = new RenderView { Name = "Negative texel guard", FieldOfView = 90, Capture = true, Viewport = new Rect( 0, 0, Size, Size ) };
			using var cube = CubeCapture.CreateCube( backend, Size, "Negative texel guard" );

			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			capture.Render( cube, ( i, target ) =>
			{
				system.Render( world, view, target );
				WriteFacePatch( backend, target, 0, 0, Size, Size, 0.5f, 0.5f, 0.5f, 1f );
				if ( i == 1 ) WriteFacePatch( backend, target, 16, 16, 4, 4, -0.05f, -0.05f, -0.05f, 1f );
			}, 1 );
			Device.WaitIdle();

			var handle = BackendDevice.Unwrap( cube ).Texture;
			for ( int mip = 1; mip < CubeCapture.Mips; mip++ )
			{
				for ( int face = 0; face < 6; face++ )
				{
					var texels = Read( handle, mip, face );
					Assert.IsTrue( texels.All( float.IsFinite ), $"mip {mip} face {face} has no NaN/Inf" );
					if ( face == 1 )
					{
						var redAvg = texels.Where( ( _, idx ) => idx % 4 == 0 ).Average();
						Assert.IsTrue( redAvg > 0.25f, $"mip {mip} face 1 did not collapse to zero ({redAvg})" );
					}
				}
			}
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Partial face updates (<c>faceMask</c>) with static Box/Sphere parallax reprojection (<c>D_PASS == 2</c>) update only
	/// the requested slices while reprojecting untouched stale slices to the new probe pose and keeping all 7 mips coherent.
	/// </summary>
	[TestMethod]
	public void PartialFaceUpdateReprojectsStaleFacesAcrossBoxAndSphereParallax()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var capture = new CubeCapture( backend, Size );
			if ( !capture.CanFilter ) Missing.Content( "envmap_filtering_cs isn't built" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( -1, 0.2f, -0.3f ).Normal;
			world.Lighting.SunColor = new Color( 2, 2, 2 );
			world.Lighting.AmbientColor = new Color( 0.5f, 0.5f, 0.5f, 1 );
			world.Lighting.SunShadowCascades = 0;
			// Front face sits at X = 300, spanning Y = [50, 250], Z = [-100, 100]: off-center from (0,0,0), centered from (0,150,0).
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, backend.CreateMaterial( "Reproj box", Color.White ) ), new Transform( new Vector3( 350, 150, 0 ), Rotation.Identity, new Vector3( 1, 2, 2 ) ) ) );

			var renderView = new RenderView { Name = "Partial reprojection", FieldOfView = 90, ZNear = 16, ZFar = 4096, Viewport = new Rect( 0, 0, Size, Size ) };
			var systems = new RenderSystem[6];
			var middle = (Size / 2 * Size + Size / 2) * 4;
			var pos0 = Vector3.Zero;
			var pos1 = new Vector3( 0, 150, 0 );
			var prevTransforms = CubeCapture.FaceTransforms.Uniform( new Transform( pos0, Rotation.Identity ).WithScale( -1 ) );
			Rotation[] faceRotations =
			[
				Rotation.LookAt( Vector3.Backward, Vector3.Right ),
				Rotation.LookAt( Vector3.Forward, Vector3.Right ),
				Rotation.LookAt( Vector3.Right, Vector3.Up ),
				Rotation.LookAt( Vector3.Left, Vector3.Down ),
				Rotation.LookAt( Vector3.Down, Vector3.Right ),
				Rotation.LookAt( Vector3.Up, Vector3.Right ),
			];

			void RenderWorldFace( Vector3 pos, int face, ViewTarget target, List<int> asked )
			{
				asked?.Add( face );
				renderView.Position = pos;
				renderView.Rotation = faceRotations[face];
				(systems[face] ??= new RenderSystem { ParallelRecording = false }).Render( world, renderView, target );
			}

			try
			{
				// 1. Box parallax via CubeCapture.Render partial mask (face 0 only; face 1 is stale)
				using var boxCube = CubeCapture.CreateCube( backend, Size, "Partial box reproj" );
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				capture.Render( boxCube, ( i, t ) => RenderWorldFace( pos0, i, t, null ), 1 );
				Device.WaitIdle();

				var boxHandle = BackendDevice.Unwrap( boxCube ).Texture;
				var initialCenter = Read( boxHandle, 0, 1 )[middle];
				Assert.IsTrue( initialCenter < 0.02f, $"at pos0 face 1 center misses the off-center box ({initialCenter})" );

				var asked = new List<int>();
				var boxReproj = new CubeCapture.ReprojectionSetup
				{
					CurrentCubeTransform = new Transform( pos1, Rotation.Identity ).WithScale( -1 ),
					PrevFaceTransforms = prevTransforms,
					ProjectionMode = 0,
					Bounds = BBox.FromPositionAndSize( 0, 600 ),
				};

				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				capture.Render( boxCube, ( i, t ) => RenderWorldFace( pos1, i, t, asked ), 1, 1u << 0, boxReproj, afterFace: null, out var boxReprojected );
				Device.WaitIdle();

				Assert.IsTrue( boxReprojected, "box reprojection dispatched" );
				CollectionAssert.AreEqual( new[] { 0 }, asked, "only face 0 was rendered" );
				var reprojectedCenter = Read( boxHandle, 0, 1 )[middle];
				Assert.IsTrue( reprojectedCenter > 0.05f, $"stale face 1 center reprojects the box into view ({reprojectedCenter})" );

				for ( int mip = 0; mip < CubeCapture.Mips; mip++ )
				{
					for ( int face = 0; face < 6; face++ )
					{
						var texels = Read( boxHandle, mip, face );
						Assert.IsTrue( texels.All( float.IsFinite ), $"box reproj mip {mip} face {face} is finite" );
						if ( mip > 0 ) Assert.AreEqual( 1f, texels[3], $"box reproj mip {mip} face {face} filtered" );
					}
				}

				// 2. Sphere parallax via RenderFace + FinishFaces partial mask
				using var sphereCube = CubeCapture.CreateCube( backend, Size, "Partial sphere reproj" );
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				capture.Render( sphereCube, ( i, t ) => RenderWorldFace( pos0, i, t, null ), 1 );
				Device.WaitIdle();

				var sphereHandle = BackendDevice.Unwrap( sphereCube ).Texture;
				Assert.IsTrue( Read( sphereHandle, 0, 1 )[middle] < 0.02f, "initial sphere cube face 1 center is dark" );

				var sphereReproj = new CubeCapture.ReprojectionSetup
				{
					CurrentCubeTransform = new Transform( pos1, Rotation.Identity ).WithScale( -1 ),
					PrevFaceTransforms = prevTransforms,
					ProjectionMode = 1,
					Bounds = BBox.FromPositionAndSize( 0, 600 ),
				};

				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				capture.RenderFace( 0, ( i, t ) => RenderWorldFace( pos1, i, t, null ) );
				capture.FinishFaces( sphereCube, 1, 1u << 0, sphereReproj, out var sphereReprojected );
				Device.WaitIdle();

				Assert.IsTrue( sphereReprojected, "sphere reprojection dispatched" );
				var sphereCenter = Read( sphereHandle, 0, 1 )[middle];
				Assert.IsTrue( sphereCenter > 0.05f, $"sphere reprojection brings box into stale face 1 center ({sphereCenter})" );
				for ( int mip = 0; mip < CubeCapture.Mips; mip++ )
				{
					for ( int face = 0; face < 6; face++ )
						Assert.IsTrue( Read( sphereHandle, mip, face ).All( float.IsFinite ), $"sphere reproj mip {mip} face {face} is finite" );
				}

				// 3. Consecutive partial moves (pos0 -> pos1Mid -> pos1) do not compound parallax across frames.
				using var multiCube = CubeCapture.CreateCube( backend, Size, "Multi-frame reproj" );
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				capture.Render( multiCube, ( i, t ) => RenderWorldFace( pos0, i, t, null ), 1 );
				Device.WaitIdle();

				var pos1Mid = new Vector3( 0, 75, 0 );
				var move1 = new CubeCapture.ReprojectionSetup
				{
					CurrentCubeTransform = new Transform( pos1Mid, Rotation.Identity ).WithScale( -1 ),
					PrevFaceTransforms = prevTransforms,
					ProjectionMode = 0,
					Bounds = BBox.FromPositionAndSize( 0, 600 ),
				};

				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				capture.Render( multiCube, ( i, t ) => RenderWorldFace( pos1Mid, i, t, null ), 1, 1u << 0, move1 );
				Device.WaitIdle();

				var move2 = new CubeCapture.ReprojectionSetup
				{
					CurrentCubeTransform = new Transform( pos1, Rotation.Identity ).WithScale( -1 ),
					PrevFaceTransforms = CubeCapture.FaceTransforms.Uniform( new Transform( pos1Mid, Rotation.Identity ).WithScale( -1 ) ),
					ProjectionMode = 0,
					Bounds = BBox.FromPositionAndSize( 0, 600 ),
				};

				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				capture.Render( multiCube, ( i, t ) => RenderWorldFace( pos1, i, t, null ), 1, 1u << 2, move2 );
				Device.WaitIdle();

				var multiHandle = BackendDevice.Unwrap( multiCube ).Texture;
				var multiCenter = Read( multiHandle, 0, 1 )[middle];
				Assert.IsTrue( multiCenter > 0.05f, $"multi-frame reprojection tracks pos1 without compounding ({multiCenter})" );
				Assert.IsTrue( Read( multiHandle, 0, 1 ).All( float.IsFinite ), "multi-frame mip 0 finite" );

				// 4. Direction-only reprojection (ProjectionMode = 2) ignores finite translation and keeps stale face 1 center off the box.
				using var noParallaxCube = CubeCapture.CreateCube( backend, Size, "Partial no-parallax reproj" );
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				capture.Render( noParallaxCube, ( i, t ) => RenderWorldFace( pos0, i, t, null ), 1 );
				Device.WaitIdle();

				var noParallaxHandle = BackendDevice.Unwrap( noParallaxCube ).Texture;
				Assert.IsTrue( Read( noParallaxHandle, 0, 1 )[middle] < 0.02f, "initial no-parallax cube face 1 center is dark" );

				var noParallaxReproj = new CubeCapture.ReprojectionSetup
				{
					CurrentCubeTransform = new Transform( pos1, Rotation.Identity ).WithScale( -1 ),
					PrevFaceTransforms = prevTransforms,
					ProjectionMode = 2,
					Bounds = BBox.FromPositionAndSize( 0, 600 ),
				};

				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				capture.Render( noParallaxCube, ( i, t ) => RenderWorldFace( pos1, i, t, null ), 1, 1u << 0, noParallaxReproj, afterFace: null, out var noParallaxReprojected );
				Device.WaitIdle();

				Assert.IsTrue( noParallaxReprojected, "no-parallax reprojection dispatched" );
				var noParallaxTexel = Read( noParallaxHandle, 0, 1 );
				Assert.IsTrue( noParallaxTexel[middle] < 0.02f, $"no-parallax reprojection ignores finite translation ({noParallaxTexel[middle]})" );
				for ( int mip = 0; mip < CubeCapture.Mips; mip++ )
				{
					for ( int face = 0; face < 6; face++ )
					{
						var texels = Read( noParallaxHandle, mip, face );
						Assert.IsTrue( texels.All( float.IsFinite ), $"no-parallax reproj mip {mip} face {face} is finite across RGBA" );
						if ( mip > 0 ) Assert.AreEqual( 1f, texels[3], $"no-parallax reproj mip {mip} face {face} filtered" );
					}
				}
			}
			finally
			{
				foreach ( var s in systems ) s?.Dispose();
			}
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>Writes an RGBA16F linear colour patch into <paramref name="target"/>'s colour texture, preserving its layout.</summary>
	void WriteFacePatch( BackendDevice backend, ViewTarget target, int x, int y, int width, int height, float r, float g, float b, float a )
	{
		var texel = new byte[8];
		System.Buffers.Binary.BinaryPrimitives.WriteHalfLittleEndian( texel.AsSpan( 0 ), (Half)r );
		System.Buffers.Binary.BinaryPrimitives.WriteHalfLittleEndian( texel.AsSpan( 2 ), (Half)g );
		System.Buffers.Binary.BinaryPrimitives.WriteHalfLittleEndian( texel.AsSpan( 4 ), (Half)b );
		System.Buffers.Binary.BinaryPrimitives.WriteHalfLittleEndian( texel.AsSpan( 6 ), (Half)a );

		var bytes = new byte[width * height * 8];
		for ( int i = 0; i < bytes.Length; i += 8 ) texel.CopyTo( bytes, i );

		var buffer = Device.CreateBuffer( new BufferInfo { Size = bytes.Length, Usage = BufferUsage.CopySource, Name = "Face patch" } );
		Device.WriteBuffer( buffer, bytes );

		var (color, layout) = BackendDevice.Unwrap( target.Color );
		var finalLayout = layout == ImageLayout.Undefined ? ImageLayout.CopySource : layout;
		var list = Device.BeginCommandList( QueueType.Graphics, "Write face patch" );
		list.Barrier( TextureBarrier.Transition( color, layout, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		list.CopyBufferToTexture( buffer, 0, color, 0, 0, width, height, x, y );
		list.Barrier( TextureBarrier.Transition( color, ImageLayout.CopyDestination, finalLayout, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite ) );
		Device.Wait( Device.Submit( list ) );
		Device.Destroy( buffer );
		if ( layout == ImageLayout.Undefined ) BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
	}

	/// <summary>A cube's mip and face as floats, RGBA.</summary>
	float[] Read( TextureHandle texture, int mip, int face )
	{
		var size = Math.Max( Size >> mip, 1 );
		var buffer = Device.CreateBuffer( new BufferInfo { Size = size * size * 8, Memory = MemoryLocation.Readback, Name = "Cube readback" } );
		var list = Device.BeginCommandList( QueueType.Graphics, "Cube readback" );
		list.Barrier( new TextureBarrier { Texture = texture, OldLayout = ImageLayout.ShaderRead, NewLayout = ImageLayout.CopySource, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.MemoryWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead, BaseMip = mip, MipCount = 1, BaseLayer = face, LayerCount = 1 } );
		list.CopyTextureToBuffer( texture, mip, face, buffer );
		list.Barrier( new TextureBarrier { Texture = texture, OldLayout = ImageLayout.CopySource, NewLayout = ImageLayout.ShaderRead, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferRead, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.ShaderRead, BaseMip = mip, MipCount = 1, BaseLayer = face, LayerCount = 1 } );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		Device.Wait( Device.Submit( list ) );

		var bytes = Device.Map( buffer ).ToArray();
		Device.Destroy( buffer );
		var floats = new float[size * size * 4];
		for ( int i = 0; i < floats.Length; i++ ) floats[i] = (float)BitConverter.ToHalf( bytes, i * 2 );
		return floats;
	}
}
