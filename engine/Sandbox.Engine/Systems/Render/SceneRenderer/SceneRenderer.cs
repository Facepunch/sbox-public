using NativeEngine;

namespace Sandbox.Rendering;

/// <summary>
/// How a scene camera's view is rendered: Borealis (Sandbox.Rendering's bridge, registered at startup), or nothing in a
/// process without a Borealis.Vulkan device. Every path that renders a scene ends in one of <see cref="SceneCamera"/>'s entry
/// points, which forward here, so the process's renderer takes them all. See docs/reference/borealis-render-paths.md.
/// </summary>
internal interface ISceneRenderer
{
	/// <summary>
	/// Render the camera into a swap chain, or into the headset's eyes when it targets one while VR is active.
	/// </summary>
	void Render( SceneCamera camera, SwapChainHandle_t swapChain, Vector2? size, in ViewSetup setup );

	/// <summary>
	/// Render the camera into a texture, as a child of the view being rendered when there is one.
	/// </summary>
	void RenderToTexture( SceneCamera camera, Texture target, Vector2? size, in ViewSetup setup );

	/// <summary>
	/// Render the camera into colour and optional depth textures, as a child of the frame being drawn when there is one,
	/// and copy its resolved projection and viewport for whatever samples it.
	/// </summary>
	bool RenderToTexture( SceneCamera camera, Texture target, Texture depthTarget, in ViewSetup setup, out ViewData viewData );

	/// <summary>Resolved facts of a scene view while its render callbacks execute.</summary>
	bool TryGetCurrentView( out ActiveSceneView view )
	{
		view = default;
		return false;
	}

	/// <summary>
	/// Render the camera into a bitmap, blocking until it's read back.
	/// </summary>
	void RenderToBitmap( SceneCamera camera, Bitmap bitmap, in ViewSetup setup );

	/// <summary>
	/// Render the camera into the internal bitmap target without reading pixels back, to warm up temporal effects for
	/// <paramref name="bitmap"/> (so capture state history matches the subsequent bitmap capture).
	/// </summary>
	void WarmupBitmapRender( SceneCamera camera, Bitmap bitmap, Vector2 size, in ViewSetup setup ) { }

	/// <summary>
	/// Render the camera at <paramref name="renderSize"/> (or <paramref name="bitmap"/>'s size), downsample on the GPU if
	/// needed, and queue an async GPU readback into <paramref name="bitmap"/>. Recording completes synchronously; the returned
	/// task completes once the GPU pixels are written to <paramref name="bitmap"/>.
	/// </summary>
	Task<bool> StartRenderToBitmapAsync( SceneCamera camera, Bitmap bitmap, in ViewSetup setup, Vector2? renderSize = null, bool skipReadbackIfIncomplete = false, System.Threading.CancellationToken cancellation = default )
	{
		RenderToBitmap( camera, bitmap, setup );
		return Task.FromResult( true );
	}

	/// <summary>
	/// Whether background shader compilation or deferred Vulkan pipeline builds are currently in flight.
	/// </summary>
	bool HasPendingShaderWork => false;

	/// <summary>
	/// Wait off the calling thread until at least one background shader or pipeline compile finishes, or all pending work drains.
	/// </summary>
	Task WaitForPendingShadersAsync( System.Threading.CancellationToken cancellation = default ) => Task.CompletedTask;

	/// <summary>
	/// Render the camera's six directions into a cube texture and optionally apply the GGX filter on the GPU.
	/// </summary>
	void RenderToCube( SceneCamera camera, Texture cube, in ViewSetup setup, CubemapRendering.GGXFilterType? filter = null );

	/// <summary>
	/// Free what's held for a camera that's been disposed, now rather than whenever the GC notices.
	/// </summary>
	void Forget( SceneCamera camera );

	/// <summary>
	/// Free what's held for a world that's been deleted.
	/// </summary>
	void Forget( SceneWorld world );

	/// <summary>
	/// Free every GPU resource held: at engine shutdown, before native goes.
	/// </summary>
	void Shutdown();

	/// <summary>
	/// Make what it renders with now, on the main thread at startup, so the first frames render as the rest do.
	/// </summary>
	void WarmUp();

