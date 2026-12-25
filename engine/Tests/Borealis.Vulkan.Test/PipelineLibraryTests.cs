using Borealis.Gpu;
using Borealis.Vulkan;
using System.IO;
using BorealisVulkanSample;

namespace BorealisVulkanTests;

/// <summary>
/// Graphics pipelines linked from parts (VK_EXT_graphics_pipeline_library): parts shared by what they read, the fast link
/// replaced by an optimised one in the same handle, parts going with their shaders, and the same pictures as pipelines
/// made whole.
/// </summary>
[TestClass]
public class PipelineLibraryTests : GpuTest
{
	const int Width = 320, Height = 200;

	void RequireLibraries()
	{
		if ( !Device.Capabilities.PipelineLibraries ) Assert.Inconclusive( "The device has no fast-linking graphics pipeline libraries" );
	}

	ShaderHandle Shader( string name ) => Device.CreateShader( Load( name ), name );

	static byte[] Load( string name )
	{
		using var stream = typeof( SampleScene ).Assembly.GetManifestResourceStream( name );
		var bytes = new byte[stream.Length];
		stream.ReadExactly( bytes );
		return bytes;
	}

	static GraphicsPipelineInfo Triangle( ShaderHandle vs, ShaderHandle ps ) => new()
	{
		VertexShader = vs,
		VertexEntry = "MainVs",
		FragmentShader = ps,
		FragmentEntry = "MainPs",
		Topology = PrimitiveTopology.TriangleList,
		ColorFormats = [Format.RGBA8Unorm],
		DepthFormat = Format.D32Float,
		Samples = 1,
		Name = "Triangle",
	};

