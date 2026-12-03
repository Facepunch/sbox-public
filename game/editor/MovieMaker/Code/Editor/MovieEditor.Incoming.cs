using Sandbox.Diagnostics;
using Sandbox.MovieMaker;
using System.Linq;

namespace Editor.MovieMaker;

#nullable enable

partial class MovieEditor : EditorEvent.ISceneEdited
{
	void EditorEvent.ISceneEdited.GameObjectPreEdited( GameObject go, string propertyPath )
	{
		if ( GetOrCreateTrack( go, propertyPath ) is { } view )
		{
			PreChange( view );
		}
	}

	void EditorEvent.ISceneEdited.ComponentPreEdited( Component cmp, string propertyPath )
	{
		if ( GetOrCreateTrack( cmp, propertyPath ) is { } view )
		{
			PreChange( view );
		}
	}

	void EditorEvent.ISceneEdited.GameObjectEdited( GameObject go, string propertyPath )
	{
		if ( GetOrCreateTrack( go, propertyPath ) is { } view )
		{
			PostChange( view );
		}
	}

	void EditorEvent.ISceneEdited.ComponentEdited( Component cmp, string propertyPath )
	{
		if ( GetOrCreateTrack( cmp, propertyPath ) is { } view )
		{
			PostChange( view );
		}
	}

	private string NormalizeGameObjectProperty( string propertyName )
	{
		const string transformPrefix = "Transform.";

		if ( propertyName.StartsWith( transformPrefix, StringComparison.Ordinal ) )
		{
			return propertyName[transformPrefix.Length..];
		}

		return propertyName;
	}

	private bool CanRecord( Type targetType, ref string propertyPath )
	{
		if ( targetType == typeof( GameObject ) )
		{
			propertyPath = NormalizeGameObjectProperty( propertyPath );
		}

		if ( propertyPath.Length > 2 && propertyPath[^2..] is ".x" or ".y" or ".z" or ".w" )
		{
			propertyPath = propertyPath[..^2];
		}

		if ( targetType == typeof( GameObject ) )
		{
			if ( propertyPath is not ("LocalScale" or "LocalRotation" or "LocalPosition" or "Tags" or "Enabled") )
			{
				return false;
			}
		}

		return true;
	}

	private TrackView? GetOrCreateTrack( GameObject go, string propertyPath )
	{
		if ( !CanRecord( typeof( GameObject ), ref propertyPath ) ) return null;

		try
		{
			if ( Session?.EditMode?.AllowTrackCreation is not true )
			{
				return Session?.TrackList.Find( go )?.Find( propertyPath );
			}

			var track = Session.GetOrCreateTrack( go, propertyPath );

			Session.TrackList.Update();

			return Session.TrackList.Find( track );
		}
		catch
		{
			// Track not editable
			return null;
		}
	}

	private TrackView? GetOrCreateTrack( Component cmp, string propertyPath )
	{
		if ( !CanRecord( cmp.GetType(), ref propertyPath ) ) return null;

		try
		{
			if ( Session?.EditMode?.AllowTrackCreation is not true )
			{
				return Session?.TrackList.Find( cmp )?.Find( propertyPath );
			}

			var track = Session.GetOrCreateTrack( cmp, propertyPath );

			Session.TrackList.Update();

			return Session.TrackList.Find( track );
		}
		catch
		{
			// Track not editable
			return null;
		}
	}

	private bool PreChange( TrackView view )
	{
		if ( view.IsLocked ) return false;

		if ( view.Target is ITrackProperty { Value: ITagSet tags } )
		{
			// Each tag has its own track, so wait until we know which tags changed

			_tagsBeforeEdit[view.Track.Id] = GetLocalTags( tags );
			return false;
		}

		if ( Session?.EditMode?.PreChange( view ) is true )
		{
			// We've changed the movie by doing a temporary change to the scene,
			// no need for the scene session to record it in undo history

			SceneEditorSession.Active?.CancelUndoScope();

			view.MarkValueChanged();
			return true;
		}

		return false;
	}

	private bool PostChange( TrackView view )
	{
		if ( view.IsLocked ) return false;

		if ( view.Target is ITrackProperty { Value: ITagSet tags } )
		{
			return PostChangeTags( view, tags );
		}

		if ( Session?.EditMode?.PostChange( view ) is true )
		{
			// We've changed the movie by doing a temporary change to the scene,
			// no need for the scene session to record it in undo history

			SceneEditorSession.Active?.CancelUndoScope();

			view.MarkValueChanged();
			return true;
		}

		return false;
	}

	#region Tags

	/// <summary>
	/// Tags of a tag set track's target when an edit started, by track ID, so <see cref="PostChangeTags"/>
	/// can tell which tags changed.
	/// </summary>
	private readonly Dictionary<Guid, IReadOnlySet<string>> _tagsBeforeEdit = new();

	/// <summary>
	/// Tags set on this tag set itself, not inherited, matching what each tag track controls.
	/// </summary>
	private static IReadOnlySet<string> GetLocalTags( ITagSet tags ) =>
		(tags is GameTags gameTags ? gameTags.TryGetAll( false ) : tags.TryGetAll())
			.ToHashSet( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A tag set was edited: change the track of each tag that was added or removed.
	/// </summary>
	private bool PostChangeTags( TrackView view, ITagSet tags )
	{
		// Only once per pre-edit, so a stale snapshot never records changes made since, like by undo or gameplay

		if ( !_tagsBeforeEdit.Remove( view.Track.Id, out var before ) ) return false;

		var after = GetLocalTags( tags );
		var changed = false;

		foreach ( var tag in before.Except( after ).Concat( after.Except( before ) ).ToArray() )
		{
			if ( GetOrCreateTagTrack( view, tag ) is not { } tagView ) continue;

			var hasTag = after.Contains( tag );

			// Edit modes read the value before a change in PreChange, so put the tag back while they do

			tags.Set( tag, !hasTag );

			try
			{
				PreChange( tagView );
			}
			finally
			{
				tags.Set( tag, hasTag );
			}

			changed |= PostChange( tagView );
		}

		return changed;
	}

	private TrackView? GetOrCreateTagTrack( TrackView tagSetView, string tag )
	{
		if ( Session is not { } session ) return null;

		try
		{
			if ( session.EditMode?.AllowTrackCreation is not true )
			{
				return tagSetView.Find( tag );
			}

			var track = session.GetOrCreateTrack( tagSetView.Track, tag );

			session.TrackList.Update();

			return session.TrackList.Find( track );
		}
		catch
		{
			// Track not editable
			return null;
		}
	}

	#endregion
}
