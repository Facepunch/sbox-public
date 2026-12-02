using Sandbox.Rendering;

namespace Sandbox;

public abstract partial class Component
{
	/// <summary>
	/// Allows scene systems to react to render threads
	/// </summary>
	internal interface IRenderThread
	{
		void OnRenderStage( CameraComponent camera, Stage stage );

		/// <summary>
		/// <see cref="OnRenderStage(CameraComponent, Stage)"/> in the view <paramref name="plan"/> is of (null when there's none):
		/// what its output copy draws, which the stage skips (<see cref="StagePlan.TakenByOutput"/>).
		/// </summary>
		void OnRenderStage( CameraComponent camera, Stage stage, StagePlan plan ) => OnRenderStage( camera, stage );

		/// <summary>
		/// Whether <see cref="OnRenderStage(CameraComponent, Stage)"/> may draw at <paramref name="stage"/> for <paramref name="camera"/> this frame. On the
		/// render thread, before the stage; a stage nothing draws at isn't run (<see cref="SkippedStage"/> instead).
		/// </summary>
		bool DrawsAt( CameraComponent camera, Stage stage ) => true;

		/// <summary><see cref="DrawsAt(CameraComponent, Stage)"/> in the view <paramref name="plan"/> is of.</summary>
		bool DrawsAt( CameraComponent camera, Stage stage, StagePlan plan ) => DrawsAt( camera, stage );

		/// <summary>
		/// What <see cref="OnRenderStage(CameraComponent, Stage)"/> reads of the view's frame at <paramref name="stage"/>, for the
		/// view's <see cref="StagePlan"/>: everything, unless it says (<see cref="StageInputs"/>).
		/// </summary>
		StageInputs InputsAt( CameraComponent camera, Stage stage, StagePlan plan ) => StageInputs.Unknown;

		/// <summary>What running <paramref name="stage"/> with nothing to draw would have left done, when it isn't run.</summary>
		void SkippedStage( CameraComponent camera, Stage stage ) { }
	}
}
