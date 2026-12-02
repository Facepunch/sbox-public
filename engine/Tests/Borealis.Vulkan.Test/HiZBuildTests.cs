using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2;
using Sandbox;
using System.Runtime.InteropServices;
using System.Threading;

namespace BorealisVulkanTests;

/// <summary>
/// Two-phase Hi-Z occlusion's pyramid, recorded as <c>BackendContext.HiZSecondPhase</c> records it
/// (<see cref="BackendContext.RecordHiZBuild"/>: one dispatch of <c>borealis_hiz_cs</c>, its group count, and its count of
/// groups done after the levels, which the last group zeroes again), against a CPU reduction: every level the farthest
/// (reverse-Z: least) depth of the samples it covers, level 0 a texel per 4x4 pixels and each level after half the last,
/// rounded up, down to 2 texels a side.
/// </summary>
[TestClass]
[DoNotParallelize]
public class HiZBuildTests : RenderGpuTest
{
	/// <summary>
	/// Random depth, built three times into one Hi-Z in one list from two targets in turn (A, B, A, as a view whose depth
	/// alternates), its counter zeroed only once. Odd sizes whose edge texels cover part of a block, a wide and short one many
	/// groups across, a group's exact size, sizes of one group and of fewer levels than a group makes, and 1x1.
	/// </summary>
	[TestMethod]
	[DataRow( 1366, 769 )]
	[DataRow( 4500, 300 )]
	[DataRow( 2560, 1440 )]
	[DataRow( 64, 64 )]
	[DataRow( 33, 31 )]
	[DataRow( 17, 3 )]
	[DataRow( 1, 1 )]
	public void MatchesCpuReductionOfAlternatingTargets( int width, int height )
	{
		var random = new Random( width * 7919 + height );
		float[] Random()
		{
			var depth = new float[width * height];
			for ( int i = 0; i < depth.Length; i++ ) depth[i] = random.NextSingle();
			return depth;
		}

		var (a, b) = (Random(), Random());
		using var backend = new BackendDevice( Device );
		using var textureA = Source( backend, a, width, height );
		using var textureB = Source( backend, b, width, height );
		var hizA = Build( backend, width, height, 1, [BackendDevice.Unwrap( textureA ), BackendDevice.Unwrap( textureB ), BackendDevice.Unwrap( textureA )] );
		BackendDevice.SetLayout( textureA, ImageLayout.ShaderRead );
		BackendDevice.SetLayout( textureB, ImageLayout.ShaderRead );
		Check( Reduce( a, width, height ), hizA[0], width, height, "A" );
		Check( Reduce( b, width, height ), hizA[1], width, height, "B, after A" );
		Check( Reduce( a, width, height ), hizA[2], width, height, "A again, after B" );
	}

