namespace Editor.MeshEditor;

sealed partial class DeformTool : EditorTool
{
	public enum Direction { Auto, LocalX, LocalY, LocalZ, WorldX, WorldY, WorldZ }

	readonly ObjectSelection _owner;
	readonly Target[] _targets;
	readonly ToolUndoStack _undo = new();
	readonly int _selection;
	readonly bool _editing;
	readonly MeshDeformer _layer;
	MeshDeformer _last;
	MeshDeformer _prepared;
	Direction _direction;
	bool _valid;
	int[] _points = [];
	int Point => _points[0];

	public static void Open( ObjectSelection owner, MeshComponent[] meshes, MeshDeformer layer, int? index = null )
	{
		if ( meshes.Length == 0 || meshes.Any( m => !m.IsValid() || m.Mesh == null ) ) return;
		if ( index.HasValue && (meshes.Length != 1 || !ReferenceEquals( meshes[0].Deformation?.Layers?.ElementAtOrDefault( index.Value ), layer )) ) return;
		var targets = meshes.Select( m => new Target( m, index ) ).ToArray();
		if ( !Ready( targets ) ) return;
		owner.Tool.CurrentTool = new DeformTool( owner, targets, layer, index ) { Manager = owner.Manager };
	}

	static bool Ready( Target[] targets )
	{
		if ( targets.All( t => t.Prepare() ) ) return true;
		EditorWindow.StatusBar.ShowMessage( "Cannot deform an empty or zero-scale mesh. If you edited its vertices, bake the existing deformers first." );
		return false;
	}

	public static bool CanToggle( MeshComponent mesh ) =>
		mesh.IsValid() && mesh.Mesh != null && mesh.Deformation is { Layers: not null };

	public static void Toggle( MeshComponent[] meshes )
	{
		var targets = meshes.Where( CanToggle ).Select( m => new Target( m, null ) ).ToArray();
		if ( targets.Length == 0 || !Ready( targets ) ) return;

		var enabled = targets.Any( t => !t.Component.Deformation.Enabled );
		using var undo = SceneEditorSession.Active.UndoScope( "Toggle Deformation" )
			.WithComponentChanges( targets.Select( t => t.Component ) ).Push();
		foreach ( var target in targets )
			target.Write( target.Layers, enabled );
	}

	public static void Bake( MeshComponent[] meshes )
	{
		var targets = meshes.Where( m => m.IsValid() && m.Deformation != null ).ToArray();
		if ( targets.Length == 0 ) return;

		using var undo = SceneEditorSession.Active.UndoScope( "Bake Deformers" ).WithComponentChanges( targets ).Push();
		foreach ( var target in targets )
			target.ClearDeformation();
	}

	DeformTool( ObjectSelection owner, Target[] targets, MeshDeformer layer, int? index )
	{
		_owner = owner;
		_selection = owner.Selection.GetHashCode();
		_targets = targets;
		_editing = index.HasValue;
		_layer = _editing ? layer with { } : layer;
		if ( !_editing && layer is not NoiseDeformer ) Fit( Direction.Auto );
		if ( _layer is PathDeformer ) _points = [1];
	}

	void Fit( Direction direction )
	{
		var first = _targets[0];
		var rotation = direction >= Direction.WorldX ? Rotation.Identity : first.Transform.Rotation;
		var bounds = Bounds( rotation );
		if ( direction == Direction.Auto )
		{
			var size = bounds.Size;
			direction = size.x >= size.y && size.x >= size.z ? Direction.LocalX :
				size.y >= size.z ? Direction.LocalY : Direction.LocalZ;
		}

		if ( direction is Direction.LocalY or Direction.WorldY )
			rotation *= Rotation.LookAt( Vector3.Left, Vector3.Up );
		if ( direction is Direction.LocalZ or Direction.WorldZ )
			rotation *= Rotation.LookAt( Vector3.Up, Vector3.Forward );
		if ( direction is not (Direction.LocalX or Direction.WorldX) )
			bounds = Bounds( rotation );

		var frame = new Transform( rotation * bounds.Center, rotation );
		_layer.MeshToVolume = frame.ToLocal( first.Transform );
		_layer.Fit( Vector3.Max( bounds.Size, Vector3.One ) );
	}

