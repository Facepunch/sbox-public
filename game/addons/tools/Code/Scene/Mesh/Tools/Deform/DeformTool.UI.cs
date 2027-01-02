namespace Editor.MeshEditor;

partial class DeformTool
{
	bool CanChangeAxis => _layer is not LatticeDeformer cage || !Array.Exists( cage.Offsets, p => p != Vector3.Zero );

	/// <summary>Align the length of the deformer with an object or world axis. Auto uses the longest local axis.</summary>
	public Direction LengthAxis
	{
		get => _direction;
		set
		{
			if ( _direction == value || !CanChangeAxis ) return;
			_resizeSource = null;
			_direction = value;
			Fit( value );
		}
	}

	/// <summary>Bypass just this layer while keeping its settings.</summary>
	public bool Enabled { get => !_layer.Disabled; set => _layer.Disabled = !value; }

	TypeDescription LayerType => EditorTypeLibrary.GetType( _layer.GetType() );

	// Refit from the last hand-edited cage so scrubbing the resolution never compounds resampling errors.
	LatticeDeformer _resizeSource;

	/// <summary>Cells per axis. Resizing can lose detail. Adding Bezier divisions preserves the curve.</summary>
	public Vector3Int Divisions
	{
		get => Cage.Divisions;
		set
		{
			var previous = Divisions;
			var source = _resizeSource?.Interpolation == Cage.Interpolation ? _resizeSource : Cage with { };
			Cage.Resize( value, source );
			_resizeSource = Divisions == source.Divisions ? null : source;
			if ( Divisions != previous ) _points = [];
		}
	}

	/// <summary>Location of the first selected point. Moving it also moves the other selected points.</summary>
	public Vector3 PointPosition
	{
		get => _points.Length > 0 ? Position( Point ) : default;
		set
		{
			if ( _points.Length > 0 ) MovePoint( Point, value );
		}
	}

	/// <summary>Twist the cross section at this point, in degrees.</summary>
	[Range( -180, 180 ), Step( 1 )]
	public float Roll
	{
		get => _points.Length == 1 ? Path.Points[Point].Roll : default;
		set
		{
			if ( _points.Length == 1 ) SetPoint( Path.Points[Point] with { Roll = value } );
		}
	}

	/// <summary>Scale the cross section at this point.</summary>
	[Range( 0.01f, 4, clamped: false ), Step( 0.01f )]
	public float Width
	{
		get => _points.Length == 1 ? Path.Points[Point].Scale.y : default;
		set
		{
			if ( _points.Length == 1 ) SetPoint( Path.Points[Point] with { Scale = new Vector3( Math.Max( 0.01f, value ) ) } );
		}
	}

