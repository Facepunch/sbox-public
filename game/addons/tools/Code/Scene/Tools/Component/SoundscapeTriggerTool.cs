namespace Editor;

public class SoundscapeTriggerTool : EditorTool<SoundscapeTrigger>
{
	IDisposable _undo;

	public override void OnDisabled() => FinishResize();

	void FinishResize()
	{
		_undo?.Dispose();
		_undo = null;
	}

	public override void OnUpdate()
	{
		var trigger = GetSelectedComponent<SoundscapeTrigger>();
		if ( !Gizmo.Pressed.Any || trigger?.Type != SoundscapeTrigger.TriggerType.Box )
			FinishResize();

		if ( trigger?.Type != SoundscapeTrigger.TriggerType.Box ) return;

		using var scope = Gizmo.Scope( "Soundscape Trigger", trigger.WorldTransform );
		var bounds = new BBox( -trigger.BoxSize, trigger.BoxSize );
		if ( Gizmo.Control.UpdateBoundingBox( "Bounds", bounds, out var resized, out _, out var axis ) )
		{
			_undo ??= SceneEditorSession.Active.UndoScope( "Resize Soundscape Trigger" ).WithComponentChanges( trigger ).Push();

			// BoxSize stores half-extents about the trigger origin. Mirror the dragged face.
			trigger.BoxSize = Vector3.Max( resized.Size * 0.5f + resized.Center * axis, Vector3.Zero );
		}
		Gizmo.Draw.BoundingBox( "Bounds", new BBox( -trigger.BoxSize, trigger.BoxSize ) );
	}
}
