namespace Sandbox;

public partial class GameTransform
{
	/// <summary>
	/// Called when the transform is changed
	/// </summary>
	public Action OnTransformChanged;

	/// <summary>
	/// I need to know the root transform that actually changed
	/// </summary>
	internal Action<GameTransform> OnTransformChangedInternal;

	/// <summary>
	/// Our transform has changed, which means our children transforms changed too
	/// tell them all.
	/// </summary>
	internal void TransformChanged( bool useTargetLocal = false, GameTransform root = null )
	{
		root ??= this;

		_worldCached = default;
		_worldInterpCached = default;

		// Most child bones have no listeners, skip the callback setup for them
		if ( OnTransformChanged is not null || OnTransformChangedInternal is not null )
		{
			InsideChangeCallback = useTargetLocal;

			try
			{
				OnTransformChanged?.Invoke();
				OnTransformChangedInternal?.Invoke( root );
			}
			finally
			{
				InsideChangeCallback = false;
			}
		}

		var children = GameObject.Children;
		for ( int i = children.Count - 1; i >= 0; i-- )
		{
			if ( i >= children.Count )
				continue;

			var child = children[i];
			if ( child is null )
			{
				children.RemoveAt( i );
				continue;
			}

			try
			{
				var transform = child.Transform;
				if ( transform.IsFollowingParent() )
					transform.TransformChanged( false, root );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Exception when calling TransformChanged on {child}: {e.Message}" );
			}
		}
	}
}
