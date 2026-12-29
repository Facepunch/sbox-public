namespace Sandbox;

public partial class Scene : GameObject
{
	HashSet<GameObject> deleteList = new();
	readonly List<GameObject> _deleteBatch = new();
	bool _processingDeletes;

	/// <summary>
	/// Adds a GameObject to delete later
	/// </summary>
	internal void QueueDelete( GameObject gameObject )
	{
		deleteList.Add( gameObject );
	}

	/// <summary>
	/// Delete any GameObjects waiting to be deleted
	/// </summary>
	public void ProcessDeletes()
	{
		if ( deleteList.Count > 0 )
		{
			if ( _processingDeletes )
			{
				foreach ( var o in deleteList.ToArray() )
				{
					o.DestroyImmediate();
					deleteList.Remove( o );
				}
			}
			else
			{
				_processingDeletes = true;

				try
				{
					foreach ( var o in deleteList )
						_deleteBatch.Add( o );

					foreach ( var o in _deleteBatch )
					{
						o.DestroyImmediate();
						deleteList.Remove( o );
					}
				}
				finally
				{
					_deleteBatch.Clear();
					_processingDeletes = false;
				}
			}
		}

		// don't force the scene world to exist just to flush deletes
		_sceneWorld?.DeletePendingObjects();
	}
}
