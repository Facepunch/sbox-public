using Sandbox.Rendering;

namespace Sandbox;

public sealed partial class CameraComponent : Component, Component.ExecuteInEditor
{
	/// <summary>
	/// The layers the game's update builds this frame's post processing into (<see cref="PostProcessSystem"/>).
	/// </summary>
	internal PostProcessLayers PostProcess { get; private set; } = new PostProcessLayers();

	PostProcessLayers _drawnPostProcess;

	/// <summary>
	/// The layers the camera's drawing runs: those built for the frame, taken when a frame of its scene is prepared
	/// (<see cref="Scene.TakePostProcess"/>), so a render thread drawing them while the game builds the next frame's into the
	/// other set reads only its own. A camera never taken (one only rendered by hand) draws what's built.
	/// </summary>
	internal PostProcessLayers DrawnPostProcess => _drawnPostProcess ?? PostProcess;

	/// <summary>
	/// At the frame's extract, on the main thread with nothing drawing: the layers built since the last extract become the
	/// ones drawn, and the next frame builds into the others.
	/// </summary>
	internal void TakePostProcess()
	{
		if ( !PostProcess.Rebuilt ) return;
		PostProcess.Rebuilt = false;
		PostProcess.Sort();
		var drawn = PostProcess;
		PostProcess = _drawnPostProcess ?? new PostProcessLayers();
		_drawnPostProcess = drawn;
	}

	/// <summary>
	/// Whether this camera's drawing may read the depth-normals prepass's G-buffer: the scene asks, or a post processing layer
	/// or custom command list may read normals (<see cref="StageInputs.Normals"/>). Any blit nobody declared may, as every
	/// existing package's does; the engine's own effects declare what theirs read (<see cref="CommandList.DeclaredInputs"/>).
	/// On Borealis this is the camera's request only: its normals target follows screen-space reflections and the device
	/// (<c>ScreenSpaceReflectionsLayer.NormalsFor</c>), and without one <c>Normals::Sample</c> rebuilds normals from depth
	/// (<c>NormalsTextureIndex</c> -1).
	/// </summary>
	bool WantsDepthNormals( SceneCamera camera ) => Scene.RenderAttributes.GetBool( "NeedsDepthNormals" ) || ((DrawnPostProcess.Inputs | CustomCommandListInputs( camera )) & StageInputs.Normals) != 0;

	/// <summary>
	/// Whether independent post processing can run ahead of <paramref name="stage"/> on <paramref name="queue"/>.
	/// </summary>
	bool HasEarlyPostProcess( Stage stage, PostProcessQueue queue ) => PostProcessSystem.EnablePostProcess && DrawnPostProcess.HasEarlyPostProcess( stage, queue );

	/// <summary>
	/// Whether the post processing drawn this frame reads its motion (<see cref="PostProcessLayers.ReadsMotionVectors"/>).
	/// </summary>
	bool ReadsMotionVectors() => PostProcessSystem.EnablePostProcess && DrawnPostProcess.ReadsMotionVectors;

	/// <summary>
	/// Run it, under the conditions the stage would (<c>PostProcessSystem.OnRenderStage</c>). On the render thread.
	/// </summary>
	void RenderEarlyPostProcess( Stage stage, PostProcessQueue queue )
	{
		if ( !PostProcessSystem.EnablePostProcess || !Graphics.PostProcessEnabled ) return;
		if ( !DrawsWithFallbacks( sceneCamera ) )
		{
			DrawnPostProcess.RenderEarlyPostProcess( stage, queue );
			return;
		}

		using ( Borealis.RedrawnEveryFrame.Begin() )
			DrawnPostProcess.RenderEarlyPostProcess( stage, queue );
	}

	/// <summary>
	/// The tonemap layer the output copy can draw this frame (<see cref="PostProcessLayers.DeferTonemap"/>): when its stage would
	/// draw it and nothing else draws in its stage after it (no command lists there). For the view's <see cref="StagePlan"/>,
	/// on the render thread before the frame's block.
	/// </summary>
	PostProcessLayer DeferTonemap( SceneCamera camera, bool allowed )
		=> DrawnPostProcess.DeferTonemap( allowed && PostProcessSystem.UberOutput && PostProcessSystem.DrawsStage( Stage.Tonemapping ) && !HasCommandLists( camera, Stage.Tonemapping ) );

	/// <summary>
	/// The first run after post processing the output copy can draw with the uber post shader, when its stage would draw it
	/// (<see cref="PostProcessLayers.OutputRun"/>). For the view's plan, on the render thread before the output.
	/// </summary>
	PostProcessLayer OutputRun( bool allowed )
		=> DrawnPostProcess.OutputRun( allowed && PostProcessSystem.UberOutput && PostProcessSystem.DrawsStage( Stage.AfterPostProcess ) );

	/// <summary>
	/// Enable or disable post processing for this camera.
	/// </summary>
	[Header( "Post Processing" )]
	[Property]
	public bool EnablePostProcessing { get; set; } = true;

	/// <summary>
	/// Apply effects from scene volumes in addition to effects on this camera.
	/// Disable for intermediate render targets that will be composited before colour grading.
	/// </summary>
	[Property, ShowIf( nameof( EnablePostProcessing ), true )]
	public bool EnablePostProcessVolumes { get; set; } = true;

	/// <summary>
	/// If set then we'll trigger post process volumes from this position, instead of the camera's position.
	/// </summary>
	[Property]
	public GameObject PostProcessAnchor { get; set; }
}
