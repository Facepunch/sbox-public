namespace Editor.MeshEditor;

static class SelectionFrameUtil
{
	public static void FramePoints( IEnumerable<Vector3> points )
	{
		var list = points.ToList();
		if ( list.Count == 0 )
			return;

		var bounds = BBox.FromPoints( list );

		const float minPadding = 5f;

		if ( bounds.Size.Length < minPadding )
		{
			bounds = BBox.FromPositionAndSize( bounds.Center, minPadding );
		}

		SceneEditorSession.Active.FrameTo( bounds );
	}
}