	BBox Bounds( Rotation rotation )
	{
		var inverse = rotation.Inverse;
		var first = _targets[0];
		var bounds = BBox.FromPositionAndSize( inverse * first.Transform.PointToWorld( first.Input[0] ) );
		foreach ( var target in _targets )
			foreach ( var p in target.Input )
				bounds = bounds.AddPoint( inverse * target.Transform.PointToWorld( p ) );
		return bounds;
	}

	// A multi-object edit shares one volume, bound separately into each mesh's local space.
	Transform SpaceFor( Target target )
	{
		if ( _layer is NoiseDeformer noise )
			return noise.Space == NoiseDeformer.CoordinateSpace.World ? target.Transform : Transform.Zero.WithScale( target.Transform.Scale );

		var first = _targets[0];
		if ( target == first ) return _layer.MeshToVolume;
		var space = _layer.MeshToVolume;
		var relative = first.Transform.Rotation.Inverse;
		var rotation = space.Rotation * relative;
		return new Transform(
			space.Position + rotation * (target.Transform.Position - first.Transform.Position),
			rotation * target.Transform.Rotation, target.Transform.Scale );
	}

	public override void OnEnabled()
	{
		_undo.Push( "Start Deformation", Cancel );
		foreach ( var target in _targets ) target.Begin();
		UpdatePreview();
	}

	public override void OnDisabled()
	{
		_undo.Clear();
		foreach ( var target in _targets ) target.Restore();
	}

	bool IsCurrent => Selection.GetHashCode() == _selection && Array.TrueForAll( _targets, t => t.IsCurrent );

	public override void OnUpdate()
	{
		if ( !IsCurrent )
		{
			Cancel();
			return;
		}

		if ( _layer is not NoiseDeformer ) DrawControls();
		UpdatePreview();
	}

	void UpdatePreview()
	{
		if ( _last == _layer ) return;
		_last = _layer with { };
		_prepared = _last.Prepare();
		_valid = false;
		if ( _prepared == null ) return;
		foreach ( var target in _targets )
			if ( !target.Evaluate( _prepared, SpaceFor( target ) ) ) return;

		_valid = true;
		foreach ( var target in _targets ) target.Preview();
	}

	void Cancel() => _owner.Tool.CurrentTool = _owner;

	void Apply( bool remove = false )
	{
		if ( !IsCurrent || (remove && !_editing) ) return;
		if ( _targets.Any( t => !t.Surface.IsCurrent() ) )
		{
			Cancel();
			EditorWindow.StatusBar.ShowMessage( "The mesh changed during the preview. Start the deformation again." );
			return;
		}

		UpdatePreview();
		if ( remove ? !_targets[0].Evaluate( null ) : !_valid ) return;

		// Finish tool-local undo before recording the scene edit.
		using var scope = SceneEditorSession.Scope();
		Cancel();
		using var undo = SceneEditorSession.Active.UndoScope( remove ? "Remove Deformer" : $"Apply {LayerType.Title}" )
			.WithComponentChanges( _targets.Select( t => t.Component ) ).Push();
		foreach ( var target in _targets )
		{
			var layers = target.Layers.ToList();
			if ( remove || _editing ) layers.RemoveAt( target.Index );
			if ( !remove ) layers.Insert( target.Index, _layer with { MeshToVolume = SpaceFor( target ) } );
			// Apply commits the visible preview. Removing a layer leaves the stack's switch alone.
			target.Write( layers.ToArray(), enabled: !remove || target.Component.Deformation.Enabled );
		}
	}
}
