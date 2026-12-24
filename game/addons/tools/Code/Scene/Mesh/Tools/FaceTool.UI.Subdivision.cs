namespace Editor.MeshEditor;

partial class FaceTool
{
	public partial class FaceSelectionWidget
	{
		readonly Button[] _levels = new Button[PolygonMesh.MaxSubdivisionLevel + 1];
		Button _decrease, _increase, _bake;

		void BuildSubdivisionUI()
		{
			var group = AddGroup( "Subdivision", collapsible: true );
			var row = group.AddRow();
			row.Spacing = 3;

			_decrease = row.Add( new Button( "−" ) { Clicked = DecreaseSubdivision, ToolTip = ShortcutTip( "Decrease subdivision", "mesh.decrease-subdivision" ) } );
			for ( int i = 0; i < _levels.Length; i++ )
			{
				int level = i;
				int segments = 1 << level;
				_levels[i] = row.Add( new Button( level.ToString() )
				{
					ToolTip = level == 0 ? "Remove subdivision" : $"{segments} × {segments} cells per quad",
					Clicked = () => ChangeSubdivision( level )
				} );
			}
			_increase = row.Add( new Button( "+" ) { Clicked = IncreaseSubdivision, ToolTip = ShortcutTip( "Increase subdivision", "mesh.increase-subdivision" ) } );
			_bake = group.Add( new Button( "Bake Subdivision", "grid_on" )
			{
				Clicked = BakeSubdivision
			} );
			UpdateSubdivisionButtons();

			static string ShortcutTip( string label, string shortcut )
			{
				var keys = EditorShortcuts.GetDisplayKeys( shortcut );
				return string.IsNullOrEmpty( keys ) ? label : $"{label} [{keys}]";
			}
		}

		void UpdateSubdivisionButtons()
		{
			int levels = 0;
			foreach ( var face in _faces )
				if ( face.IsValid ) levels |= 1 << face.Component.Mesh.GetSubdivisionLevel( face.Handle );

			for ( int i = 0; i < _levels.Length; i++ )
			{
				_levels[i].Enabled = levels != 0;
				_levels[i].Tint = (levels & (1 << i)) != 0 ? Theme.Primary : Theme.ControlBackground;
			}

			_decrease.Enabled = levels > 1;
			_bake.Enabled = levels > 1;
			_bake.ToolTip = "Convert the selected grids into editable faces";
			_increase.Enabled = (levels & ~(1 << PolygonMesh.MaxSubdivisionLevel)) != 0;
		}

		[Shortcut( "mesh.increase-subdivision", ",", typeof( SceneViewWidget ) )]
		void IncreaseSubdivision() => ChangeSubdivision( null, 1 );

		[Shortcut( "mesh.decrease-subdivision", ".", typeof( SceneViewWidget ) )]
		void DecreaseSubdivision() => ChangeSubdivision( null, -1 );

		void ChangeSubdivision( int? level, int step = 0 )
		{
			if ( level.HasValue && _faces.All( f => !f.IsValid || f.Component.Mesh.GetSubdivisionLevel( f.Handle ) == level ) ) return;
			if ( step > 0 && !_increase.Enabled || step < 0 && !_decrease.Enabled ) return;

			using var scope = SceneEditorSession.Scope();
			using var undo = SceneEditorSession.Active.UndoScope( "Change Subdivision" ).WithComponentChanges( _components ).Push();

			var split = new List<HalfEdgeMesh.FaceHandle>();
			foreach ( var face in _faces )
			{
				if ( !face.IsValid ) continue;
				var mesh = face.Component.Mesh;
				int current = mesh.GetSubdivisionLevel( face.Handle );
				// Hammer's step keys jump between off and level 2. Level 1 is available directly.
				int next = Math.Clamp( current + step, 0, PolygonMesh.MaxSubdivisionLevel );
				if ( next == 1 ) next = step > 0 ? 2 : 0;
				mesh.SetSubdivisionLevel( face.Handle, level ?? next, split );
				foreach ( var child in split )
					SceneEditorSession.Active.Selection.Add( new MeshFace( face.Component, child ) );
				split.Clear();
			}

			UpdateSubdivisionButtons();
		}

		[Shortcut( "mesh.bake-subdivision", "", typeof( SceneViewWidget ) )]
		void BakeSubdivision()
		{
			if ( !_bake.Enabled ) return;
			using var scope = SceneEditorSession.Scope();
			using var undo = SceneEditorSession.Active.UndoScope( "Bake Subdivision" ).WithComponentChanges( _components ).Push();
			var selection = SceneEditorSession.Active.Selection;
			selection.Clear();
			foreach ( var group in _faceGroups )
			{
				// Only unchanged faces remain selected. Inspecting every generated quad dominates the bake.
				var mesh = group.Key.Mesh;
				foreach ( var face in group )
					if ( mesh.GetSubdivisionLevel( face.Handle ) == 0 )
						selection.Add( face );

				mesh.BakeSubdivision( group.Select( x => x.Handle ) );
			}
		}
	}
}
