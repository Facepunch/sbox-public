
namespace Editor.MeshEditor;

/// <summary>
/// Scale selected Mesh Elements.<br/> <br/> 
/// <b>Ctrl</b> - toggle snap to grid<br/>
/// <b>Shift</b> - extrude selection
/// </summary>
[Title( "Scale" )]
[Icon( "meshtools/move_modes/scale.png" )]
[Alias( "mesh.scale.mode" )]
[Order( 2 )]
public sealed class ScaleMode : MoveMode
{
	private Vector3 _moveDelta;
	private Vector3 _size;
	private Vector3 _origin;
	private Rotation _basis;

	Vector3 _lastOrigin;
	Rotation _lastBasis;
	Vector3 _dragScale = Vector3.One;
	Vector3 _lastScale = Vector3.One;

	internal override string AdjustmentLabel => _dragScale == Vector3.One || _dragScale.x <= 0 || _dragScale.y <= 0 || _dragScale.z <= 0
		? null : "Last scale factor";

	internal override void ApplyAdjustment( SelectionTool tool, float? value )
	{
		var scale = _lastScale;
		if ( value.HasValue )
		{
			for ( int i = 0; i < 3; i++ )
				if ( _dragScale[i] != 1 ) scale[i] = value.Value;
		}

		var delta = value.HasValue ? scale / _lastScale : scale;
		if ( delta == Vector3.One ) return;

		tool.StartAdjustment( !value.HasValue );
		tool.Scale( _lastOrigin, _lastBasis, delta );
		_lastScale = scale;
	}

	public override void OnBegin( SelectionTool tool )
	{
		_moveDelta = default;
		_basis = tool.CalculateSelectionBasis();
		var bounds = tool.CalculateLocalBounds();
		_size = bounds.Size;
		_origin = tool.Pivot.Position;

		if ( _size.x < 0.1f ) _size.x = 0;
		if ( _size.y < 0.1f ) _size.y = 0;
		if ( _size.z < 0.1f ) _size.z = 0;
	}

	protected override void OnUpdate( SelectionTool tool )
	{
		using ( Gizmo.Scope( "Tool", new Transform( _origin ) ) )
		{
			Gizmo.Hitbox.DepthBias = 0.01f;
			Gizmo.Hitbox.CanInteract = CanUseGizmo;

			if ( Gizmo.Control.UpdateScale( "scale", Vector3.Zero, out var delta, _basis ) )
			{
				_moveDelta += delta / 0.01f;

				var size = (_size + Gizmo.Snap( _moveDelta, _moveDelta ) * 2.0f).ComponentMax( Vector3.Zero );
				var scale = new Vector3(
						_size.x != 0 ? size.x / _size.x : 1,
						_size.y != 0 ? size.y / _size.y : 1,
						_size.z != 0 ? size.z / _size.z : 1
					);

				if ( tool.DragStarted || scale != Vector3.One )
				{
					tool.StartDrag();
					(_lastOrigin, _lastBasis) = (_origin, _basis);
					_dragScale = _lastScale = scale;
					tool.Scale( _origin, _basis, scale );
					tool.UpdateDrag();
				}
			}
			Gizmo.Draw.Scale( "scale", _basis );
		}
	}
}
