using Sandbox.Tasks;
using System.Threading;

namespace EngineTests;

/// <summary>
/// <see cref="BorealisVulkanRenderBackend.RevealWhenDrawn(Scene, Func{bool})"/>: the loading screen a game scene's load leaves up
/// on Borealis.Vulkan until the game's first frames after it have drawn behind it.
/// </summary>
[TestClass]
[DoNotParallelize]
public class RevealWhenDrawnTests
{
	bool screenBefore;
	Scene scene;

	[TestInitialize]
	public void TestInitialize()
	{
		SyncContext.Init();
		SyncContext.Reset();
		screenBefore = LoadingScreen.IsVisible;
		scene = new Scene();
		LoadingScreen.IsVisible = true;
	}

	[TestCleanup]
	public void TestCleanup()
	{
		LoadingScreen.IsVisible = screenBefore;
		scene.Destroy();
	}

	[TestMethod]
	public void ClosingRejectsQueuedShadersAndWaitsForRunningOnes()
	{
		var cleanups = 0;
		var screen = LoadingScreen.Changes;
		Assert.IsNull( LoadingScreen.ShaderStatus );
		using var first = LoadingScreen.BeginShaderUpdate( screen );
		using var package = LoadingScreen.BeginShaderUpdate( screen );
		Assert.AreEqual( "Updating outdated shaders", LoadingScreen.ShaderStatus );

		LoadingScreen.SceneLoaded( behindLoadingScreen =>
		{
			Assert.IsTrue( behindLoadingScreen );
			cleanups++;
		} );
		LoadingScreen.IsVisible = false;
		Assert.IsTrue( LoadingScreen.IsVisible );
		Assert.IsNull( LoadingScreen.BeginShaderUpdate( screen ) );
		first.Dispose();
		Assert.IsTrue( LoadingScreen.IsVisible );
		Assert.AreEqual( 0, cleanups );
		Assert.AreEqual( "Updating outdated shaders", LoadingScreen.ShaderStatus );

		Task.Run( package.Dispose ).GetAwaiter().GetResult();
		MainThread.RunQueues();
		Assert.IsFalse( LoadingScreen.IsVisible );
		Assert.IsNull( LoadingScreen.ShaderStatus );
		Assert.IsNull( LoadingScreen.BeginShaderUpdate( LoadingScreen.Changes ) );
		Assert.AreEqual( 1, cleanups );
		LoadingScreen.IsVisible = true;
		LoadingScreen.IsVisible = false;
		Assert.AreEqual( 1, cleanups, "Toggling the screen must not trigger another collection." );
	}

	[TestMethod]
	public void OneLoadingScreenCompactsOnlyOnceForTheLastCompletedScene()
	{
		var compactions = 0;
		LoadingScreen.SceneLoaded( _ => Assert.Fail( "A newer scene finished under the same screen." ) );
		LoadingScreen.SceneLoaded( behindLoadingScreen =>
		{
			if ( behindLoadingScreen ) compactions++;
		} );
		Assert.AreEqual( 0, compactions );

		LoadingScreen.IsVisible = false;
		Assert.AreEqual( 1, compactions );
	}

	[TestMethod]
	public void ScreenlessSceneRequestsNonblockingCleanupImmediately()
	{
		LoadingScreen.IsVisible = false;
		bool? compact = null;
		LoadingScreen.SceneLoaded( behindLoadingScreen => compact = behindLoadingScreen );
		Assert.AreEqual( false, compact );
	}

	[TestMethod]
	public void FinishingAShaderCannotCloseTheNextLoad()
	{
		var screen = LoadingScreen.Changes;
		using var job = LoadingScreen.BeginShaderUpdate( screen );
		LoadingScreen.SceneLoaded( _ => Assert.Fail( "A superseded load must not collect during its replacement." ) );
		LoadingScreen.IsVisible = false;
		Task.Run( job.Dispose ).GetAwaiter().GetResult();
		LoadingScreen.IsVisible = true;
		MainThread.RunQueues();
		Assert.IsTrue( LoadingScreen.IsVisible );
		Assert.IsNull( LoadingScreen.ShaderStatus );
		Assert.IsNull( LoadingScreen.BeginShaderUpdate( screen ) );
		Assert.IsTrue( LoadingScreen.CanCompileShaders( LoadingScreen.Changes ) );
	}

	void NextFrame( bool draw = true )
	{
		if ( draw ) BorealisVulkanRenderBackend.MarkRevealRendered( scene );
		Application.FrameCount++;
		FrameStartWaiters.Complete();
		for ( int i = 0; i < 3; i++ ) SyncContext.MainThread.ProcessQueue();
	}