	public override Widget CreateToolSidebar()
	{
		var sidebar = new ToolSidebarWidget();
		sidebar.AddTitle( $"{LayerType.Title} Deformer", LayerType.Icon );
		var settings = this.GetSerialized();
		var layer = _layer.GetSerialized();
		var before = State;
		foreach ( var obj in new[] { settings, layer } )
		{
			obj.OnPropertyStartEdit += _ => before = State;
			obj.OnPropertyFinishEdit += p => Record( $"Adjust {p.DisplayName}", before );
		}

		var group = sidebar.AddGroup( "Volume" );
		group.Spacing = 8;
		if ( !_editing && _layer is not NoiseDeformer ) Field( nameof( LengthAxis ) );
		Field( nameof( Enabled ) );

		Section( LayerType.Title );
		if ( _layer is LatticeDeformer ) Field( nameof( Divisions ) );
		foreach ( var property in layer )
			if ( property.HasAttribute<PropertyAttribute>() ) AddField( property );

		if ( _layer is PathDeformer && Scene.GetAllComponents<LineRenderer>().Any() )
			group.Add( new Button( "Import Line…", "timeline" ) { Clicked = ImportLine, ToolTip = "Copy points from a scene Line Renderer into this path" } );

		if ( _layer is PathDeformer or LatticeDeformer )
		{
			Section( "Selection" );
			Field( nameof( PointPosition ) );
			if ( _layer is PathDeformer )
			{
				Field( nameof( Roll ) );
				Field( nameof( Width ) );
				var row = group.AddRow();
				row.Spacing = 6;
				var insert = row.Add( new Button( "Insert", "add" ) { Clicked = InsertPoint, ToolTip = "Insert after the selected point" } );
				insert.Bind( "Enabled" ).ReadOnly().From( () => _points.Length == 1, null );
				var remove = row.Add( new Button( "Delete", "remove" ) { Clicked = DeletePoint, ToolTip = "Keep at least two points, or three for a loop" } );
				remove.Bind( "Enabled" ).ReadOnly().From( () => CanDeletePoint, null );
			}

			group.Add( new Button( _layer is PathDeformer ? "Reset Path" : "Reset Cage", "restart_alt" ) { Clicked = ResetPoints } );
		}

		if ( _editing )
		{
			sidebar.Layout.AddSpacingCell( 12 );
			sidebar.Layout.Add( new Button( "Remove Deformer", "delete" ) { Clicked = () => Apply( true ) } );
		}

		sidebar.Layout.AddStretchCell();
		return sidebar;

		void Section( string title )
		{
			sidebar.Layout.AddSpacingCell( 8 );
			group = sidebar.AddGroup( title );
			group.Spacing = 8;
		}

		void Field( string name ) => AddField( settings.GetProperty( name ) );

		void AddField( SerializedProperty property )
		{
			var field = property.PropertyType == typeof( bool ) ? group.AddRow() : group.AddColumn();
			field.Spacing = 4;
			field.Add( new Label( property.DisplayName ) { ToolTip = property.Description }, 1 );
			var control = field.Add( ControlWidget.Create( property ) );
			if ( property.Name == nameof( NoiseDeformer.Octaves ) && _layer is NoiseDeformer noise )
				control.Bind( "Enabled" ).ReadOnly().From( () => noise.Pattern is NoisePattern.Fbm or NoisePattern.Clouds, null );

			if ( property.Name == nameof( PointPosition ) )
				control.Bind( "Enabled" ).ReadOnly().From( () => _points.Length > 0, null );

			if ( property.Name is nameof( Roll ) or nameof( Width ) )
				control.Bind( "Enabled" ).ReadOnly().From( () => _points.Length == 1, null );

			if ( property.Name == nameof( LengthAxis ) && _layer is LatticeDeformer )
			{
				control.Bind( "Enabled" ).ReadOnly().From( () => CanChangeAxis, null );
				control.ToolTip = "Reset the cage before changing its length axis.";
			}
		}
	}

	public override Widget CreateToolFooter() => new Actions( this );

	sealed class Actions : ToolSidebarWidget
	{
		readonly DeformTool _tool;

		public Actions( DeformTool tool )
		{
			_tool = tool;
			HorizontalSizeMode = SizeMode.Expand | SizeMode.CanGrow;
			VerticalSizeMode = SizeMode.CanShrink;
			Layout.Spacing = 8;
			var status = Layout.Add( new Label { WordWrap = true } );
			var hint = tool._layer switch
			{
				BendDeformer => "Bends follow existing edge loops. Subdivide first for a smoother curve.",
				LatticeDeformer or PathDeformer => "Click, box or lasso points. Shift adds, Ctrl removes. Drag to move the selection.",
				_ => "Adjust the settings to preview the shape."
			};
			var enableStacks = tool._targets.Any( t => t.Component.Deformation?.Enabled == false );
			if ( enableStacks )
				hint = "Applying turns on disabled stacks to match the preview.";

			status.Bind( "Text" ).ReadOnly().From( () => tool._valid ? hint : "Invalid deformation. Check the point positions and range.", null );

			var row = Layout.AddRow();
			row.Spacing = 6;
			row.Add( new Button( "Cancel", "close" ) { Clicked = Cancel, ToolTip = "Discard changes (Esc)" } );
			var apply = row.Add( new Button.Primary( enableStacks ? "Apply and Enable" : "Apply", "done" ) { Clicked = Apply, ToolTip = "Keep this layer editable (Enter)" } );
			apply.Bind( "Enabled" ).ReadOnly().From( () => tool._valid, null );
		}

		[Shortcut( "mesh.deform-apply", "Enter", typeof( SceneViewWidget ) )]
		void Apply() => _tool.Apply();

		[Shortcut( "mesh.deform-cancel", "ESC", typeof( SceneViewWidget ) )]
		void Cancel() => _tool.Cancel();
	}
}
