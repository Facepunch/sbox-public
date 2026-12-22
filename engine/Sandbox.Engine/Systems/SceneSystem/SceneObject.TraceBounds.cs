namespace Sandbox;

public partial class SceneObject
{
	// Goes up when the transform or the model changes: _traceBounds is current while _traceBoundsStamp equals it
	int _traceStamp;
	int _traceBoundsStamp = -1;
	BBox _traceBounds;

	/// <summary>
	/// The world box around its model's mesh bounds (grown as a trace grows them) at its transform, for a render-mesh
	/// trace to skip it without leaving world space. Worked out on the first trace after the transform or the model
	/// changed. A point at the origin without a model. The stamp, rather than a flag, means a box worked out on one
	/// thread while another moved the object is worked out again.
	/// </summary>
	internal BBox TraceBounds
	{
		get
		{
			var stamp = _traceStamp;
			if ( _traceBoundsStamp == stamp ) return _traceBounds;

			var bounds = _keptModel is { native.IsNull: false } model ? TransformBounds( _transform, model.Bounds.Grow( 1.0f ) ) : default;
			_traceBounds = bounds;
			_traceBoundsStamp = stamp;
			return bounds;
		}
	}
}
