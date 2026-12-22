using Sandbox.Rendering.Bridge;
using System;
using System.Threading;

namespace BorealisTests;

/// <summary>
/// The main thread and the render thread each render frames of their own at once in the editor (its tool views on the main
/// thread, the scene view's frame on the render thread): a view the main thread asks for while the render thread draws is
/// a top-level view, not the render thread's frame's child. Taken for a child, Hammer's 3D view skipped joining the render
/// thread and drew none of its worlds new to the bridge, only the grid on black.
/// </summary>
[TestClass, DoNotParallelize]
public class DrawerFramesTests
{
	static void OnThread( Action marked, Action body )
	{
		Exception failure = null;
		var thread = new Thread( () =>
		{
			try { marked?.Invoke(); body(); }
			catch ( Exception e ) { failure = e; }
		} )
		{ IsBackground = true };
		thread.Start();
		Assert.IsTrue( thread.Join( TimeSpan.FromSeconds( 30 ) ), "thread didn't finish" );
		if ( failure is not null ) throw new AssertFailedException( failure.Message, failure );
	}

	static readonly Action MainThread = ThreadSafe.MarkMainThread;
	static readonly Action RenderThread = ThreadSafe.MarkRenderThread;

	[TestMethod]
	public void TheMainThreadsViewIsntAChildOfTheRenderThreadsFrame()
	{
		var frames = new DrawerFrames<string>();
		DrawerFrames<string>.Scope renderFrame = default;
		OnThread( RenderThread, () => renderFrame = frames.Enter( "scene view" ) );
		// The scope captures its slot. Keep it alive explicitly instead of a worker closing it after a timed wait.
		try
		{
			OnThread( MainThread, () =>
			{
				Assert.IsNull( frames.Current, "the main thread isn't in the render thread's frame" );
				using ( frames.Enter( "hammer" ) )
				{
					Assert.AreEqual( "hammer", frames.Current );
				}

				Assert.IsNull( frames.Current );
			} );

			OnThread( RenderThread, () => Assert.AreEqual( "scene view", frames.Current ) );
		}
		finally { renderFrame.Dispose(); }
		OnThread( RenderThread, () => Assert.IsNull( frames.Current ) );
	}

	[TestMethod]
	public void AViewAskedForWhileAFrameDrawsOnTheSameThreadIsItsChild()
	{
		var frames = new DrawerFrames<string>();
		OnThread( MainThread, () =>
		{
			using ( frames.Enter( "parent" ) )
			{
				Assert.AreEqual( "parent", frames.Current );
				using ( frames.Enter( "child" ) ) Assert.AreEqual( "child", frames.Current );
				Assert.AreEqual( "parent", frames.Current );
			}

			Assert.IsNull( frames.Current );
		} );
	}

	[TestMethod]
	public void AWorkerWorksInTheRenderThreadsFrameWhileItDrawsElseTheMainThreads()
	{
		var frames = new DrawerFrames<string>();
		DrawerFrames<string>.Scope mainFrame = default;
		OnThread( MainThread, () => mainFrame = frames.Enter( "tool view" ) );
		try
		{
			OnThread( null, () => Assert.AreEqual( "tool view", frames.Current ) );

			OnThread( RenderThread, () =>
			{
				using ( frames.Enter( "scene view" ) )
				{
					OnThread( null, () => Assert.AreEqual( "scene view", frames.Current ) );
				}
			} );

			OnThread( null, () => Assert.AreEqual( "tool view", frames.Current ) );
		}
		finally { mainFrame.Dispose(); }
		OnThread( null, () => Assert.IsNull( frames.Current ) );
	}
}