	/// <summary>
	/// Pipelines that differ only in dynamic state share all four parts; another blend makes only another output part; a
	/// pipeline without a pixel shader has its own fragment part.
	/// </summary>
	[TestMethod]
	public void PartsAreSharedByWhatTheyRead()
	{
		RequireLibraries();
		var vs = Shader( "triangle.vs.spv" );
		var ps = Shader( "triangle.ps.spv" );

		var first = Device.CreateGraphicsPipeline( Triangle( vs, ps ) );
		Assert.AreEqual( 4, Device.PartCount, "one of each part" );

		var culled = Triangle( vs, ps );
		culled.CullMode = CullMode.Back;
		culled.DepthTest = culled.DepthWrite = true;
		culled.DepthCompare = CompareFunction.GreaterEqual;
		var second = Device.CreateGraphicsPipeline( culled );
		Assert.AreEqual( 4, Device.PartCount, "culling and depth state are dynamic: the same parts" );

		var blended = Triangle( vs, ps );
		blended.Blend = [BlendState.AlphaBlend];
		var third = Device.CreateGraphicsPipeline( blended );
		Assert.AreEqual( 5, Device.PartCount, "another output part" );

		var depthOnly = Triangle( vs, default );
		depthOnly.ColorFormats = [];
		var fourth = Device.CreateGraphicsPipeline( depthOnly );
		Assert.AreEqual( 7, Device.PartCount, "a fragment part with no shader, and an output part with no colour" );

		var stats = Device.PipelineLibraryCreation;
		Assert.AreEqual( 7, stats.Parts );
		Assert.AreEqual( 4, stats.Links );

		Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ) );
		foreach ( var pipeline in (ReadOnlySpan<PipelineHandle>)[first, second, third, fourth] )
		{
			Assert.IsTrue( Device.IsOptimised( pipeline ) );
			Device.Destroy( pipeline );
		}

		Device.Destroy( vs );
		Device.Destroy( ps );
		Assert.AreEqual( 5, Device.PartCount, "the shader parts went with their shaders: vertex input, three outputs and the empty fragment part stay" );
	}

	/// <summary>
	/// Parts made ahead are what creating the pipeline then links: it makes none of its own.
	/// </summary>
	[TestMethod]
	public void PreparedPartsMakeCreationALink()
	{
		RequireLibraries();
		var vs = Shader( "triangle.vs.spv" );
		var ps = Shader( "triangle.ps.spv" );

		Device.PreparePipelineParts( Triangle( vs, ps ), PipelineParts.PreRasterization | PipelineParts.FragmentShader );
		Assert.AreEqual( 2, Device.PipelineLibraryCreation.Parts );
		Device.PreparePipelineParts( Triangle( vs, ps ) );
		Assert.AreEqual( 4, Device.PipelineLibraryCreation.Parts, "the shader parts weren't made again" );

		var pipeline = Device.CreateGraphicsPipeline( Triangle( vs, ps ) );
		Assert.AreEqual( 4, Device.PipelineLibraryCreation.Parts );
		Assert.AreEqual( 1, Device.PipelineLibraryCreation.Links );

		Device.Destroy( pipeline );
		Device.Destroy( vs );
		Device.Destroy( ps );
	}

	/// <summary>
	/// The sample scene draws the same with fast links, after their optimised links replace them, and with pipelines made
	/// whole; destroying its shaders before its pipelines leaves the pipelines' parts until the pipelines go.
	/// </summary>
	[TestMethod]
	public void OptimisedLinksReplaceFastOnesAndDrawTheSame()
	{
		RequireLibraries();
		var target = Device.CreateTexture( TextureInfo.RenderTarget( Width, Height, Format.RGBA8Unorm, name: "Target" ) );
		byte[] fast, optimised;
		using ( var scene = new SampleScene( Device, Format.RGBA8Unorm ) )
		{
			fast = Render( Device, scene, target );
			Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ), "the optimised links finish" );
			Assert.AreEqual( 2, Device.PipelineLibraryCreation.Optimised );
			optimised = Render( Device, scene, target );
		}

		// Frames go by so the destroyed pipelines and their parts are freed
		for ( int i = 0; i < 4; i++ ) Device.Wait( Device.Submit( Device.BeginCommandList( QueueType.Graphics, "Frame" ) ) );
		Assert.AreEqual( 4, Device.PartCount, "only the two pipelines' vertex input and output parts are kept" );

		Save( fast, Width, Height, "pipeline-library-fast" );
		CollectionAssert.AreEqual( fast, optimised, "the optimised links draw the same" );

		// Pipelines made whole, and both ways without mesh shaders (push constants visible to fewer stages)
		AssertSame( fast, Draw( libraries: false, meshShaders: true ), "pipelines made whole" );
		AssertSame( fast, Draw( libraries: true, meshShaders: false ), "parts without mesh shaders" );
		AssertSame( fast, Draw( libraries: false, meshShaders: false ), "pipelines made whole without mesh shaders" );
	}

	/// <summary>
	/// A compute shader made first on a device with pipeline libraries, then on one without, reads its push constants on
	/// both, and the other way round. AMD's driver keeps compute pipelines in its shader cache, on disk too, by their layout
	/// but not by the device's pipeline libraries; with the same layouts on both, the second device's dispatch read zeros
	/// and wrote nothing. Each order patches the shader's 0.8 to a value of its own, so it is new to the driver's cache.
	/// </summary>
	[TestMethod]
	public void ComputeReadsItsPushConstantsOnDevicesWithAndWithoutLibraries()
	{
		RequireLibraries();
		foreach ( var librariesFirst in new[] { true, false } )
		{
			var spirv = Load( "pattern.cs.spv" );
			var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( spirv.AsSpan() );
			var at = words.IndexOf( 0x3F4CCCCCu );
			Assert.IsTrue( at > 0, "the pattern shader's 0.8" );
			words[at] -= (uint)Random.Shared.Next( 1, 0x10000 );

			var first = Pattern( spirv, librariesFirst );
			var second = Pattern( spirv, !librariesFirst );
			Assert.IsTrue( first.Distinct().Count() > 50, $"the first device (libraries {librariesFirst}) wrote the pattern" );
			CollectionAssert.AreEqual( first, second, $"the second device (libraries {!librariesFirst}) wrote the same pattern" );
		}
	}

	/// <summary>The pattern compute shader's texture, written on a device of its own, as one colour per pixel.</summary>
	static uint[] Pattern( byte[] spirv, bool libraries )
	{
		var errors = new List<string>();
		var options = new DeviceOptions { Presentation = false, PipelineLibraries = libraries, Validation = true, Message = m => { if ( m.Severity == MessageSeverity.Error ) lock ( errors ) errors.Add( $"{m.Id}: {m.Text}" ); } };
		uint[] pixels;
		using ( var device = Device.Create( options ) )
		{
			Assert.AreEqual( libraries, device.Capabilities.PipelineLibraries );
			var info = TextureInfo.Texture2D( SampleScene.PatternSize, SampleScene.PatternSize, Format.RGBA8Unorm, name: "Pattern" );
			info.Usage |= TextureUsage.Storage;
			var texture = device.CreateTexture( info );
			var shader = device.CreateShader( spirv, "pattern" );
			var pipeline = device.CreateComputePipeline( new ComputePipelineInfo { Shader = shader, Entry = "MainCs", Name = "Pattern" } );

			var list = device.BeginCommandList( QueueType.Graphics, "Pattern" );
			list.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
			list.ClearTexture( texture );
			list.Barrier( TextureBarrier.Transition( texture, ImageLayout.CopyDestination, ImageLayout.General, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite ) );
			list.SetPipeline( pipeline );
			list.PushConstants( new PatternConstants { Target = (uint)device.StorageIndex( texture ), Time = 0.5f, Width = SampleScene.PatternSize, Height = SampleScene.PatternSize } );
			list.Dispatch( SampleScene.PatternSize / 8, SampleScene.PatternSize / 8 );
			device.Wait( device.Submit( list ) );
			pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( GpuTest.ReadBack( device, texture, ImageLayout.General ) ).ToArray();
		}

		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors.Take( 5 ) ) );
		return pixels;
	}

	struct PatternConstants
	{
		public uint Target;
		public float Time;
		public uint Width, Height;
	}

	/// <summary>The sample scene drawn on a device of its own, with the validation layer, which must report nothing.</summary>
	byte[] Draw( bool libraries, bool meshShaders )
	{
		var errors = new List<string>();
		var options = new DeviceOptions { Presentation = false, PipelineLibraries = libraries, MeshShaders = meshShaders, Validation = true, Message = m => { if ( m.Severity == MessageSeverity.Error ) lock ( errors ) errors.Add( $"{m.Id}: {m.Text}" ); } };
		byte[] pixels;
		using ( var device = Device.Create( options ) )
		{
			Assert.AreEqual( libraries && Device.Capabilities.PipelineLibraries, device.Capabilities.PipelineLibraries );
			var target = device.CreateTexture( TextureInfo.RenderTarget( Width, Height, Format.RGBA8Unorm, name: "Target" ) );
			using var scene = new SampleScene( device, Format.RGBA8Unorm );
			pixels = Render( device, scene, target );
		}

		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors.Take( 5 ) ) );
		return pixels;
	}

	void AssertSame( byte[] expected, byte[] actual, string what )
	{
		var differing = 0;
		for ( int i = 0; i < expected.Length; i++ )
		{
			if ( expected[i] != actual[i] ) differing++;
		}

		if ( differing > 0 ) Save( actual, Width, Height, "pipeline-library-" + what.Replace( ' ', '-' ) );
		Assert.AreEqual( 0, differing, $"{what} draw as the parts do: {differing} bytes differ" );
	}

	/// <summary>
	/// A pipeline made on the builders when its parts aren't made: creating it doesn't wait, and a list that binds it before
	/// it's made skips its draws rather than stalling the recording thread. Once the builders finish, draws draw; one whose
	/// parts are all made links at once.
	/// </summary>
	[TestMethod]
	public void DrawsOfUnreadyPipelinesWaitForThem()
	{
		var vs = Shader( "triangle.vs.spv" );
		var ps = Shader( "triangle.ps.spv" );
		var info = Triangle( vs, ps );
		info.DepthFormat = Format.Unknown;
		info.MadeOnBuilders = true;
		Device.PipelinesOnBuilders = true;
		Device.HoldBuilders = true;
		var pipeline = Device.CreateGraphicsPipeline( info );
		Assert.IsFalse( Device.IsReady( pipeline ), "nothing was made yet: the builders make it" );

		var target = Device.CreateTexture( TextureInfo.RenderTarget( 64, 64, Format.RGBA8Unorm, name: "Target" ) );
		int Draw( ImageLayout from, bool wait, out int skipped, out int waited )
		{
			var list = Device.BeginCommandList( QueueType.Graphics, "Draw" );
			list.WaitForPipelines = wait;
			list.Barrier( TextureBarrier.Transition( target, from, ImageLayout.ColorTarget, PipelineStage.ColorTargetOutput, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
			list.BeginRendering( [ColorTarget.Of( target, System.Numerics.Vector4.Zero )] );
			list.SetViewport( 0, 0, 64, 64 );
			list.SetScissor( 0, 0, 64, 64 );
			list.SetPipeline( pipeline );
			list.PushConstants( new System.Numerics.Vector4( 0, 0, 1, 0 ) );
			list.Draw( 3 );
			list.EndRendering();
			skipped = list.SkippedDraws;
			waited = list.WaitedPipelines;
			var draws = list.Counts.Draws;
			Device.Wait( Device.Submit( list ) );
			return draws;
		}

		try
		{
			// Default command lists skip while builders are held so live frames never stall
			Assert.AreEqual( 0, Draw( ImageLayout.Undefined, wait: false, out var skippedFirst, out var waitedFirst ), "skipped while building" );
			Assert.AreEqual( 1, skippedFirst );
			Assert.AreEqual( 0, waitedFirst );
			Assert.IsFalse( Device.IsReady( pipeline ) );

			// Command lists with WaitForPipelines (one-shot captures / -wait-for-shaders) wait and draw
			Assert.AreEqual( 1, Draw( ImageLayout.ColorTarget, wait: true, out var skippedWait, out var waitedDraw ), "waited and drew when asked" );
			Assert.AreEqual( 0, skippedWait );
			Assert.AreEqual( 1, waitedDraw );
			Assert.IsTrue( Device.IsReady( pipeline ) );
		}
		finally
		{
			Device.HoldBuilders = false;
		}

		Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
		Assert.IsTrue( Device.IsReady( pipeline ) );
		Assert.AreEqual( 1, Draw( ImageLayout.ColorTarget, wait: false, out var skippedAfter, out var waitedAfter ) );
		Assert.AreEqual( 0, skippedAfter + waitedAfter );

		var stats = Device.DeferredPipelines;
		Assert.AreEqual( 1, stats.Made );
		Assert.AreEqual( 0, stats.Pending );
		Assert.AreEqual( 1, stats.Waits );
		Assert.AreEqual( 1, stats.SkippedDraws );

		// The same again links its made parts at once
		if ( Device.Capabilities.PipelineLibraries ) Assert.IsTrue( Device.IsReady( Device.CreateGraphicsPipeline( info ) ) );
		Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ) );
	}

	/// <summary>
	/// The builders start pipelines draws asked for before the fragment parts split off for them: with a backlog each builder
	/// makes a pipeline, rather than all of them making split parts before any pipeline is linked.
	/// </summary>
	[TestMethod]
	public void BuildersStartDeferredPipelinesBeforeTheirSplitParts()
	{
		RequireLibraries();
		var taken = new List<bool>();
		Device.PipelinesOnBuilders = true;
		Device.HoldBuilders = true;
		Device.BuilderTook = ( pipeline, _ ) => taken.Add( pipeline );
		try
		{
			var vs = Shader( "triangle.vs.spv" );
			var ps = Shader( "triangle.ps.spv" );
			var pipelines = new List<PipelineHandle>();
			foreach ( var format in new[] { Format.RGBA8Unorm, Format.BGRA8Unorm, Format.RGBA16Float } )
			{
				var info = Triangle( vs, ps );
				info.DepthFormat = Format.Unknown;
				info.ColorFormats = [format];
				info.MadeOnBuilders = true;
				pipelines.Add( Device.CreateGraphicsPipeline( info ) );
			}

			Assert.IsFalse( pipelines.Any( Device.IsReady ), "nothing made while held" );
			Device.HoldBuilders = false;
			Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
			Assert.IsTrue( pipelines.All( Device.IsReady ), "all made" );
			var order = string.Join( ", ", taken.Select( t => t ? "pipeline" : "part" ) );
			Assert.AreEqual( 6, taken.Count, $"three pipelines and their split parts: {order}" );
			Assert.IsTrue( taken.Take( 3 ).All( t => t ), $"the pipelines first: {order}" );
		}
		finally
		{
			Device.HoldBuilders = false;
			Device.BuilderTook = null;
		}
	}

	/// <summary>
	/// A draw waiting for a pending pipeline (<see cref="Device.WaitForPipeline"/>) doesn't wait behind the builders' backlog:
	/// it takes its own from the queue and makes it, so a view drawn now never waits for what a capture's face asked for first.
	/// </summary>
	[TestMethod]
	public void AWaitTakesItsPipelineAheadOfTheBacklog()
	{
		Device.PipelinesOnBuilders = true;
		Device.HoldBuilders = true;
		try
		{
			var vs = Shader( "triangle.vs.spv" );
			var ps = Shader( "triangle.ps.spv" );
			var pipelines = new List<PipelineHandle>();
			foreach ( var format in new[] { Format.RGBA8Unorm, Format.BGRA8Unorm, Format.RGBA16Float } )
			{
				var info = Triangle( vs, ps );
				info.DepthFormat = Format.Unknown;
				info.ColorFormats = [format];
				info.CullMode = CullMode.Front;
				info.MadeOnBuilders = true;
				info.Name = $"waited for {format}";
				pipelines.Add( Device.CreateGraphicsPipeline( info ) );
			}

			Assert.IsTrue( Device.WaitForPipeline( pipelines[2] ), "made by the wait, the builders held" );
			Assert.IsTrue( Device.IsReady( pipelines[2] ) );
			Assert.IsFalse( Device.IsReady( pipelines[0] ) || Device.IsReady( pipelines[1] ), "the rest are still the builders'" );
			Assert.AreEqual( 2, Device.DeferredPipelines.Pending );
			Device.HoldBuilders = false;
			Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
			Assert.IsTrue( pipelines.All( Device.IsReady ), "all made" );
		}
		finally
		{
			Device.HoldBuilders = false;
		}
	}

	/// <summary>
	/// The builder threads run below normal priority while frames are watched (<see cref="Device.BuildersYield"/>), so the
	/// threads making frames (the game's physics workers wait for each other) take a processor from them first, and at normal
	/// priority behind a loading screen; builders already running change with it.
	/// </summary>
	[TestMethod]
	public void BuildersYieldToFrameThreadsWhileFramesAreWatched()
	{
		if ( Environment.GetEnvironmentVariable( "BOREALIS_BUILDER_PRIORITY" ) is not null ) Assert.Inconclusive( "BOREALIS_BUILDER_PRIORITY holds the builders' priority" );
		Device.StartBuildersNow();
		var started = Device.BuilderPriorities;
		Assert.IsTrue( started.Length > 0 );
		CollectionAssert.AreEqual( Enumerable.Repeat( System.Threading.ThreadPriority.Normal, started.Length ).ToArray(), started, "behind a loading screen (the default): normal" );

		Device.BuildersYield = true;
		CollectionAssert.AreEqual( Enumerable.Repeat( System.Threading.ThreadPriority.BelowNormal, started.Length ).ToArray(), Device.BuilderPriorities, "frames watched: below normal" );

		Device.BuildersYield = false;
		CollectionAssert.AreEqual( Enumerable.Repeat( System.Threading.ThreadPriority.Normal, started.Length ).ToArray(), Device.BuilderPriorities, "a load again: normal" );
	}

	/// <summary>
	/// Parts made on the builder threads, ahead or for a pipeline being linked, aren't pipelines a draw is waiting for: the
	/// deferred pipelines' pending count leaves them out however far they've got (a test of a draw's deferred pipeline read
	/// two while its fragment part was still being made).
	/// </summary>
	[TestMethod]
	public void PartsBeingMadeArentPendingPipelines()
	{
		RequireLibraries();
		var vs = Shader( "triangle.vs.spv" );
		var ps = Shader( "triangle.ps.spv" );

		// Output and fragment parts for each target: enough to keep the builders busy while it's read
		Format[] formats = [Format.RGBA8Unorm, Format.BGRA8Unorm, Format.RGBA16Float, Format.R32Float, Format.RG16Float, Format.RGB10A2Unorm];
		foreach ( var format in formats )
		{
			foreach ( var samples in new[] { 1, 2, 4 } )
			{
				var info = Triangle( vs, ps );
				info.ColorFormats = [format];
				info.Samples = samples;
				Device.QueuePipelineParts( info );
			}
		}

		var most = 0;
		var reads = 0;
		while ( !Device.WaitForPendingPipelines( TimeSpan.Zero ) )
		{
			most = Math.Max( most, Device.DeferredPipelines.Pending );
			reads++;
		}

		Assert.IsTrue( Device.PipelineLibraryCreation.Parts > 0, "parts were made" );
		Assert.AreEqual( 0, most, $"pending deferred pipelines while only parts were made ({reads} reads)" );
		Device.Destroy( vs );
		Device.Destroy( ps );
	}

	void RequireMeshShaders()
	{
		if ( !Device.Capabilities.MeshShaders ) Assert.Inconclusive( "The device has no mesh shaders" );
	}

	/// <summary><see cref="Triangle"/> drawn by a task and a mesh shader in place of the vertex shader and vertex input.</summary>
	static GraphicsPipelineInfo MeshTriangle( ShaderHandle ts, ShaderHandle ms, ShaderHandle ps )
	{
		var info = Triangle( default, ps );
		info.VertexEntry = null;
		info.TaskShader = ts;
		info.TaskEntry = "MainTs";
		info.MeshShader = ms;
		info.MeshEntry = "MainMs";
		info.Name = "Mesh triangle";
		return info;
	}

	/// <summary>
	/// A mesh pipeline links three parts, no vertex input: its task and mesh shaders make the pre-rasterisation part, made
	/// ahead like any other, and a vertex pipeline with the same pixel shader and targets shares its fragment and output
	/// parts. Its pre-rasterisation part goes with its task shader.
	/// </summary>
	[TestMethod]
	public void MeshPipelinesLinkThreeParts()
	{
		RequireLibraries();
		RequireMeshShaders();
		var ts = Shader( "meshtriangle.ts.spv" );
		var ms = Shader( "meshtriangle.ms.spv" );
		var ps = Shader( "triangle.ps.spv" );

		Device.PreparePipelineParts( MeshTriangle( ts, ms, ps ) );
		Assert.AreEqual( 3, Device.PipelineLibraryCreation.Parts, "pre-rasterisation, fragment and output: no vertex input" );
		var mesh = Device.CreateGraphicsPipeline( MeshTriangle( ts, ms, ps ) );
		Assert.AreEqual( 3, Device.PipelineLibraryCreation.Parts, "creating it made no part of its own" );
		Assert.AreEqual( 1, Device.PipelineLibraryCreation.Links );
		Assert.AreEqual( 3, Device.PartCount );

		var vs = Shader( "triangle.vs.spv" );
		var vertex = Device.CreateGraphicsPipeline( Triangle( vs, ps ) );
		Assert.AreEqual( 5, Device.PartCount, "the vertex pipeline's own vertex input and pre-rasterisation parts" );
		Assert.AreEqual( 2, Device.PipelineLibraryCreation.Links );

		Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ) );
		Assert.IsTrue( Device.IsOptimised( mesh ), "the mesh pipeline's optimised link replaced its fast one" );
		Device.Destroy( mesh );
		Device.Destroy( vertex );
		for ( int i = 0; i < 4; i++ ) Device.Wait( Device.Submit( Device.BeginCommandList( QueueType.Graphics, "Frame" ) ) );

		Device.Destroy( ts );
		Assert.AreEqual( 4, Device.PartCount, "the mesh pre-rasterisation part went with its task shader" );
		Device.Destroy( ms );
		Device.Destroy( vs );
		Device.Destroy( ps );
	}

	/// <summary>
	/// A mesh pipeline linked from parts draws what one made whole does, fast and optimised, with validation reporting
	/// nothing; and the same triangle as the vertex pipeline it copies.
	/// </summary>
	[TestMethod]
	public void MeshPipelinesDrawTheSameLinkedAsWhole()
	{
		RequireLibraries();
		RequireMeshShaders();
		var ts = Shader( "meshtriangle.ts.spv" );
		var ms = Shader( "meshtriangle.ms.spv" );
		var vs = Shader( "triangle.vs.spv" );
		var ps = Shader( "triangle.ps.spv" );

		var mesh = Device.CreateGraphicsPipeline( NoDepth( MeshTriangle( ts, ms, ps ) ) );
		Assert.AreEqual( 1, Device.PipelineLibraryCreation.Links, "linked from parts" );
		var fast = DrawTriangle( Device, mesh, true );
		Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ) );
		Assert.IsTrue( Device.IsOptimised( mesh ) );
		var optimised = DrawTriangle( Device, mesh, true );
		var vertex = DrawTriangle( Device, Device.CreateGraphicsPipeline( NoDepth( Triangle( vs, ps ) ) ), false );

		Save( fast, Width, Height, "pipeline-library-mesh" );
		Assert.IsTrue( fast.Where( ( b, i ) => i % 4 == 0 && b > 128 ).Any(), "the triangle drew" );
		AssertSame( fast, optimised, "the optimised mesh link" );
		AssertSame( fast, vertex, "the vertex pipeline" );

		// Made whole, on a device of its own without pipeline libraries
		var errors = new List<string>();
		byte[] whole;
		using ( var device = Device.Create( new DeviceOptions { Presentation = false, PipelineLibraries = false, Validation = true, Message = m => { if ( m.Severity == MessageSeverity.Error ) lock ( errors ) errors.Add( $"{m.Id}: {m.Text}" ); } } ) )
		{
			Assert.IsFalse( device.Capabilities.PipelineLibraries );
			ShaderHandle Make( string name ) => device.CreateShader( Load( name ), name );
			whole = DrawTriangle( device, device.CreateGraphicsPipeline( NoDepth( MeshTriangle( Make( "meshtriangle.ts.spv" ), Make( "meshtriangle.ms.spv" ), Make( "triangle.ps.spv" ) ) ) ), true );
		}

		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors.Take( 5 ) ) );
		AssertSame( fast, whole, "the mesh pipeline made whole" );
	}

	/// <summary>
	/// A pixel shader that discards two pixels of each quad and takes derivatives after draws without them from its first
	/// link, as its optimised link does, with the discard as OpDemoteToHelperInvocation and as OpKill. AMD's driver draws them
	/// in a fast link (<c>Device.LinksDiscardsOptimised</c> links such pipelines optimised at once there).
	/// </summary>
	[TestMethod]
	[DataRow( "discard.ps.spv" )]
	[DataRow( "discardkill.ps.spv" )]
	public void DiscardingPixelShadersDiscardFromTheFirstLink( string pixelShader )
	{
		RequireLibraries();
		var info = NoDepth( Triangle( Shader( "triangle.vs.spv" ), Shader( pixelShader ) ) );

		// The first link stays: no optimised link replaces it
		Device.OptimisesLinks = false;
		var first = Device.CreateGraphicsPipeline( info );
		var drawn = DrawTriangle( Device, first, false );
		Device.OptimisesLinks = true;
		var linked = Device.CreateGraphicsPipeline( info );
		Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ) );
		Assert.IsTrue( Device.IsOptimised( linked ) );
		var optimised = DrawTriangle( Device, linked, false );
		if ( Device.LinksDiscardsOptimised ) Assert.IsTrue( Device.IsOptimised( first ), "linked optimised at once" );

		static (int Kept, int Discarded) Count( byte[] pixels )
		{
			int kept = 0, discarded = 0;
			for ( int y = 0; y < Height; y++ )
			{
				for ( int x = 0; x < Width; x++ )
				{
					if ( pixels[(y * Width + x) * 4 + 3] == 0 ) continue;
					if ( ((x ^ y) & 1) != 0 ) discarded++;
					else kept++;
				}
			}

			return (kept, discarded);
		}

		var (optimisedKept, optimisedDiscarded) = Count( optimised );
		var (firstKept, firstDiscarded) = Count( drawn );
		Assert.IsTrue( optimisedKept > 1000, $"the optimised link drew {optimisedKept} pixels" );
		Assert.AreEqual( 0, optimisedDiscarded, "the optimised link drew no discarded pixel" );
		Assert.AreEqual( optimisedKept, firstKept, "the first link drew the same pixels" );
		Assert.AreEqual( 0, firstDiscarded, "the first link drew no discarded pixel" );
	}

	/// <summary>
	/// A pipeline linked optimised at once (<c>Device.LinksDiscardsOptimised</c>) whose parts aren't made is made whole, with
	/// no parts: the optimised link compiled it again after its parts. One whose parts are made is linked from them. Both
	/// draw what a fast link of a pixel shader that doesn't discard would.
	/// </summary>
	[TestMethod]
	public void PipelinesLinkedOptimisedAtOnceWithoutPartsAreMadeWhole()
	{
		RequireLibraries();
		var links = Device.LinksDiscardsOptimised;
		Device.LinksDiscardsOptimised = true;
		try
		{
			// Whether a shader discards is read as its module is made
			var info = NoDepth( Triangle( Shader( "triangle.vs.spv" ), Shader( "discard.ps.spv" ) ) );
			var parts = Device.PartCount;
			var whole = Device.WholeAtOnceCreation.Made;
			var first = Device.CreateGraphicsPipeline( info );
			Assert.AreEqual( parts, Device.PartCount, "no part made" );
			Assert.AreEqual( whole + 1, Device.WholeAtOnceCreation.Made, "made whole" );
			Assert.IsTrue( Device.IsOptimised( first ), "as optimised as an optimised link" );
			var drawn = DrawTriangle( Device, first, false );

			Device.PreparePipelineParts( info );
			var linked = Device.CreateGraphicsPipeline( info );
			Assert.AreEqual( whole + 1, Device.WholeAtOnceCreation.Made, "linked from the parts made" );
			Assert.IsTrue( Device.IsOptimised( linked ), "linked optimised" );
			AssertSame( DrawTriangle( Device, linked, false ), drawn, "the link and the whole pipeline" );
		}
		finally
		{
			Device.LinksDiscardsOptimised = links;
		}
	}

	/// <summary>
	/// A guess at the parts of a pipeline linked optimised at once (<c>Device.LinksDiscardsOptimised</c>: its pixel shader
	/// discards) isn't queued: the pipeline is made whole, or compiled again in its optimised link, so no guessed part would be
	/// linked. A guess at one that fast links is made. Before, a cold Flatgrass load's guesses were 55 s of the builders'
	/// processor time on an RX 5700 XT, 79 of 82 parts never linked.
	/// </summary>
	[TestMethod]
	public void GuessesAtPipelinesLinkedOptimisedAtOnceAreSkipped()
	{
		RequireLibraries();
		var links = Device.LinksDiscardsOptimised;
		Device.LinksDiscardsOptimised = true;
		try
		{
			// Whether a shader discards is read as its module is made
			var vs = Shader( "triangle.vs.spv" );
			var discarding = NoDepth( Triangle( vs, Shader( "discard.ps.spv" ) ) );
			var skipped = Device.GuessesSkipped;
			var parts = Device.PartCount;
			Device.QueuePipelineParts( discarding, PipelineParts.PreRasterization | PipelineParts.FragmentShader, speculative: true );
			Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
			Assert.AreEqual( skipped + 1, Device.GuessesSkipped, "the discarding one's guess skipped" );
			Assert.AreEqual( parts, Device.PartCount, "no part made for it" );

			// Constants no other test's parts have, so its parts are made here
			var plain = NoDepth( Triangle( vs, Shader( "triangle.ps.spv" ) ) );
			plain.VertexConstants = [new SpecializationConstant( 4242, 7 )];
			plain.FragmentConstants = [new SpecializationConstant( 4242, 7 )];
			var guessed = Device.PartGuesses.Made;
			Device.QueuePipelineParts( plain, PipelineParts.PreRasterization | PipelineParts.FragmentShader, speculative: true );
			Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
			Assert.AreEqual( skipped + 1, Device.GuessesSkipped );
			Assert.AreEqual( guessed + 2, Device.PartGuesses.Made, "the fast-linking one's parts made" );
		}
		finally
		{
			Device.LinksDiscardsOptimised = links;
		}
	}

	/// <summary>
	/// Optimised links wait while they're held (<c>Device.HoldOptimisedLinks</c>, set behind a loading screen), the fast link
	/// drawing meanwhile, and are made once they're let go. Behind a cold Flatgrass load's screen they took 35 s of the
	/// processors from the pipelines the load waited for.
	/// </summary>
	[TestMethod]
	public void OptimisedLinksWaitWhileHeld()
	{
		RequireLibraries();
		var info = NoDepth( Triangle( Shader( "triangle.vs.spv" ), Shader( "triangle.ps.spv" ) ) );
		info.Name = "held optimised link";
		info.CullMode = CullMode.Front;
		Device.HoldOptimisedLinks = true;
		try
		{
			var pipeline = Device.CreateGraphicsPipeline( info );
			Assert.IsFalse( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 2 ) ), "held" );
			Assert.IsFalse( Device.IsOptimised( pipeline ), "the fast link draws meanwhile" );
			Device.HoldOptimisedLinks = false;
			Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ), "made once let go" );
			Assert.IsTrue( Device.IsOptimised( pipeline ) );
		}
		finally
		{
			Device.HoldOptimisedLinks = false;
		}
	}

	static GraphicsPipelineInfo NoDepth( GraphicsPipelineInfo info )
	{
		info.DepthFormat = Format.Unknown;
		return info;
	}

	/// <summary>One triangle with this pipeline into a cleared target: three vertices, or one task group.</summary>
	static byte[] DrawTriangle( Device device, PipelineHandle pipeline, bool mesh )
	{
		var target = device.CreateTexture( TextureInfo.RenderTarget( Width, Height, Format.RGBA8Unorm, name: "Target" ) );
		var arguments = device.CreateBuffer( new BufferInfo { Size = 12, Usage = BufferUsage.Indirect, Name = "Task groups" } );
		device.WriteBuffer<int>( arguments, [1, 1, 1] );

		var list = device.BeginCommandList( QueueType.Graphics, "Triangle" );
		list.Barrier( TextureBarrier.Transition( target, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.ColorTargetOutput, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
		list.BeginRendering( [ColorTarget.Of( target, System.Numerics.Vector4.Zero )] );
		list.SetViewport( 0, 0, Width, Height );
		list.SetScissor( 0, 0, Width, Height );
		list.SetPipeline( pipeline );
		list.PushConstants( new System.Numerics.Vector4( 0, 0, 1, 0 ) );
		if ( mesh ) list.DrawMeshTasksIndirect( arguments, 0 );
		else list.Draw( 3 );
		list.EndRendering();
		list.Barrier( TextureBarrier.Transition( target, ImageLayout.ColorTarget, ImageLayout.ShaderRead, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite, PipelineStage.FragmentShader, MemoryAccess.ShaderRead ) );
		device.Wait( device.Submit( list ) );

		var pixels = ReadBack( device, target );
		device.Destroy( arguments );
		device.Destroy( target );
		return pixels;
	}

	/// <summary>A pipeline destroyed before its optimised link finishes: the link is thrown away, nothing leaks.</summary>
	[TestMethod]
	public void PipelinesDestroyedWhileOptimisingGo()
	{
		RequireLibraries();
		var vs = Shader( "triangle.vs.spv" );
		var ps = Shader( "triangle.ps.spv" );
		for ( int i = 0; i < 8; i++ )
		{
			var info = Triangle( vs, ps );
			info.Blend = [new BlendState { WriteMask = 1 + i }];
			Device.Destroy( Device.CreateGraphicsPipeline( info ) );
		}

		Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ) );
		for ( int i = 0; i < 4; i++ ) Device.Wait( Device.Submit( Device.BeginCommandList( QueueType.Graphics, "Frame" ) ) );
		Device.Destroy( vs );
		Device.Destroy( ps );
		StringAssert.Contains( Device.DescribeResources(), " 0 pipelines" );
	}

	/// <summary>
	/// A shader part is keyed by its SPIR-V and what its layout's sets hold: a second module of the same SPIR-V with an
	/// identically defined binding layout links the parts the first made; they go when the last such module does.
	/// </summary>
	[TestMethod]
	public void PartsAreSharedBySpirvAndSetContents()
	{
		RequireLibraries();
		BindingSlot[] slots = [new( 0, BindingType.UniformBuffer, ShaderStages.Vertex | ShaderStages.Fragment )];
		var first = Triangle( Shader( "triangle.vs.spv" ), Shader( "triangle.ps.spv" ) );
		first.Sets = [Device.CreateBindingLayout( slots )];
		var second = Triangle( Shader( "triangle.vs.spv" ), Shader( "triangle.ps.spv" ) );
		second.Sets = [Device.CreateBindingLayout( slots )];

		ulong Module( ShaderHandle shader ) => Device.Shaders.Get( shader.Index, shader.Generation ).Module;
		Assert.AreNotEqual( first.VertexShader, second.VertexShader );
		Assert.AreEqual( Module( first.VertexShader ), Module( second.VertexShader ) );
		Assert.AreEqual( Module( first.FragmentShader ), Module( second.FragmentShader ) );
		Assert.AreNotEqual( Module( first.VertexShader ), Module( first.FragmentShader ) );

		var a = Device.CreateGraphicsPipeline( first );
		Assert.AreEqual( 4, Device.PipelineLibraryCreation.Parts );
		var b = Device.CreateGraphicsPipeline( second );
		Assert.AreEqual( 4, Device.PipelineLibraryCreation.Parts, "the same SPIR-V and set contents: no new parts" );
		Assert.AreEqual( 4, Device.PartCount );

		Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ) );
		Device.Destroy( a );
		Device.Destroy( b );
		for ( int i = 0; i < 4; i++ ) Device.Wait( Device.Submit( Device.BeginCommandList( QueueType.Graphics, "Frame" ) ) );
		Device.Destroy( first.VertexShader );
		Device.Destroy( first.FragmentShader );
		Assert.AreEqual( 4, Device.PartCount, "modules of that SPIR-V are still alive" );
		Device.Destroy( second.VertexShader );
		Device.Destroy( second.FragmentShader );
		Assert.AreEqual( 2, Device.PartCount, "the shader parts went with the last modules" );
	}

	[TestMethod]
	public void FragmentManifestKeepsMultisamplingForSampleRateShaders()
	{
		var info = Triangle( Shader( "triangle.vs.spv" ), Shader( "triangle.ps.spv" ) );
		info.Samples = 4;
		info.AlphaToCoverage = true;
		var line = PipelinePartManifest.Write( PipelineParts.FragmentShader, info, 1, [], fragmentMultisampling: true );
		Assert.IsTrue( PipelinePartManifest.Read( line, out var kind, out _, out var replay, out _ ) );
		Assert.AreEqual( PipelineParts.FragmentShader, kind );
		Assert.AreEqual( 4, replay.Samples );
		Assert.IsTrue( replay.AlphaToCoverage );
		Assert.IsFalse( replay.FragmentWave32 );
		Device.Destroy( info.VertexShader );
		Device.Destroy( info.FragmentShader );
	}

	/// <summary>
	/// The part manifest: a run records the parts its pipelines linked beside the pipeline cache; the next run makes the
	/// vertex input and output parts when its device is made and the shader parts as their modules are, so a pipeline asked
	/// for afterwards is ready at once and makes no part. Lines that don't read are dropped; a damaged file is an empty one.
	/// </summary>
	[TestMethod]
	public void PartManifestMakesPartsBeforeFirstUse()
	{
		RequireLibraries();
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-part-manifest-{Environment.ProcessId}-{Guid.NewGuid():n}" );
		var errors = new List<string>();
		Device Open( bool defer = false ) => Device.Create( new DeviceOptions
		{
			Presentation = false,
			Validation = true,
			PipelineCacheFolder = folder,
			DeferRecordedShaders = defer,
			PipelinePartManifest = true,
			Message = m => { if ( m.Severity == MessageSeverity.Error ) lock ( errors ) errors.Add( $"{m.Id}: {m.Text}" ); },
		} );

		GraphicsPipelineInfo Info( Device device )
		{
			var info = Triangle( device.CreateShader( Load( "triangle.vs.spv" ), "vs" ), device.CreateShader( Load( "triangle.ps.spv" ), "ps" ) );
			info.Sets = [device.CreateBindingLayout( [new BindingSlot( 0, BindingType.UniformBuffer, ShaderStages.Vertex | ShaderStages.Fragment )] )];
			info.FragmentWave32 = true;
			info.MadeOnBuilders = true;
			return info;
		}

		try
		{
			using ( var device = Open() )
			{
				device.PipelinesOnBuilders = false;
				Assert.AreEqual( 0, device.PartManifest.Loaded );
				var first = Info( device );
				device.CreateGraphicsPipeline( first );
				Assert.AreEqual( 4, device.PartManifest.Recorded );
				Assert.IsFalse( device.PartsRecorded( first.VertexShader ), "parts linked this run don't stop guesses" );
			}

			var file = Path.Combine( folder, "pipeline-parts.txt" );
			Assert.IsTrue( File.Exists( file ) );
			Assert.AreEqual( 2, Directory.GetFiles( Path.Combine( folder, "spirv" ), "*.spv" ).Length, "the vertex and pixel shaders' SPIR-V" );
			using ( var device = Open( defer: true ) )
			{
				Assert.AreEqual( 2, device.PartManifest.Queued, "only vertex input and output at the menu" );
				device.CreateShader( Load( "triangle.vs.spv" ), "requested at the menu" );
				Assert.AreEqual( 3, device.PartManifest.Queued );
				device.PrewarmRecordedShaders();
				device.PrewarmRecordedShaders();
				Assert.IsTrue( device.WaitForPendingPipelines( TimeSpan.FromSeconds( 30 ) ) );
				Assert.AreEqual( 4, device.PartManifest.Queued, "game load picks up the remaining shader once" );
			}
			File.AppendAllLines( file, ["1\tP\tnot a hash", "garbage", "1\tO\t999.1\t1\t1\t0"] );

			using ( var device = Open() )
			{
				Assert.AreEqual( 4, device.PartManifest.Loaded, "the four parts; the lines that don't read are dropped" );

				// From the SPIR-V kept beside the manifest: before any module of the program is made
				var clock = System.Diagnostics.Stopwatch.StartNew();
				while ( device.PipelineLibraryCreation.Parts < 4 && clock.Elapsed < TimeSpan.FromSeconds( 60 ) ) System.Threading.Thread.Sleep( 10 );
				Assert.AreEqual( 4, device.PipelineLibraryCreation.Parts, "made from the kept SPIR-V, before the program's modules" );
				var info = Info( device );
				Assert.IsTrue( device.PartsRecorded( info.VertexShader ) && device.PartsRecorded( info.FragmentShader ) );
				Assert.IsTrue( device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
				Assert.AreEqual( 4, device.PartManifest.Queued );
				Assert.AreEqual( 4, device.PipelineLibraryCreation.Parts, "made before any pipeline was asked for" );

				device.PipelinesOnBuilders = true;
				var pipeline = device.CreateGraphicsPipeline( info );
				Assert.IsTrue( device.IsReady( pipeline ), "its parts were all made: linked at once" );
				Assert.AreEqual( 4, device.PipelineLibraryCreation.Parts );
				Assert.IsTrue( device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ) );
			}

			Assert.IsFalse( File.ReadAllText( file ).Contains( "garbage" ), "lines that don't read aren't written back" );
			File.WriteAllText( file, "not a manifest\n\x01\x02" );
			using ( var device = Open() ) Assert.AreEqual( 0, device.PartManifest.Loaded, "a damaged file is an empty one" );
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, recursive: true );
		}

		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors.Take( 5 ) ) );
	}

	[TestMethod]
	public void PartManifestKeepsEachGamesParts()
	{
		RequireLibraries();
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-game-manifest-{Environment.ProcessId}-{Guid.NewGuid():n}" );
		Device Open() => Device.Create( new DeviceOptions { Presentation = false, PipelineCacheFolder = folder, PipelinePartManifest = true, DeferRecordedShaders = true } );
		int Replayed( string game )
		{
			using var device = Open();
			device.PrewarmRecordedShaders( game );
			Assert.IsTrue( device.WaitForPendingPipelines( TimeSpan.FromSeconds( 30 ) ) );
			return device.PartManifest.Queued;
		}

		try
		{
			using ( var device = Open() )
			{
				device.PrewarmRecordedShaders( "first" );
				var graphics = device.CreateGraphicsPipeline( Triangle( device.CreateShader( Load( "triangle.vs.spv" ), "vs" ), device.CreateShader( Load( "triangle.ps.spv" ), "ps" ) ) );
				device.CreateComputePipeline( new ComputePipelineInfo { Shader = device.CreateShader( Load( "pattern.cs.spv" ), "pattern" ), Entry = "MainCs" } );

				device.PrewarmRecordedShaders( "second" );
				var list = device.BeginCommandList( QueueType.Graphics, "Second game" );
				list.SetPipeline( graphics );
				device.Wait( device.Submit( list ) );
			}

			Assert.AreEqual( 5, Replayed( "first" ) );
			Assert.AreEqual( 4, Replayed( "second" ), "not the compute pipeline, which it never used" );
			Assert.AreEqual( 0, Replayed( "third" ) );
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, recursive: true );
		}
	}

	/// <summary>
	/// The module manifest: a run records the modules its variants made; the next run makes them as their compiled file
	/// loads, before any variant asks, and their recorded parts follow (the part manifest).
	/// </summary>
	[TestMethod]
	public void ModuleManifestMakesVariantModulesAsTheirFileLoads()
	{
		RequireLibraries();
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-module-manifest-{Environment.ProcessId}-{Guid.NewGuid():n}" );
		Device Open() => Device.Create( new DeviceOptions { Presentation = false, PipelineCacheFolder = folder, PipelinePartManifest = true } );
		try
		{
			using ( var device = Open() )
			using ( var library = new Borealis.Shaders.ShaderLibrary( device, ShaderFileTests.Files, Borealis.Source2.Shaders.Source2ShaderReader.Instance ) )
			{
				var shader = library.Load( "shaders/unlit.shader" );
				Assert.IsNotNull( library.Variant( shader, "Default", new int[shader.Features.StaticCombos.Length] ).Vertex.Module );
				Assert.IsTrue( library.ModuleManifest.Recorded >= 2, "its vertex and pixel modules" );
				device.SavePipelineCache();
			}

			using ( var device = Open() )
			using ( var library = new Borealis.Shaders.ShaderLibrary( device, ShaderFileTests.Files, Borealis.Source2.Shaders.Source2ShaderReader.Instance ) )
			{
				var recorded = library.ModuleManifest.Loaded;
				Assert.IsTrue( recorded >= 2 );
				library.Load( "shaders/unlit.shader" );
				var clock = System.Diagnostics.Stopwatch.StartNew();
				while ( library.ModuleManifest.Made < recorded && clock.Elapsed < TimeSpan.FromSeconds( 30 ) ) System.Threading.Thread.Sleep( 10 );
				Assert.AreEqual( recorded, library.ModuleManifest.Made, "made as the file loaded, before any variant" );
			}
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, recursive: true );
		}
	}

	/// <summary>
	/// The part manifest keeps its lines in the order the last run first linked them, which is the order the next run
	/// makes them: a first frame's parts come first.
	/// </summary>
	[TestMethod]
	public void PartManifestReplaysInLastRunsOrder()
	{
		var file = Path.Combine( Path.GetTempPath(), $"borealis-part-order-{Environment.ProcessId}-{Guid.NewGuid():n}.txt" );
		static string Output( Format format ) => PipelinePartManifest.Write( PipelineParts.FragmentOutput, new GraphicsPipelineInfo { ColorFormats = [format], Samples = 1 }, 0, null );
		var (a, b, c) = (Output( Format.RGBA8Unorm ), Output( Format.RGBA16Float ), Output( Format.R32Uint ));
		try
		{
			var first = new PipelinePartManifest( file );
			first.Use( a );
			first.Use( b );
			first.Use( c );
			Assert.IsTrue( first.Save() );

			var second = new PipelinePartManifest( file );
			CollectionAssert.AreEqual( new[] { a, b, c }, second.Take( 0 ).OrderBy( e => e.Rank ).Select( e => e.Line ).ToArray() );
			second.Use( c );
			second.Use( a );
			Assert.IsTrue( second.Save() );

			var third = new PipelinePartManifest( file );
			CollectionAssert.AreEqual( new[] { c, a, b }, third.Take( 0 ).OrderBy( e => e.Rank ).Select( e => e.Line ).ToArray(), "this run's first links first, then the rest" );
		}
		finally
		{
			File.Delete( file );
		}
	}

	/// <summary>
	/// Compute pipelines go in the part manifest too: the next run makes one on a builder as its module is made, and
	/// creating it then takes that pipeline instead of making another.
	/// </summary>
	[TestMethod]
	public void PartManifestMakesComputePipelinesAhead()
	{
		RequireLibraries();
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-compute-manifest-{Environment.ProcessId}-{Guid.NewGuid():n}" );
		var errors = new List<string>();
		Device Open() => Device.Create( new DeviceOptions
		{
			Presentation = false,
			Validation = true,
			PipelineCacheFolder = folder,
			PipelinePartManifest = true,
			Message = m => { if ( m.Severity == MessageSeverity.Error ) lock ( errors ) errors.Add( $"{m.Id}: {m.Text}" ); },
		} );

		try
		{
			using ( var device = Open() )
			{
				device.Destroy( device.CreateComputePipeline( new ComputePipelineInfo { Shader = device.CreateShader( Load( "pattern.cs.spv" ), "pattern" ), Entry = "MainCs" } ) );
				Assert.AreEqual( 1, device.PartManifest.Recorded );
			}

			using ( var device = Open() )
			{
				var shader = device.CreateShader( Load( "pattern.cs.spv" ), "pattern" );
				Assert.IsTrue( device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
				Assert.AreEqual( 1, device.ComputePipelineCreation.Made, "made ahead as its module was made" );
				var pipeline = device.CreateComputePipeline( new ComputePipelineInfo { Shader = shader, Entry = "MainCs" } );
				Assert.AreEqual( 1, device.ComputePipelineCreation.Made, "creating it took the one made ahead" );
				device.Destroy( pipeline );
			}
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, recursive: true );
		}

		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors.Take( 5 ) ) );
	}

	/// <summary>
	/// A compute pipeline queued ahead (<see cref="Device.QueueComputePipeline"/>) is made on a builder, even on a first run
	/// with an empty manifest; creating it then takes that pipeline, and queueing it again makes nothing.
	/// </summary>
	[TestMethod]
	public void QueuedComputePipelineIsMadeOnABuilderAndTaken()
	{
		RequireLibraries();
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-compute-queued-{Environment.ProcessId}-{Guid.NewGuid():n}" );
		var errors = new List<string>();
		try
		{
			using var device = Device.Create( new DeviceOptions
			{
				Presentation = false,
				Validation = true,
				PipelineCacheFolder = folder,
				PipelinePartManifest = true,
				Message = m => { if ( m.Severity == MessageSeverity.Error ) lock ( errors ) errors.Add( $"{m.Id}: {m.Text}" ); },
			} );

			var info = new ComputePipelineInfo { Shader = device.CreateShader( Load( "pattern.cs.spv" ), "pattern" ), Entry = "MainCs" };
			device.QueueComputePipeline( info );
			Assert.IsTrue( device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
			Assert.AreEqual( 0, device.ComputePipelinesQueued );
			Assert.AreEqual( 1, device.ComputePipelineCreation.Made, "made on a builder" );

			var pipeline = device.CreateComputePipeline( info );
			Assert.AreEqual( 1, device.ComputePipelineCreation.Made, "creating it took the one made ahead" );

			device.QueueComputePipeline( info );
			Assert.AreEqual( 0, device.ComputePipelinesQueued, "one made isn't queued again" );
			Assert.IsTrue( device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
			Assert.AreEqual( 1, device.ComputePipelineCreation.Made );
			device.Destroy( pipeline );
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, recursive: true );
		}

		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors.Take( 5 ) ) );
	}

	[TestMethod]
	public void LoadComputeStartsFirstThenYieldsToRequestedFallback()
	{
		RequireLibraries();
		var fallback = Triangle( Shader( "triangle.vs.spv" ), Shader( "triangle.ps.spv" ) );
		fallback.Name = "fallback";
		var compute = new ComputePipelineInfo { Shader = Shader( "pattern.cs.spv" ), Entry = "MainCs", Name = "dispatch" };
		var taken = new List<string>();
		Device.HoldBuilders = true;
		Device.BuilderTook = ( _, name ) => taken.Add( name );
		try
		{
			Device.QueueFallbackParts( fallback );
			Assert.AreEqual( 1, Device.FallbackPartsPending );
			Assert.IsTrue( Device.QueueComputePipeline( compute ) );
			compute.Constants = [new SpecializationConstant( 4242, 7 )];
			compute.Name = "second";
			Assert.IsTrue( Device.QueueComputePipeline( compute ) );
			StringAssert.Contains( Device.DescribePipelineWork(), "compute=2" );
			Device.HoldBuilders = false;
			Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
			CollectionAssert.AreEqual( new[] { "dispatch", "fallback", "second" }, taken );
			Assert.AreEqual( 0, Device.ComputePipelinesQueued );
			Assert.AreEqual( 0, Device.FallbackPartsPending );
		}
		finally
		{
			Device.HoldBuilders = false;
			Device.BuilderTook = null;
		}
	}

	[TestMethod]
	public void RequestedFallbackTracksPredictionAlreadyBuilding()
	{
		RequireLibraries();
		if ( Environment.GetEnvironmentVariable( "BOREALIS_BUILDERS" ) == "1" )
			Assert.Inconclusive( "Concurrent fallback requests need two builders." );
		var info = Triangle( Shader( "triangle.vs.spv" ), Shader( "triangle.ps.spv" ) );
		using var started = new System.Threading.ManualResetEventSlim();
		using var release = new System.Threading.ManualResetEventSlim();
		var timeout = TimeSpan.FromSeconds( 30 );
		Device.BeforePartBuild = kind =>
		{
			if ( kind != PipelineParts.FragmentShader ) return;
			started.Set();
			if ( !release.Wait( TimeSpan.FromSeconds( 90 ) ) ) throw new TimeoutException();
		};
		try
		{
			Device.QueueFallbackParts( info, predicted: true );
			Assert.IsTrue( started.Wait( timeout ) );
			Assert.AreEqual( 0, Device.FallbackPartsPending );
			Device.QueueFallbackParts( info );
			Device.QueueFallbackParts( info );
			Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => Device.FallbackQueueIdle, timeout ) );
			Assert.AreEqual( 1, Device.FallbackPartsPending );
		}
		finally
		{
			release.Set();
			Device.BeforePartBuild = null;
			Assert.IsTrue( Device.WaitForPendingPipelines( timeout ) );
		}

		Assert.IsTrue( Device.LinksAtOnce( info ) );
		Assert.AreEqual( 0, Device.FallbackPartsPending );
	}

	[TestMethod]
	public void PredictedFallbackOnlyHoldsLoadOnceRequested()
	{
		RequireLibraries();
		var info = Triangle( Shader( "triangle.vs.spv" ), Shader( "triangle.ps.spv" ) );
		Device.HoldBuilders = true;
		try
		{
			Device.QueueFallbackParts( info, predicted: true );
			Assert.AreEqual( 0, Device.FallbackPartsPending );
			StringAssert.Contains( Device.DescribePipelineWork(), "queued ahead=1" );
			Device.QueueFallbackParts( info );
			Assert.AreEqual( 1, Device.FallbackPartsPending );
		}
		finally
		{
			Device.HoldBuilders = false;
		}

		Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
		Assert.IsTrue( Device.LinksAtOnce( info ) );
		Assert.AreEqual( 0, Device.FallbackPartsPending );
	}

	/// <summary>
	/// Without pipeline libraries or a part manifest (pipelines made whole, as on NVIDIA) a compute pipeline queued ahead is
	/// still made on a builder, and creating it then takes that pipeline.
	/// </summary>
	[TestMethod]
	public void QueuedComputePipelineIsMadeAheadWithoutLibraries()
	{
		var errors = new List<string>();
		using var device = Device.Create( new DeviceOptions
		{
			Presentation = false,
			Validation = true,
			PipelineLibraries = false,
			PipelinePartManifest = false,
			Message = m => { if ( m.Severity == MessageSeverity.Error ) lock ( errors ) errors.Add( $"{m.Id}: {m.Text}" ); },
		} );

		var info = new ComputePipelineInfo { Shader = device.CreateShader( Load( "pattern.cs.spv" ), "pattern" ), Entry = "MainCs" };
		Assert.IsTrue( device.QueueComputePipeline( info ), "queued" );
		Assert.IsTrue( device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
		Assert.AreEqual( 0, device.ComputePipelinesQueued );
		Assert.AreEqual( 1, device.ComputePipelineCreation.Made, "made on a builder" );

		var pipeline = device.CreateComputePipeline( info );
		Assert.AreEqual( 1, device.ComputePipelineCreation.Made, "creating it took the one made ahead" );
		device.Destroy( pipeline );
		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors.Take( 5 ) ) );
	}

	/// <summary>
	/// Two callers creating the same compute pipeline while a builder is still making it ahead both wait for it; only the
	/// one that takes it from the builder gets that pipeline, the other makes its own, and destroying both destroys two
	/// pipelines. Before, both returned the builder's, which was then destroyed twice.
	/// </summary>
	[TestMethod]
	public void TwoWaitersOnAPipelineMadeAheadGetOneEach()
	{
		const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
		var info = new ComputePipelineInfo { Shader = Shader( "pattern.cs.spv" ), Entry = "MainCs" };
		var line = (string)typeof( Device ).GetMethod( "ComputeLine", Private ).Invoke( Device, [info] );
		if ( line is null ) Assert.Inconclusive( "Compute pipelines aren't made ahead here (shader statistics are kept)" );

		// A builder's entry for the line that isn't ready yet, as while it makes the pipeline
		var made = (ulong)typeof( Device ).GetMethod( "MakeCompute", Private ).Invoke( Device, [info, Device.PipelineLayout( info.Sets, graphics: false )] );
		var ahead = Activator.CreateInstance( typeof( Device ).GetNestedType( "ComputeAhead", System.Reflection.BindingFlags.NonPublic ), nonPublic: true );
		var entries = (System.Collections.IDictionary)typeof( Device ).GetField( "computeAhead", Private ).GetValue( Device );
		lock ( entries ) entries.Add( line, ahead );

		var created = new PipelineHandle[2];
		using var bothWaiting = new System.Threading.CountdownEvent( 2 );
		var waits = 0;
		Device.WaitingForComputeAheadForTests = waiting =>
		{
			if ( waiting == line && System.Threading.Interlocked.Increment( ref waits ) <= 2 ) bothWaiting.Signal();
		};
		// A caller that fails keeps its exception for the test thread to report, rather than taking down the test host
		var failures = new Exception[2];
		var callers = Enumerable.Range( 0, 2 ).Select( i => new System.Threading.Thread( () =>
		{
			try
			{
				created[i] = Device.CreateComputePipeline( info );
			}
			catch ( Exception e )
			{
				failures[i] = e;
			}
		} )
		{ IsBackground = true } ).ToArray();
		var started = new bool[2];
		var returned = new bool[2];
		var bothWaited = false;
		ulong first = 0, second = 0;
		try
		{
			for ( int i = 0; i < callers.Length; i++ )
			{
				callers[i].Start();
				started[i] = true;
			}

			bothWaited = System.Threading.SpinWait.SpinUntil( () => bothWaiting.IsSet || failures.Any( f => f is not null ), TimeSpan.FromSeconds( 30 ) ) && bothWaiting.IsSet;
		}
		finally
		{
			// Whatever happened, the builder finishes: no caller is left waiting for it, and each started one is joined
			lock ( entries )
			{
				ahead.GetType().GetField( "Pipeline" ).SetValue( ahead, made );
				ahead.GetType().GetField( "Ready" ).SetValue( ahead, true );
				System.Threading.Monitor.PulseAll( entries );
			}

			for ( int i = 0; i < callers.Length; i++ ) returned[i] = !started[i] || callers[i].Join( TimeSpan.FromSeconds( 60 ) );
			Device.WaitingForComputeAheadForTests = null;

			// Both handles are destroyed; one sharing the other's pipeline gives it up first, so it's destroyed once. A caller
			// still running keeps its handle
			first = returned[0] && created[0].IsValid ? Device.Get( created[0] ).Pipeline : 0;
			second = returned[1] && created[1].IsValid ? Device.Get( created[1] ).Pipeline : 0;
			if ( first != 0 && first == second ) Device.Get( created[1] ).Pipeline = 0;
			for ( int i = 0; i < created.Length; i++ )
			{
				if ( returned[i] && created[i].IsValid ) Device.Destroy( created[i] );
			}
		}

		for ( int i = 0; i < failures.Length; i++ )
		{
			if ( failures[i] is { } failure ) Assert.Fail( $"caller {i} failed: {failure}" );
		}

		Assert.IsTrue( returned.All( r => r ), "each caller returns" );
		Assert.IsTrue( bothWaited, "both callers wait for the pipeline being made ahead" );
		Assert.AreNotEqual( 0ul, first );
		Assert.AreNotEqual( 0ul, second );
		Assert.AreNotEqual( first, second, "the callers don't share one pipeline" );
		Assert.IsTrue( first == made || second == made, "one of them took the pipeline made ahead" );
		lock ( entries ) Assert.IsFalse( entries.Contains( line ), "the entry is taken" );
	}

	/// <summary>
	/// Without pipeline libraries a graphics pipeline warmed ahead (<see cref="Device.WarmGraphicsPipeline"/>) is made whole
	/// on a builder, with no validation errors, and creating it afterwards works.
	/// </summary>
	[TestMethod]
	public void WarmedGraphicsPipelineIsMadeAheadWithoutLibraries()
	{
		var errors = new List<string>();
		using var device = Device.Create( new DeviceOptions
		{
			Presentation = false,
			Validation = true,
			PipelineLibraries = false,
			PipelinePartManifest = false,
			Message = m => { if ( m.Severity == MessageSeverity.Error ) lock ( errors ) errors.Add( $"{m.Id}: {m.Text}" ); },
		} );

		var info = Triangle( device.CreateShader( Load( "triangle.vs.spv" ), "vs" ), device.CreateShader( Load( "triangle.ps.spv" ), "ps" ) );
		var before = device.PipelineCreation.Made;
		device.WarmGraphicsPipeline( info );
		Assert.IsTrue( device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
		Assert.AreEqual( before, device.PipelineCreation.Made, "a warmed pipeline isn't one of the device's" );

		var pipeline = device.CreateGraphicsPipeline( info );
		Assert.IsTrue( pipeline.IsValid );
		device.Destroy( pipeline );
		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors.Take( 5 ) ) );
	}

	/// <summary>
	/// The SPIR-V kept beside the manifest is made into modules on a loader thread, which queues their parts after making
	/// each: a module of the same SPIR-V made meanwhile finds it made and queues nothing, so waiting for pending pipelines
	/// waits for the loader too.
	/// </summary>
	[TestMethod]
	public void WaitingForPendingPipelinesWaitsForTheKeptSpirvsParts()
	{
		RequireLibraries();
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-kept-spirv-wait-{Environment.ProcessId}-{Guid.NewGuid():n}" );
		var errors = new List<string>();
		using var loaderMade = new System.Threading.ManualResetEventSlim();
		Device Open( bool holdLoader ) => Device.Create( new DeviceOptions
		{
			Presentation = false,
			Validation = true,
			PipelineCacheFolder = folder,
			PipelinePartManifest = true,
			Message = m => { if ( m.Severity == MessageSeverity.Error ) lock ( errors ) errors.Add( $"{m.Id}: {m.Text}" ); },
			// The loader made the module and hasn't queued its parts yet
			QueueingRecordedParts = holdLoader ? _ => { loaderMade.Set(); System.Threading.Thread.Sleep( 500 ); } : null,
		} );

		try
		{
			using ( var device = Open( false ) )
			{
				device.Destroy( device.CreateComputePipeline( new ComputePipelineInfo { Shader = device.CreateShader( Load( "pattern.cs.spv" ), "pattern" ), Entry = "MainCs" } ) );
			}

			using ( var device = Open( true ) )
			{
				Assert.IsTrue( loaderMade.Wait( TimeSpan.FromSeconds( 30 ) ), "the loader made a module of the kept SPIR-V" );
				var shader = device.CreateShader( Load( "pattern.cs.spv" ), "pattern" );
				Assert.IsTrue( device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
				Assert.AreEqual( 1, device.ComputePipelineCreation.Made, "the part the loader queued was made" );
				device.Destroy( device.CreateComputePipeline( new ComputePipelineInfo { Shader = shader, Entry = "MainCs" } ) );
				Assert.AreEqual( 1, device.ComputePipelineCreation.Made, "creating it took the one made ahead" );
			}
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, recursive: true );
		}

		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors.Take( 5 ) ) );
	}

	static byte[] Render( Device device, SampleScene scene, TextureHandle target )
	{
		var list = device.BeginCommandList( QueueType.Graphics, "Scene" );
		scene.Render( list, target, ImageLayout.Undefined, ImageLayout.ShaderRead, 0.5f );
		device.Wait( device.Submit( list ) );
		return ReadBack( device, target );
	}

	static byte[] ReadBack( Device device, TextureHandle target )
	{
		var buffer = device.CreateBuffer( new BufferInfo { Size = Width * Height * 4, Memory = MemoryLocation.Readback, Name = "Readback" } );
		var list = device.BeginCommandList( QueueType.Graphics, "Read back" );
		list.Barrier( TextureBarrier.Transition( target, ImageLayout.ShaderRead, ImageLayout.CopySource, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
		list.CopyTextureToBuffer( target, 0, 0, buffer );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		device.Wait( device.Submit( list ) );
		var pixels = device.Map( buffer ).ToArray();
		device.Destroy( buffer );
		return pixels;
	}
}
