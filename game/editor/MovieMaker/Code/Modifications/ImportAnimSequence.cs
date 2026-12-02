using Sandbox.MovieMaker;
using Sandbox.MovieMaker.Compiled;

namespace Editor.MovieMaker;

#nullable enable

[MovieModification( "Import Anim Sequence",
	Description = "Bake an animation sequence from the renderer's model to bone tracks.",
	Group = "Skinned Model Renderer",
	Icon = "local_movies" )]
public class ImportAnimSequence : BlendModification
{
	public override bool CanStart( TrackListView trackList, TimeSelection selection )
	{
		return trackList.LastSelected.GetSkinnedModelRendererTrack() is (_, _, { Model.AnimationCount: > 0 });
	}

	public override void Start( TrackListView trackList, TimeSelection selection )
	{
		if ( trackList.LastSelected.GetSkinnedModelRendererTrack() is not (_, var rendererTrack, { Model.AnimationCount: > 0 } renderer) )
		{
			Cancel();
			return;
		}

		AnimationPickerDialog.Show( renderer.Model,
			animName => Import( renderer, rendererTrack, selection, animName ),
			Cancel );
	}

	private void Import( SkinnedModelRenderer renderer, ProjectReferenceTrack<SkinnedModelRenderer> rendererTrack, TimeSelection selection, string animName )
	{
		if ( EditMode.Modification != this ) return;

		using var undoScope = EditMode.Session.History.Push( $"Import Animation ({animName})" );

		var compiledRootTrack = MovieClip.RootGameObject( rendererTrack.Parent!.Name, rendererTrack.Parent!.Id );
		var compiledRendererTrack = compiledRootTrack.Component<SkinnedModelRenderer>( rendererTrack.Id );

		var options = new BakeAnimationsOptions(
			SampleRate: EditMode.Project.SampleRate,
			ParentTrack: compiledRendererTrack,
			IncludeRootMotion: true,
			OnInitialize: model =>
			{
				model.UseAnimGraph = false;
				model.CurrentSequence.Name = animName;
			}
		);

		var compiledTracks = renderer.BakeAnimation( selection.TotalTimeRange, options );

		SetFromTracks( compiledTracks, selection.TotalTimeRange, MovieTime.Zero, isAdditive: false );

		EditMode.SelectionChanged();
		EditMode.DisplayAction( "local_movies" );
	}

	/// <summary>
	/// No animation was picked, so drop this modification if it's still pending. Keeps any
	/// animation imported by an earlier run that hasn't been applied yet.
	/// </summary>
	private void Cancel()
	{
		if ( EditMode.Modification != this || HasChanges ) return;

		EditMode.CancelChanges();
	}
}
