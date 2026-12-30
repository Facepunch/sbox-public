namespace Editor.MeshEditor;

partial class ObjectSelection
{
	partial class ObjectSelectionWidget
	{
		Layout _layers;
		MeshDeformation _stack;
		IconButton _toggle, _bake;

		void AddDeformers()
		{
			var group = AddGroup( "Deformers" );
			var row = group.AddRow();
			row.Spacing = 4;
			var selected = _meshes.Length > 0;
			foreach ( var type in MeshDeformer.Types )
			{
				var info = EditorTypeLibrary.GetType( type );
				var shortcut = type == typeof( BendDeformer ) ? "mesh.bend" : type == typeof( LatticeDeformer ) ? "mesh.lattice" : null;
				CreateButton( info.Title, info.Icon, shortcut, () => DeformTool.Open( _tool, _meshes, info.Create<MeshDeformer>() ), selected, row );
			}
			row.AddSpacingCell( 6 );
			_toggle = CreateButton( "Toggle Deformation", "visibility", "mesh.toggle-deformation", Toggle, false, row );
			_bake = CreateButton( "Bake Visible Shape and Remove Deformers", "layers_clear", null, Bake, false, row );
			row.AddStretchCell();

			_layers = group.AddColumn();
			RefreshDeformers();
		}

		// Bake and undo replace the stack without changing the current selection.
		[EditorEvent.Frame]
		void RefreshDeformers()
		{
			var active = Array.Exists( _meshes, m => m.IsValid() && m.Deformation != null );
			var stack = active && _meshes.Length == 1 ? _meshes[0].Deformation : null;
			if ( _bake.Enabled != active ) _bake.Enabled = active;
			var canToggle = active && Array.Exists( _meshes, DeformTool.CanToggle );
			if ( _toggle.Enabled != canToggle ) _toggle.Enabled = canToggle;
			if ( stack == _stack ) return;
			_stack = stack;
			_layers.Clear( true );
			if ( stack == null ) return;
			if ( stack.Layers == null )
			{
				_layers.Add( new Label( "Unable to read these layers. Bake to keep the visible shape and discard the stack." ) { WordWrap = true } );
				return;
			}

			for ( int i = 0; i < stack.Layers.Length; i++ )
			{
				var index = i;
				var layer = stack.Layers[i];
				if ( layer == null ) continue;
				var title = EditorTypeLibrary.GetType( layer.GetType() ).Title;
				var muted = !stack.Enabled || layer.Disabled;
				_layers.Add( new Button( $"{i + 1}. {title}{(muted ? " (off)" : "")}", "edit" )
				{
					ToolTip = $"Edit {title}",
					Clicked = () => DeformTool.Open( _tool, _meshes, layer, index )
				} );
			}
		}

		[Shortcut( "mesh.bend", "CTRL+ALT+D", typeof( SceneViewWidget ) )]
		void Bend() => DeformTool.Open( _tool, _meshes, new BendDeformer() );

		[Shortcut( "mesh.lattice", "CTRL+ALT+L", typeof( SceneViewWidget ) )]
		void Lattice() => DeformTool.Open( _tool, _meshes, new LatticeDeformer() );

		[Shortcut( "mesh.toggle-deformation", "ALT+D", typeof( SceneViewWidget ) )]
		void Toggle() => DeformTool.Toggle( _meshes );

		void Bake() => DeformTool.Bake( _meshes );
	}
}