	/// <summary>
	/// The screen stays while the frames after the load still make models, shaders or pipelines, then goes at the start of
	/// the second frame with nothing made: one drawn with all of it, so the first frame shown makes nothing. Before, it went
	/// with the load, before the player had spawned: the first frames shown drew the player's view, viewmodel and HUD for
	/// the first time and made what they asked for on the render thread (150-230 ms a frame warm, 2-4.8 s with an empty
	/// pipeline cache on Flatgrass and Construct).
	/// </summary>
	[TestMethod]
	public void StaysUntilTheFramesAfterTheLoadDrawWithNothingToMake()
	{
		var making = true;
		var cleanups = 0;
		LoadingScreen.SceneLoaded( behindLoadingScreen =>
		{
			Assert.IsTrue( behindLoadingScreen );
			cleanups++;
		} );
		var reveal = BorealisVulkanRenderBackend.RevealWhenDrawn( scene, () => making );
		for ( int i = 0; i < 6; i++ ) NextFrame();
		Assert.IsTrue( LoadingScreen.IsVisible, "up while its frames make what they draw" );

		making = false;
		NextFrame();
		Assert.IsTrue( LoadingScreen.IsVisible, "up for a frame drawn with everything made" );
		Assert.AreEqual( 0, cleanups );

		NextFrame();
		Assert.IsFalse( LoadingScreen.IsVisible, "gone at the next frame's start" );
		Assert.IsTrue( reveal.IsCompletedSuccessfully );
		Assert.AreEqual( 1, cleanups );
	}

	/// <summary>
	/// The frames still make something (<see cref="BorealisVulkanRenderBackend.StillMaking"/>) while models load, stages
	/// compile or textures stream, or while a frame waited for a pipeline since the last ask (the device's frames with waits
	/// moved); a pipeline pending that no frame drew with doesn't hold them: an envmap capture's, which no frame shown draws
	/// with, would hold a cold load's screen for its whole limit.
	/// </summary>
	[TestMethod]
	public void FramesStillMakeWhileTheyWaitForPipelines()
	{
		long seen = -1;
		Assert.IsTrue( BorealisVulkanRenderBackend.StillMaking( false, false, false, 5, ref seen ), "not known the first time" );
		Assert.IsFalse( BorealisVulkanRenderBackend.StillMaking( false, false, false, 5, ref seen ), "no frame waited for a pipeline since" );
		Assert.IsTrue( BorealisVulkanRenderBackend.StillMaking( false, false, false, 6, ref seen ), "a frame waited for a pipeline since" );
		Assert.IsFalse( BorealisVulkanRenderBackend.StillMaking( false, false, false, 6, ref seen ) );
		Assert.IsTrue( BorealisVulkanRenderBackend.StillMaking( true, false, false, 6, ref seen ), "models loading" );
		Assert.IsTrue( BorealisVulkanRenderBackend.StillMaking( false, true, false, 6, ref seen ), "stages compiling" );
		Assert.IsTrue( BorealisVulkanRenderBackend.StillMaking( false, false, true, 6, ref seen ), "textures streaming" );
	}

	/// <summary>
	/// It stays while the scene's envmap probes wait for their first capture, then goes as it would have: captured after the
	/// screen went, Construct's probes drew faces from places nothing had drawn from yet, and what draws them grew to it in the
	/// first seconds of play (25-40 MiB allocated in the 5 s after the screen went, 2 MiB with them captured behind it).
	/// </summary>
	[TestMethod]
	public void StaysWhileEnvmapsWaitForTheirFirstCapture()
	{
		// Off by default: a load isn't held for the probes
		var limit = BorealisVulkanRenderBackend.RevealCaptureSeconds;
		BorealisVulkanRenderBackend.RevealCaptureSeconds = 6;
		try
		{
			var capturing = true;
			var reveal = BorealisVulkanRenderBackend.RevealWhenDrawn( scene, () => false, () => capturing );
			for ( int i = 0; i < 6; i++ ) NextFrame();
			Assert.IsTrue( LoadingScreen.IsVisible, "up while probes wait for a capture" );

			capturing = false;
			NextFrame();
			Assert.IsTrue( LoadingScreen.IsVisible, "up for a frame drawn with every probe captured" );

			NextFrame();
			Assert.IsFalse( LoadingScreen.IsVisible, "gone at the next frame's start" );
			Assert.IsTrue( reveal.IsCompletedSuccessfully );
		}
		finally
		{
			BorealisVulkanRenderBackend.RevealCaptureSeconds = limit;
		}
	}

