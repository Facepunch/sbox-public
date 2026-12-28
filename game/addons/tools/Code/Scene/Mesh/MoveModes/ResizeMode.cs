
namespace Editor.MeshEditor;

/// <summary>
/// Resize everything in the selection using box resize handles.
/// </summary>
[Title( "Resize" )]
[Icon( "meshtools/move_modes/resize.png" )]
[Alias( "mesh.resize.mode" )]
[Order( 4 )]
public sealed class ResizeMode : MoveMode
{
	private BBox _startBox;
	private BBox _box;
	private Rotation _basis;

	public override void OnBegin( SelectionTool tool )
	{
		_basis = tool.CalculateSelectionBasis();
		_startBox = tool.GlobalSpace && _basis == Rotation.Identity ? tool.CalculateSelectionBounds() : tool.CalculateLocalBounds();
		_box = _startBox;
	}

	protected override void OnUpdate( SelectionTool tool )
	{
		var snapTarget = FindVertexSnapTarget( tool );

		using ( Gizmo.Scope( "box", new Transform( Vector3.Zero, _basis ) ) )
		{
			Gizmo.Hitbox.DepthBias = 0.01f;
			Gizmo.Hitbox.CanInteract = CanUseGizmo;

			if ( Gizmo.Control.UpdateBoundingBox( "resize", _box, out var outBox, out _, out var resizeAxis ) )
			{
				_box = outBox;
				if ( snapTarget.HasValue )
					ApplyVertexSnap( ref _box, resizeAxis, _basis.Inverse * snapTarget.Value );
				if ( tool.DragStarted || _box != _startBox )
				{
					tool.StartDrag();
					ResizeBBox( tool, _startBox, _box, _basis );
					tool.UpdateDrag();
				}
			}
			Gizmo.Draw.BoundingBox( "resize", _box );

			// Keep dimension lines in the same coordinate system as their handles.
			if ( tool.ShowSelectionBounds )
				DimensionDisplay.DrawBounds( _box );
		}
	}

	internal static void ApplyVertexSnap( ref BBox box, Vector3 axis, Vector3 target )
	{
		var i = FaceAxis( axis );

		if ( IsMaxsFace( axis ) ) box.Maxs[i] = target[i];
		else box.Mins[i] = target[i];
	}

	static void ResizeBBox( SelectionTool tool, BBox prevBox, BBox newBox, Rotation basis )
	{
		var prevSize = prevBox.Size;
		var newSize = newBox.Size;
		var dMin = newBox.Mins - prevBox.Mins;
		var dMax = newBox.Maxs - prevBox.Maxs;

		var scale = Vector3.One;
		var origin = prevBox.Center;

		for ( var i = 0; i < 3; i++ )
		{
			if ( !prevSize[i].AlmostEqual( 0.0f ) ) scale[i] = newSize[i] / prevSize[i];
			if ( MathF.Abs( dMax[i] ) > MathF.Abs( dMin[i] ) ) origin[i] = prevBox.Mins[i];
			else if ( MathF.Abs( dMin[i] ) > MathF.Abs( dMax[i] ) ) origin[i] = prevBox.Maxs[i];
		}

		tool.Resize( basis * origin, basis, scale );
	}

	static int FaceAxis( Vector3 axis ) => axis.x != 0 ? 0 : axis.y != 0 ? 1 : 2;
	static bool IsMaxsFace( Vector3 axis ) => axis[FaceAxis( axis )] > 0;
}