	/// <summary>
	/// The frame's output starts (<see cref="SceneRenderer.BeginFrame"/>), whether or not anything renders a scene in it.
	/// </summary>
	void BeginFrame()
	{
	}

	/// <summary>
	/// Whether envmap probes wait to capture this frame (<see cref="Scene.RenderEnvmaps"/>): the renderer is still making a
	/// just-loaded scene's models, so a capture would be slow and miss them.
	/// </summary>
	bool HoldsCaptures => false;

	/// <summary>
	/// Capture the envmap probes <paramref name="scene"/> needs this frame (<see cref="Scene.RenderEnvmaps"/>): the
	/// first dirty one, every frame, seen or not.
	/// </summary>
	void RenderEnvmaps( Scene scene )
	{
		// One a frame: several in one frame balloon transform buffers and descriptor sets in complex scenes
		foreach ( var envmap in scene.EnvmapProbes() )
		{
			if ( !envmap.Dirty ) continue;

			envmap.RenderCubemap();
			break;
		}
	}

	/// <summary>
	/// The game window's frame starts drawing, before its cameras: on the render thread when the frame is handed to it, else
	/// on the main thread. What <see cref="RenderEnvmaps"/> left for the drawing (cube faces) records here.
	/// </summary>
	void DrawCaptures()
	{
	}
}

internal readonly record struct ActiveSceneView( SceneCamera Camera, Transform Transform, float FieldOfView, float ZNear,
	float ZFar, Vector2 Size, bool Orthographic, Matrix? Projection, bool Capture );

/// <summary>
/// Which <see cref="ISceneRenderer"/> renders scenes: Borealis in a process drawing on Borealis.Vulkan,
/// <see cref="None"/> in any other (a server, a headless test, a content worker), which renders nothing.
/// </summary>
internal static class SceneRenderer
{
	/// <summary>
	/// What renders in a process without a Borealis.Vulkan device: nothing.
	/// </summary>
	public static ISceneRenderer None { get; } = new NoSceneRenderer();

	/// <summary>
	/// Borealis, through the GameObject bridge, on Borealis.Vulkan. Set by Sandbox.Rendering when the app system installs it.
	/// </summary>
	public static ISceneRenderer Borealis { get; set; }

	/// <summary>
	/// What renders this frame: Borealis on a Borealis.Vulkan device when it's installed, <see cref="None"/> otherwise.
	/// </summary>
	public static ISceneRenderer Current { get; private set; } = None;

	/// <summary>
	/// While a scene's cameras draw (<see cref="Scene.DrawRender"/>): the one drawn into the window last, with the size it
	/// draws at. A texture camera drawn before it may draw its sun's cascades for it, which it then takes. None otherwise.
	/// </summary>
	internal static (SceneCamera Camera, Vector2? Size) Lead { get; set; }

	/// <summary>
	/// Pick the renderer, at the top of the frame's output.
	/// </summary>
	internal static void BeginFrame()
	{
		Current = ManagedSceneRendering.Enabled && Borealis is not null ? Borealis : None;
		Current.BeginFrame();
	}

	/// <summary>
	/// Called when a camera is disposed. While the render thread draws a frame, after it (<see cref="ForgetAfterDrawing"/>):
	/// the frame may be drawing the camera's views.
	/// </summary>
	internal static void Forget( SceneCamera camera )
	{
		if ( Borealis is null ) return;
		if ( WhileDrawing )
		{
			lock ( forgottenCameras ) forgottenCameras.Add( camera );
			return;
		}

		Borealis.Forget( camera );
	}

	/// <summary>
	/// Called when a scene world is deleted. While the render thread draws a frame, after it (<see cref="ForgetAfterDrawing"/>):
	/// the frame may be drawing the world.
	/// </summary>
	internal static void Forget( SceneWorld world )
	{
		if ( Borealis is null ) return;
		if ( WhileDrawing )
		{
			lock ( forgottenCameras ) forgottenWorlds.Add( world );
			return;
		}

		Borealis.Forget( world );
	}

	// Cameras and worlds that went while the render thread drew a frame, forgotten once it's drawn
	static readonly List<SceneCamera> forgottenCameras = new();
	static readonly List<SceneWorld> forgottenWorlds = new();