	/// <summary>Probes that never finish don't hold it past <see cref="BorealisVulkanRenderBackend.RevealCaptureSeconds"/>.</summary>
	[TestMethod]
	public void EnvmapsHoldItNoLongerThanTheirLimit()
	{
		var limit = BorealisVulkanRenderBackend.RevealCaptureSeconds;
		BorealisVulkanRenderBackend.RevealCaptureSeconds = 0;
		try
		{
			var reveal = BorealisVulkanRenderBackend.RevealWhenDrawn( scene, () => false, () => true );
			var frames = 0;
			while ( LoadingScreen.IsVisible && frames < 20 ) { NextFrame(); frames++; }
			Assert.IsFalse( LoadingScreen.IsVisible );
			Assert.IsTrue( reveal.IsCompletedSuccessfully );
			Assert.AreEqual( System.Math.Max( BorealisVulkanRenderBackend.RevealFrames, 2 ), frames, "the frames it waited, the probes not counted" );
		}
		finally
		{
			BorealisVulkanRenderBackend.RevealCaptureSeconds = limit;
		}
	}

	/// <summary>With nothing to make it stays for <see cref="BorealisVulkanRenderBackend.RevealFrames"/> frames, at least two.</summary>
	[TestMethod]
	public void StaysForTheGamesFirstFramesWithNothingToMake()
	{
		var reveal = BorealisVulkanRenderBackend.RevealWhenDrawn( scene, () => false );
		var frames = 0;
		while ( LoadingScreen.IsVisible && frames < 20 ) { NextFrame(); frames++; }
		Assert.IsFalse( LoadingScreen.IsVisible );
		Assert.IsTrue( reveal.IsCompletedSuccessfully );
		Assert.AreEqual( System.Math.Max( BorealisVulkanRenderBackend.RevealFrames, 2 ), frames, "the frames it waited" );
	}

	[TestMethod]
	public void AFrameWithoutTheGameDrawDoesNotCount()
	{
		var reveal = BorealisVulkanRenderBackend.RevealWhenDrawn( scene, () => false );
		for ( int i = 0; i < 5; i++ ) NextFrame( draw: false );
		Assert.IsTrue( LoadingScreen.IsVisible );
		Assert.IsFalse( reveal.IsCompleted );

		for ( int i = 0; i < System.Math.Max( BorealisVulkanRenderBackend.RevealFrames, 2 ); i++ ) NextFrame();
		Assert.IsTrue( reveal.IsCompletedSuccessfully );
		Assert.IsFalse( LoadingScreen.IsVisible );
	}

	/// <summary>
	/// Behind the screen the loaded scene's frames draw as the frames after it will (<c>Game.ExtractRender</c>, on the render
	/// thread), not as a load does: the render thread's first frame of the game, 60-110 ms on Construct, was the first shown.
	/// Any other scene behind a loading screen still draws as a load.
	/// </summary>
	[TestMethod]
	public void TheLoadedScenesFramesDrawAsShownWhileItWaits()
	{
		Assert.IsTrue( Game.DrawsLoading( scene ), "a load before the wait" );
		var reveal = BorealisVulkanRenderBackend.RevealWhenDrawn( scene, () => true );
		NextFrame();
		Assert.IsTrue( LoadingScreen.IsVisible );
		Assert.IsFalse( Game.DrawsLoading( scene ), "drawn as shown behind the screen" );

		var other = new Scene();
		try
		{
			Assert.IsTrue( Game.DrawsLoading( other ), "another scene behind the screen is a load" );
		}
		finally
		{
			other.Destroy();
		}

		LoadingScreen.IsVisible = false;
		LoadingScreen.IsVisible = true;
		NextFrame();
		Assert.IsTrue( reveal.IsCompletedSuccessfully );
		Assert.IsNull( BorealisVulkanRenderBackend.Revealing, "nothing waits once something else has the screen" );
		Assert.IsTrue( Game.DrawsLoading( scene ), "a load again" );
	}

	/// <summary>Something else showing or hiding the screen meanwhile (a network join) has it: the wait leaves it alone.</summary>
	[TestMethod]
	public void LeavesTheScreenToWhatElseShowsOrHidesIt()
	{
		var reveal = BorealisVulkanRenderBackend.RevealWhenDrawn( scene, () => false );
		LoadingScreen.IsVisible = false;
		LoadingScreen.IsVisible = true;
		for ( int i = 0; i < 6; i++ ) NextFrame();
		Assert.IsTrue( reveal.IsCompletedSuccessfully );
		Assert.IsTrue( LoadingScreen.IsVisible, "shown again by something else, so not hidden by the wait" );
	}
}