	/// <summary>
	/// A 4x multisampled depth target as a view draws it, at odd sizes: three squares facing an orthographic camera, a pixel
	/// a unit, whose edges cross pixels (a far one over the clear, a nearer one over it) or follow them (the nearest). A pixel
	/// an edge crosses has samples of both sides, and its farthest is the Hi-Z's; the squares' depths are read from texels
	/// wholly inside each.
	/// </summary>
	[TestMethod]
	[DataRow( 333, 211 )]
	[DataRow( 129, 97 )]
	public void MatchesCpuReductionOfMultisampledDepth( int width, int height )
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( width, height ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Hi-Z MSAA test" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;

			// Squares by half size and distance, nearest last: a pixel's samples take the nearest square over them (or the clear)
			(float Half, float X)[] squares = [(50, 0), (30, -200), (10.5f, -400)];
			var material = backend.CreateMaterial( "Hi-Z square", new Color( 0.5f, 0.5f, 0.5f ) );
			foreach ( var (half, x) in squares )
			{
				var vertices = new List<MeshVertex>();
				var indices = new List<uint>();
				GpuDrivenTests.Box( vertices, indices, new Vector3( x, 0, 0 ), half );
				world.Add( new MeshObject( BackendMesh.Create( backend, vertices.ToArray(), indices.ToArray(), material, "Hi-Z square" ), new Transform( Vector3.Zero ) ) );
			}

			var view = new RenderView { Name = "Hi-Z MSAA test", Orthographic = true, OrthoSize = new Vector2( width, height ), ZNear = 1, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, width, height ) };
			view.Position = new Vector3( -1000, 0, 0 );
			view.Rotation = Rotation.LookAt( Vector3.Forward );
			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target );
			Device.WaitIdle();

			// Each sample's square (0: the clear), at Vulkan's standard 4x positions; the squares are centred on the view, so
			// which way the screen's axes run doesn't matter
			(float X, float Y)[] positions = [(0.375f, 0.125f), (0.875f, 0.375f), (0.125f, 0.625f), (0.625f, 0.875f)];
			var labels = new int[width * height * 4];
			for ( int y = 0; y < height; y++ )
			{
				for ( int x = 0; x < width; x++ )
				{
					for ( int s = 0; s < 4; s++ )
					{
						var (dx, dy) = (x + positions[s].X - width * 0.5f, y + positions[s].Y - height * 0.5f);
						for ( int q = 0; q < squares.Length; q++ )
						{
							if ( MathF.Abs( dx ) < squares[q].Half && MathF.Abs( dy ) < squares[q].Half ) labels[(y * width + x) * 4 + s] = q + 1;
						}
					}
				}
			}

			// Some pixel of each kind: an edge of the far square over the clear, and of the middle one over the far
			var mixed = Enumerable.Range( 0, width * height ).Select( p => labels.AsSpan( p * 4, 4 ).ToArray() ).ToArray();
			Assert.IsTrue( mixed.Any( l => l.Contains( 0 ) && l.Contains( 1 ) ), "pixels half over the clear" );
			Assert.IsTrue( mixed.Any( l => l.Contains( 1 ) && l.Contains( 2 ) && !l.Contains( 0 ) ), "pixels half over the far square" );

			var built = Build( backend, width, height, 4, [BackendDevice.Unwrap( target.Depth )] )[0];
			BackendDevice.SetLayout( target.Depth, ImageLayout.ShaderRead );
			var layout = BackendDevice.HiZLayout( width, height );

			// Each square's depth: a level 0 texel wholly of it (the clear's is 0)
			var depths = new float[squares.Length + 1];
			for ( int q = 1; q <= squares.Length; q++ )
			{
				var found = false;
				for ( int t = 0; t < layout.Width * layout.Height && !found; t++ )
				{
					var (tx, ty) = (t % layout.Width, t / layout.Width);
					if ( tx * 4 + 4 > width || ty * 4 + 4 > height ) continue;
					found = true;
					for ( int y = ty * 4; y < ty * 4 + 4 && found; y++ )
						for ( int x = tx * 4; x < tx * 4 + 4 && found; x++ )
							found = labels.AsSpan( (y * width + x) * 4, 4 ).ToArray().All( l => l == q );
					if ( found ) depths[q] = built[t];
				}

				Assert.IsTrue( found, $"a texel wholly of square {q}" );
			}

			Assert.IsTrue( depths[1] > 0 && depths[1] < depths[2] && depths[2] < depths[3], $"the squares' depths, far to near: {string.Join( ", ", depths )}" );

			var samples = labels.Select( l => depths[l] ).ToArray();
			Check( Reduce( samples, width, height, 4 ), built, width, height, "4x" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A view's Hi-Z is reused only for the frame, list and depth target that built it, and not once that depth is cleared;
	/// one never recorded (<see cref="BackendContext.RecordHiZBuild"/> failed) is never reused.
	/// </summary>
	[TestMethod]
	public void ReuseIsKeyedOnTheDepthThatBuiltIt()
	{
		using var backend = new BackendDevice( Device );
		using var depth = backend.CreateTexture( new TextureDesc { Width = 8, Height = 8, Depth = 1, Format = TextureFormat.R32F, Samples = 1, Mips = 1 }, "Hi-Z key A" );
		using var other = backend.CreateTexture( new TextureDesc { Width = 8, Height = 8, Depth = 1, Format = TextureFormat.R32F, Samples = 1, Mips = 1 }, "Hi-Z key B" );
		var (a, b) = ((BackendTexture)depth, (BackendTexture)other);
		var list = new object();
		var view = new BackendDevice.VisibilityView();
		Assert.IsFalse( BackendContext.HiZBuiltFor( view, 0, null, a ), "never built" );

		(view.HiZBuiltFrame, view.HiZBuiltBy, view.HiZBuiltDepth, view.HiZBuiltClears) = (5, list, a, a.DepthClears);
		Assert.IsTrue( BackendContext.HiZBuiltFor( view, 5, list, a ), "the same frame, list and depth" );
		Assert.IsFalse( BackendContext.HiZBuiltFor( view, 6, list, a ), "another frame" );
		Assert.IsFalse( BackendContext.HiZBuiltFor( view, 5, new object(), a ), "another list" );
		Assert.IsFalse( BackendContext.HiZBuiltFor( view, 5, list, b ), "another depth target of the same size" );
		Interlocked.Increment( ref a.DepthClears );
		Assert.IsFalse( BackendContext.HiZBuiltFor( view, 5, list, a ), "the depth cleared since" );
	}

	/// <summary>
	/// A call defers candidates to the second phase only where its dispatches will be recorded
	/// (<see cref="BackendContext.HiZVariantsReady(ShaderDrawer, ShaderFile, ShaderAttributes, bool)"/>, for each sample count, and
	/// <see cref="BackendContext.MeshletVariantReady"/>): the Hi-Z shader's build and
	/// cull variants have compute stages; a shader without them (depth_only, which has none) doesn't, nor none at all.
	/// </summary>
	[TestMethod]
	public void DeferralNeedsTheSecondPhasesVariants()
	{
		using var backend = new BackendDevice( Device );
		var shader = backend.HiZShader ?? throw Missing.ContentError( "borealis_hiz_cs isn't built" );
		using var drawer = new ShaderDrawer( backend );
		var attributes = new ShaderAttributes();
		Assert.IsTrue( BackendContext.HiZVariantsReady( drawer, shader, attributes, msaa: false ), "borealis_hiz_cs has them for 1x" );
		Assert.IsTrue( BackendContext.HiZVariantsReady( drawer, shader, attributes, msaa: true ), "and for MSAA" );
		var depthOnly = backend.Shaders.Load( "shaders/depth_only.shader" );
		Assert.IsFalse( BackendContext.HiZVariantsReady( drawer, depthOnly, attributes, msaa: false ), "a shader without compute stages doesn't" );
		Assert.IsFalse( BackendContext.HiZVariantsReady( drawer, null, attributes, msaa: false ), "nor no shader" );
		if ( backend.MeshletCullShader is { } meshlets ) Assert.IsTrue( BackendContext.MeshletVariantReady( drawer, meshlets, attributes ), "the meshlet pass's cull variant is there" );
		Assert.IsFalse( BackendContext.MeshletVariantReady( drawer, depthOnly, attributes ), "not where its shader has no compute stage" );
	}

	static GpuTexture Source( BackendDevice backend, float[] depth, int width, int height )
	{
		var bytes = new byte[depth.Length * 4];
		Buffer.BlockCopy( depth, 0, bytes, 0, bytes.Length );
		return backend.CreateTexture( new TextureDesc { Width = width, Height = height, Depth = 1, Format = TextureFormat.R32F, Samples = 1, Mips = 1, Data = bytes }, "Hi-Z source" );
	}

	/// <summary>
	/// One list: a Hi-Z buffer as a view has it (its levels, then its counter, zeroed once), built from each source in turn,
	/// each build copied out before the next. Each build's levels.
	/// </summary>
	float[][] Build( BackendDevice backend, int width, int height, int samples, (TextureHandle Handle, ImageLayout Layout)[] sources )
	{
		var layout = BackendDevice.HiZLayout( width, height );
		var shader = backend.HiZShader ?? throw Missing.ContentError( "borealis_hiz_cs isn't built" );
		var counter = Math.Max( layout.Texels, 1 ) * 4;
		var bytes = layout.Texels * 4L;
		var hiz = Device.CreateBuffer( new BufferInfo { Size = counter + 4L, Usage = BufferUsage.Storage | BufferUsage.CopyDestination | BufferUsage.CopySource, Name = "Hi-Z" } );
		var unused = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Hi-Z test placeholder" } );
		var readback = Device.CreateBuffer( new BufferInfo { Size = bytes * sources.Length, Memory = MemoryLocation.Readback, Name = "Hi-Z readback" } );
		try
		{
			using var drawer = new ShaderDrawer( backend );
			var attributes = new ShaderAttributes();
			var data = new byte[Marshal.SizeOf<BackendContext.HiZConstants>()];
			var constants = new BackendContext.HiZConstants { Width = (uint)layout.Width, Height = (uint)layout.Height, Levels = (uint)layout.Levels, DepthWidth = (uint)width, DepthHeight = (uint)height };

			var list = Device.BeginCommandList( QueueType.Graphics, "Hi-Z build" );
			list.FillBuffer( hiz, 0 );
			list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
			var shaderRead = new HashSet<TextureHandle>();
			for ( int i = 0; i < sources.Length; i++ )
			{
				var (source, from) = sources[i];
				if ( from != ImageLayout.ShaderRead && shaderRead.Add( source ) )
					list.Barrier( TextureBarrier.Transition( source, from, ImageLayout.ShaderRead, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead ) );
				Assert.IsTrue( BackendContext.RecordHiZBuild( list, drawer, shader, attributes, data, constants, hiz, counter, source, samples, unused ), $"build {i} is recorded" );
				list.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.Transfer, MemoryAccess.TransferRead );
				list.CopyBuffer( hiz, 0, readback, bytes * i, bytes );
				list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferRead, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
			}

			list.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
			Device.Wait( Device.Submit( list ) );

			var all = MemoryMarshal.Cast<byte, float>( Device.Map( readback ) ).ToArray();
			return Enumerable.Range( 0, sources.Length ).Select( i => all.AsSpan( (int)(i * layout.Texels), layout.Texels ).ToArray() ).ToArray();
		}
		finally
		{
			Device.WaitIdle();
			Device.Destroy( hiz );
			Device.Destroy( unused );
			Device.Destroy( readback );
		}
	}

	/// <summary>Each pixel's farthest sample (the least of its <paramref name="samples"/>, which follow each other).</summary>
	static float[] Reduce( float[] depth, int width, int height, int samples = 1 )
	{
		var pixels = new float[width * height];
		for ( int p = 0; p < pixels.Length; p++ )
		{
			var far = 1f;
			for ( int s = 0; s < samples; s++ ) far = Math.Min( far, depth[p * samples + s] );
			pixels[p] = far;
		}

		return pixels;
	}

	/// <summary>Every texel of every level against the farthest of the pixels it covers: 4 &lt;&lt; level a side, cut at the edge.</summary>
	static void Check( float[] pixels, float[] texels, int width, int height, string what )
	{
		var layout = BackendDevice.HiZLayout( width, height );
		int offset = 0, levelWidth = layout.Width, levelHeight = layout.Height;
		for ( int level = 0; level < layout.Levels; level++ )
		{
			var side = 4 << level;
			for ( int y = 0; y < levelHeight; y++ )
			{
				for ( int x = 0; x < levelWidth; x++ )
				{
					var far = 1f;
					for ( int j = y * side; j < Math.Min( (y + 1) * side, height ); j++ )
						for ( int i = x * side; i < Math.Min( (x + 1) * side, width ); i++ )
							far = Math.Min( far, pixels[j * width + i] );

					var got = texels[offset + y * levelWidth + x];
					if ( got != far ) Assert.Fail( $"{what}: level {level} ({levelWidth}x{levelHeight} of {layout.Levels}) texel {x},{y}: expected {far}, got {got}" );
				}
			}

			offset += levelWidth * levelHeight;
			(levelWidth, levelHeight) = ((levelWidth + 1) / 2, (levelHeight + 1) / 2);
		}

		Assert.AreEqual( layout.Texels, offset, $"{what}: every level was checked" );
	}
}