	// The main thread, while the render thread draws a frame handed to it
	static bool WhileDrawing => !ThreadSafe.IsRenderThread && BorealisVulkanRenderBackend.DrawingOnRenderThread;

	/// <summary>
	/// The render thread has drawn the frame handed to it (the main thread joined it): the cameras and worlds that went while
	/// it drew are forgotten now, in the order they went (cameras first: a world's views go with its cameras).
	/// </summary>
	internal static void ForgetAfterDrawing()
	{
		lock ( forgottenCameras )
		{
			if ( forgottenCameras.Count == 0 && forgottenWorlds.Count == 0 ) return;
			foreach ( var camera in forgottenCameras ) Borealis?.Forget( camera );
			foreach ( var world in forgottenWorlds ) Borealis?.Forget( world );
			forgottenCameras.Clear();
			forgottenWorlds.Clear();
		}
	}

	/// <summary>
	/// Whether background shader compilation or deferred Vulkan pipeline builds are currently in flight.
	/// </summary>
	internal static bool HasPendingShaderWork => Current.HasPendingShaderWork;

	/// <summary>
	/// Wait off the calling thread until at least one background shader or pipeline compile finishes, or all pending work drains.
	/// </summary>
	internal static Task WaitForPendingShadersAsync( System.Threading.CancellationToken cancellation = default )
		=> Current.WaitForPendingShadersAsync( cancellation );

	static readonly System.Threading.AsyncLocal<BitmapRenderScope> currentBitmapScope = new();

	/// <summary>Active non-blocking bitmap render scope in this execution context, if any.</summary>
	internal static BitmapRenderScope CurrentBitmapScope => currentBitmapScope.Value;

	/// <summary>
	/// Keep cold custom shader compiles off the main thread during <c>RenderToBitmap</c> calls in this execution context
	/// and track whether any draw was skipped or fell back to a compiling stand-in (<see cref="BitmapRenderScope.Incomplete"/>).
	/// </summary>
	internal static BitmapRenderScope BeginNonBlockingBitmapRender() => new( waitForShaders: false );

	internal sealed class BitmapRenderScope : IDisposable
	{
		readonly BitmapRenderScope previous;
		bool disposed;

		public bool WaitForShaders { get; }
		public bool Incomplete { get; internal set; }

		internal BitmapRenderScope( bool waitForShaders )
		{
			WaitForShaders = waitForShaders;
			previous = currentBitmapScope.Value;
			currentBitmapScope.Value = this;
		}

		public void Dispose()
		{
			if ( disposed ) return;
			disposed = true;
			currentBitmapScope.Value = previous;
		}
	}

	/// <summary>
	/// Called at startup, before anything renders. Picks the renderer for what renders before the first frame's output
	/// (startup, and tests that drive frames themselves).
	/// </summary>
	internal static void WarmUp()
	{
		using var timing = ProfileScope.Open( "SceneRenderer.WarmUp" );

		BeginFrame();
		if ( ManagedSceneRendering.Enabled ) Borealis?.WarmUp();
	}

	/// <summary>
	/// Called at engine shutdown, while native is still there.
	/// </summary>
	internal static void Shutdown()
	{
		Borealis?.Shutdown();
		Borealis = null;
		Current = None;
	}

	/// <summary>
	/// A process with no device to draw on: every render is skipped.
	/// </summary>
	sealed class NoSceneRenderer : ISceneRenderer
	{
		public void Render( SceneCamera camera, SwapChainHandle_t swapChain, Vector2? size, in ViewSetup setup ) { }
		public void RenderToTexture( SceneCamera camera, Texture target, Vector2? size, in ViewSetup setup ) { }

		public bool RenderToTexture( SceneCamera camera, Texture target, Texture depthTarget, in ViewSetup setup, out ViewData viewData )
		{
			viewData = default;
			return false;
		}

		public void RenderToBitmap( SceneCamera camera, Bitmap bitmap, in ViewSetup setup ) { }
		public void RenderToCube( SceneCamera camera, Texture cube, in ViewSetup setup, CubemapRendering.GGXFilterType? filter = null ) { }
		public void Forget( SceneCamera camera ) { }
		public void Forget( SceneWorld world ) { }
		public void Shutdown() { }
		public void WarmUp() { }
		public void RenderEnvmaps( Scene scene ) { }
	}
}
